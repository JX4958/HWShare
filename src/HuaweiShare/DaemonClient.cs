using System.Collections.ObjectModel;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace HuaweiShare;

/// <summary>界面侧客户端：状态全部来自常驻后台，通过命名管道同步。</summary>
public sealed class DaemonClient : ITransferApi, IDisposable
{
    private readonly Dictionary<string, DeviceItem> _peers = new();
    private readonly List<ReceiveRequest> _pending = new();
    private readonly ObservableCollection<TransferItem> _history = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private NamedPipeClientStream? _pipe;
    private LineChannel? _channel;
    private CancellationTokenSource? _lifetime;
    private string _status = "正在连接后台服务";
    private string _network = "";
    private int _discoveryLeases;
    private bool _connected;

    public event Action<DeviceItem>? PeerFound;
    public event Action<string>? PeerLost;
    public event Action<ReceiveRequest>? ReceiveAsked;
    public event Action<ReceiveUpdate>? ReceiveChanged;
    public event Action<SendUpdate>? SendChanged;
    public event Action<string>? StatusChanged;
    public event Action<string>? Diagnostic;

    /// <summary>后台请求把已有窗口带到前台。</summary>
    public event Action? Activated;

    /// <summary>后台已退出。</summary>
    public event Action? Closing;

    public ObservableCollection<TransferItem> History => _history;

    public IReadOnlyList<ReceiveRequest> Pending
    {
        get { lock (_gate) return _pending.ToArray(); }
    }

    public bool IsRunning => _connected;
    public string NetworkText => string.IsNullOrWhiteSpace(_network) ? "等待局域网连接" : _network;

    public IReadOnlyList<DeviceItem> Peers
    {
        get { lock (_gate) return _peers.Values.ToArray(); }
    }

    public async Task<bool> ConnectAsync(int timeoutMs = 2500)
    {
        try
        {
            Diag.Write("ConnectAsync 开始");
            var pipe = new NamedPipeClientStream(".", EventHub.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeoutMs);
            Diag.Write("ConnectAsync 已连上");
            _pipe = pipe;
            _channel = new LineChannel(pipe);
            _lifetime = new CancellationTokenSource();
            _ = Task.Run(() => ReadLoopAsync(pipe, _lifetime.Token));
            await WriteRawAsync("{\"do\":\"ui\"}");
            Diag.Write("已发送 ui");
            _connected = true;
            try { await _ready.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            Diag.Write("ConnectAsync 完成");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Write("ConnectAsync 异常：" + ex.GetType().Name + " " + ex.Message);
            Cleanup();
            return false;
        }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken token)
    {
        try
        {
            var channel = _channel;
            if (channel is null) return;
            while (!token.IsCancellationRequested)
            {
                var line = await channel.ReadLineAsync(token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement element;
                try { element = JsonDocument.Parse(line).RootElement; }
                catch { continue; }
                _ = _dispatcher.BeginInvoke(new Action(() => Apply(element)));
            }
        }
        catch { }
        finally
        {
            _ = _dispatcher.BeginInvoke(new Action(() =>
            {
                _connected = false;
                Closing?.Invoke();
            }));
        }
    }

    private void Apply(JsonElement e)
    {
        if (!e.TryGetProperty("event", out var kind)) return;
        switch (kind.GetString())
        {
            case "snapshot":
                ApplySnapshot(e);
                _ready.TrySetResult(true);
                break;
            case "peer":
            {
                var id = ReadString(e, "id");
                if (!_peers.TryGetValue(id, out var item))
                {
                    item = new DeviceItem { Id = id, Name = ReadString(e, "name") };
                    _peers[id] = item;
                }
                item.Name = string.IsNullOrWhiteSpace(ReadString(e, "name")) ? "华为设备" : ReadString(e, "name");
                var model = ReadString(e, "model");
                if (!string.IsNullOrWhiteSpace(model)) item.Model = model;
                item.Port = e.TryGetProperty("port", out var port) && port.TryGetInt32(out var p) ? p : null;
                PeerFound?.Invoke(item);
                break;
            }
            case "peer_gone":
            {
                var id = ReadString(e, "id");
                lock (_gate) _peers.Remove(id);
                PeerLost?.Invoke(id);
                break;
            }
            case "reset":
            {
                string[] ids;
                lock (_gate)
                {
                    ids = _peers.Keys.ToArray();
                    _peers.Clear();
                }
                foreach (var id in ids) PeerLost?.Invoke(id);
                break;
            }
            case "asked":
            {
                var request = new ReceiveRequest(ReadString(e, "id"), ReadString(e, "sender"),
                    e.TryGetProperty("total", out var total) ? total.GetInt64() : 0,
                    e.TryGetProperty("count", out var count) ? count.GetInt32() : 1);
                lock (_gate) _pending.Add(request);
                ReceiveAsked?.Invoke(request);
                break;
            }
            case "incoming":
                ReceiveChanged?.Invoke(new ReceiveUpdate(ReadString(e, "id"), "incoming",
                    e.TryGetProperty("done", out var done) ? done.GetInt64() : 0,
                    e.TryGetProperty("total", out var size) ? size.GetInt64() : 0, "正在接收"));
                break;
            case "stored":
            {
                var id = ReadString(e, "id");
                lock (_gate) _pending.RemoveAll(r => r.Id == id);
                ReceiveChanged?.Invoke(new ReceiveUpdate(id, "stored", 0, 0, "接收完成",
                    e.TryGetProperty("names", out var names)
                        ? names.EnumerateArray().Select(n => n.GetString() ?? "").Where(n => n.Length > 0).ToArray()
                        : null));
                break;
            }
            case "lost":
            {
                var id = ReadString(e, "id");
                lock (_gate) _pending.RemoveAll(r => r.Id == id);
                ReceiveChanged?.Invoke(new ReceiveUpdate(id, "lost", 0, 0, ReadString(e, "reason")));
                break;
            }
            case "send":
                SendChanged?.Invoke(new SendUpdate(ReadString(e, "id"),
                    e.TryGetProperty("state", out var state) ? state.GetString() ?? "sending" : "sending",
                    e.TryGetProperty("done", out var sent) ? sent.GetInt64() : 0,
                    e.TryGetProperty("total", out var totalBytes) ? totalBytes.GetInt64() : 0,
                    ReadString(e, "reason")));
                break;
            case "status":
                _status = ReadString(e, "text");
                StatusChanged?.Invoke(_status);
                break;
            case "diagnostic":
                Diagnostic?.Invoke(ReadString(e, "text"));
                break;
            case "settings":
                ApplyTrusted(e);
                break;
            case "history":
                ApplyHistory(e);
                break;
            case "activate":
                Activated?.Invoke();
                break;
            case "closing":
                Closing?.Invoke();
                break;
        }
    }

    private void ApplySnapshot(JsonElement e)
    {
        if (e.TryGetProperty("status", out var status)) _status = status.GetString() ?? _status;
        if (e.TryGetProperty("network", out var network)) _network = network.GetString() ?? "";
        ApplyTrusted(e);

        var incoming = new List<DeviceItem>();
        if (e.TryGetProperty("peers", out var peers))
        {
            foreach (var element in peers.EnumerateArray())
            {
                var id = ReadString(element, "id");
                if (id.Length == 0) continue;
                if (!_peers.TryGetValue(id, out var item))
                {
                    item = new DeviceItem { Id = id, Name = ReadString(element, "name") };
                    _peers[id] = item;
                }
                item.Name = string.IsNullOrWhiteSpace(ReadString(element, "name")) ? "华为设备" : ReadString(element, "name");
                var model = ReadString(element, "model");
                if (!string.IsNullOrWhiteSpace(model)) item.Model = model;
                item.Port = element.TryGetProperty("port", out var port) && port.TryGetInt32(out var p) ? p : null;
                incoming.Add(item);
            }
        }

        _history.Clear();
        if (e.TryGetProperty("history", out var history))
        {
            foreach (var element in history.EnumerateArray()) _history.Add(ToHistoryItem(element));
        }

        lock (_gate)
        {
            _pending.Clear();
            if (e.TryGetProperty("pending", out var pending))
            {
                foreach (var element in pending.EnumerateArray())
                {
                    _pending.Add(new ReceiveRequest(ReadString(element, "id"), ReadString(element, "sender"),
                        element.TryGetProperty("total", out var total) ? total.GetInt64() : 0,
                        element.TryGetProperty("count", out var count) ? count.GetInt32() : 1));
                }
            }
        }

        foreach (var item in incoming) PeerFound?.Invoke(item);
        StatusChanged?.Invoke(_status);
    }

    private void ApplyTrusted(JsonElement e)
    {
        if (!e.TryGetProperty("trusted", out var trusted)) return;
        CurrentTrusted?.Invoke(
            trusted.TryGetProperty("devices", out var devices) ? devices.EnumerateArray().Select(d => d.GetString() ?? "").Where(d => d.Length > 0).ToArray() : null,
            trusted.TryGetProperty("names", out var names) ? names.EnumerateArray().Select(n => n.GetString() ?? "").Where(n => n.Length > 0).ToArray() : null);
    }

    /// <summary>后台信任列表变化时通知界面刷新过滤。</summary>
    public Action<string[]?, string[]?>? CurrentTrusted { get; set; }

    private void ApplyHistory(JsonElement e)
    {
        var op = ReadString(e, "op");
        if (op == "insert" && e.TryGetProperty("item", out var itemJson))
        {
            var item = ToHistoryItem(itemJson);
            if (_history.All(h => h.Id != item.Id)) _history.Insert(0, item);
            return;
        }
        if (op != "update") return;
        var id = ReadString(e, "id");
        var target = _history.FirstOrDefault(h => h.Id == id);
        if (target is null) return;
        var title = ReadString(e, "title");
        if (title.Length > 0) target.Title = title;
        target.Status = ReadString(e, "status");
        if (e.TryGetProperty("progress", out var progress) && progress.TryGetDouble(out var value)) target.Progress = value;
    }

    private static TransferItem ToHistoryItem(JsonElement e) => new()
    {
        Id = ReadString(e, "id"),
        Title = ReadString(e, "title"),
        Peer = ReadString(e, "peer"),
        Direction = ReadString(e, "direction"),
        Status = ReadString(e, "status"),
        Progress = e.TryGetProperty("progress", out var progress) && progress.TryGetDouble(out var value) ? value : 0,
        Time = e.TryGetProperty("time", out var time) && DateTime.TryParse(time.GetString(), out var parsed) ? parsed : DateTime.Now
    };

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    private async Task WriteRawAsync(string json)
    {
        var channel = _channel;
        if (channel is null) return;
        await channel.WriteLineAsync(json);
    }

    public Task ApplySettingsAsync() => WriteRawAsync("{\"do\":\"settings\"}");

    /// <summary>请求后台重发完整快照，用于窗口创建时补齐状态。</summary>
    public Task RefreshAsync() => WriteRawAsync("{\"do\":\"snapshot\"}");
    public Task RespondAsync(string id, bool accept) => WriteRawAsync(JsonSerializer.Serialize(new { @do = "answer", id, accept }));
    public Task CancelAsync(string id) => WriteRawAsync(JsonSerializer.Serialize(new { @do = "cancel", id }));

    public async Task SendAsync(string id, string peer, IReadOnlyList<string> files)
    {
        var valid = files.Where(File.Exists).Select(Path.GetFullPath).ToArray();
        if (valid.Length != files.Count) throw new InvalidOperationException("部分文件不存在或不可访问。");
        await WriteRawAsync(JsonSerializer.Serialize(new { @do = "send", id, peer, files = valid }));
    }

    public Task BeginDiscoveryAsync()
    {
        bool activate;
        lock (_gate) activate = ++_discoveryLeases == 1;
        return activate ? WriteRawAsync("{\"do\":\"look\",\"on\":true}") : Task.CompletedTask;
    }

    public Task EndDiscoveryAsync()
    {
        bool deactivate;
        lock (_gate)
        {
            deactivate = --_discoveryLeases <= 0;
            if (deactivate) _discoveryLeases = 0;
        }
        return deactivate ? WriteRawAsync("{\"do\":\"look\",\"on\":false}") : Task.CompletedTask;
    }

    /// <summary>通知后台退出；后台不在时直接返回。</summary>
    public async Task TryShutdownAsync()
    {
        try
        {
            var pipe = new NamedPipeClientStream(".", EventHub.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(1200);
            var channel = new LineChannel(pipe);
            await channel.WriteLineAsync("{\"do\":\"shutdown\"}");
            pipe.Dispose();
        }
        catch { }
    }

    private void Cleanup()
    {
        try { _lifetime?.Cancel(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        _channel = null;
        _connected = false;
    }

    public void Dispose() => Cleanup();
}
