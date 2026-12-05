using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

namespace HuaweiShare;

/// <summary>常驻后台：WinForms 托盘和消息泵，不加载 WPF。</summary>
internal static class DaemonHost
{
    private const string MutexName = @"Local\HuaweiShare.Daemon";

    public static void Run()
    {
        using var mutex = new Mutex(true, MutexName, out var created);
        if (!created) return;
        System.Windows.Forms.Application.EnableVisualStyles();
        try { System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { }
        using var context = new DaemonContext();
        System.Windows.Forms.Application.Run(context);
        GC.KeepAlive(mutex);
    }
}

internal sealed class DaemonContext : ApplicationContext
{
    private readonly MarshalWindow _marshal = new();
    private readonly NotifyIcon _tray;
    private readonly SettingsStore _settings = new();
    private readonly TransferService _service;
    private readonly EventHub _hub = new();
    private readonly ObservableCollection<TransferItem> _history = new();
    private readonly Dictionary<string, ReceiveRequest> _pending = new();
    private string _status = "正在启动";
    private DateTime _lastUiLaunch = DateTime.MinValue;
    private bool _exiting;

    public DaemonContext()
    {
        _settings.Load();
        try { ShellIntegration.ApplyAutoStart(_settings.Value.AutoStart); } catch { }
        _service = new TransferService(_settings);

        _tray = new NotifyIcon
        {
            Text = "HWShare · 已就绪",
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip()
        };
        _tray.ContextMenuStrip.Items.Add("打开 HWShare", null, (_, _) => LaunchUi(""));
        _tray.ContextMenuStrip.Items.Add("打开接收文件夹", null, (_, _) => ShellIntegration.OpenFolder(_settings.Value.DownloadFolder));
        _tray.ContextMenuStrip.Items.Add(new ToolStripSeparator());
        _tray.ContextMenuStrip.Items.Add("退出", null, (_, _) => Shutdown());
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) LaunchUi(""); };

        _hub.ClientConnected += client => _marshal.BeginInvoke(new Action(() => _hub.SendTo(client, SnapshotJson())));
        _hub.CommandReceived += (client, command) =>
            _marshal.BeginInvoke(new Action(() => HandleCommand(client, command)));

        _service.PeerFound += item => _marshal.BeginInvoke(new Action(() =>
            _hub.Broadcast(JsonSerializer.Serialize(new { @event = "peer", id = item.Id, name = item.Name, model = item.Model, port = item.Port }))));
        _service.PeerLost += id => _marshal.BeginInvoke(new Action(() =>
            _hub.Broadcast(JsonSerializer.Serialize(new { @event = "peer_gone", id }))));
        _service.StatusChanged += text => _marshal.BeginInvoke(new Action(() =>
        {
            _status = text;
            _hub.Broadcast(JsonSerializer.Serialize(new { @event = "status", text }));
        }));
        _service.Diagnostic += text => _marshal.BeginInvoke(new Action(() =>
            _hub.Broadcast(JsonSerializer.Serialize(new { @event = "diagnostic", text }))));
        _service.ReceiveAsked += request => _marshal.BeginInvoke(new Action(() => OnReceiveAsked(request)));
        _service.ReceiveChanged += update => _marshal.BeginInvoke(new Action(() => OnReceiveChanged(update)));
        _service.SendChanged += update => _marshal.BeginInvoke(new Action(() => OnSendChanged(update)));

        _ = _service.StartAsync();
    }

    private object[] PeerJson() => _service.Peers
        .Select(p => (object)new { id = p.Id, name = p.Name, model = p.Model, port = p.Port })
        .ToArray();

    private static object HistoryJson(TransferItem item) => new
    {
        id = item.Id,
        title = item.Title,
        peer = item.Peer,
        direction = item.Direction,
        status = item.Status,
        progress = item.Progress,
        time = item.Time.ToString("HH:mm")
    };

    private string SnapshotJson() => JsonSerializer.Serialize(new
    {
        @event = "snapshot",
        peers = PeerJson(),
        history = _history.Select(HistoryJson).ToArray(),
        pending = _pending.Values.Select(r => new { id = r.Id, sender = r.Sender, total = r.Total, count = r.Count }).ToArray(),
        status = _status,
        network = _service.NetworkText,
        trusted = new { devices = _settings.Value.TrustedDevices, names = _settings.Value.TrustedNames }
    });

    private void BroadcastSettings() => _hub.Broadcast(JsonSerializer.Serialize(new
    {
        @event = "settings",
        trusted = new { devices = _settings.Value.TrustedDevices, names = _settings.Value.TrustedNames }
    }));

    private void BroadcastHistoryInsert(TransferItem item) => _hub.Broadcast(JsonSerializer.Serialize(new
    {
        @event = "history",
        op = "insert",
        item = HistoryJson(item)
    }));

    private void BroadcastHistoryUpdate(TransferItem item) => _hub.Broadcast(JsonSerializer.Serialize(new
    {
        @event = "history",
        op = "update",
        id = item.Id,
        title = item.Title,
        status = item.Status,
        progress = item.Progress
    }));

    private void HandleCommand(HubClient client, JsonElement command)
    {
        var action = command.TryGetProperty("do", out var kind) ? kind.GetString() ?? "" : "";
        switch (action)
        {
            case "ui":
                client.IsUi = true;
                _hub.SendTo(client, SnapshotJson());
                break;
            case "snapshot":
                _hub.SendTo(client, SnapshotJson());
                break;
            case "send":
                _ = HandleSendAsync(command);
                break;
            case "answer":
                HandleAnswer(command);
                break;
            case "cancel":
                _ = _service.CancelAsync(ReadString(command, "id"));
                break;
            case "look":
                _ = command.TryGetProperty("on", out var on) && on.GetBoolean()
                    ? _service.SetDiscoveryAsync(true)
                    : _service.SetDiscoveryAsync(false);
                break;
            case "settings":
                ApplySettings();
                break;
            case "shutdown":
                Shutdown();
                break;
        }
    }

    private async Task HandleSendAsync(JsonElement command)
    {
        var id = ReadString(command, "id");
        var peer = ReadString(command, "peer");
        var files = command.TryGetProperty("files", out var list)
            ? list.EnumerateArray().Select(f => f.GetString() ?? "").Where(f => f.Length > 0).ToArray()
            : Array.Empty<string>();
        try
        {
            await _service.SendAsync(id, peer, files);
        }
        catch (Exception ex)
        {
            _hub.Broadcast(JsonSerializer.Serialize(new { @event = "send", id, state = "failed", done = 0L, total = 0L, reason = ex.Message }));
        }
    }

    private void HandleAnswer(JsonElement command)
    {
        var id = ReadString(command, "id");
        var accept = command.TryGetProperty("accept", out var value) && value.GetBoolean();
        _pending.Remove(id);
        if (!accept)
        {
            var rejected = _history.FirstOrDefault(h => h.Id == id);
            if (rejected is not null)
            {
                rejected.Status = "已拒绝";
                BroadcastHistoryUpdate(rejected);
            }
        }
        _ = _service.RespondAsync(id, accept);
    }

    private void ApplySettings()
    {
        var before = _settings.Value.DeviceName + "|" + _settings.Value.DownloadFolder;
        _settings.Load();
        var after = _settings.Value.DeviceName + "|" + _settings.Value.DownloadFolder;
        if (before != after) RestartService();
        BroadcastSettings();
    }

    /// <summary>重启收发引擎，并让界面清空设备列表。</summary>
    private void RestartService()
    {
        _hub.Broadcast("{\"event\":\"reset\"}");
        _ = _service.RestartAsync();
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    private void OnReceiveAsked(ReceiveRequest request)
    {
        if (_settings.Value.Trust(null, request.Sender))
        {
            _settings.Save();
            BroadcastSettings();
        }
        _pending[request.Id] = request;
        var item = new TransferItem
        {
            Id = request.Id,
            Title = $"{request.Count} 个文件",
            Peer = $"来自 {request.Sender}",
            Direction = "receive",
            Status = _settings.Value.AutoReceive ? "自动接收" : "等待确认"
        };
        _history.Insert(0, item);
        BroadcastHistoryInsert(item);
        _hub.Broadcast(JsonSerializer.Serialize(new
        {
            @event = "asked",
            id = request.Id,
            sender = request.Sender,
            total = request.Total,
            count = request.Count
        }));

        if (_settings.Value.AutoReceive)
        {
            _ = _service.RespondAsync(request.Id, true);
            ShowToast($"正在自动接收 {request.Sender} 发来的文件");
            return;
        }
        if (!_hub.HasUi) LaunchUi("--prompt");
    }

    private void OnReceiveChanged(ReceiveUpdate update)
    {
        var item = _history.FirstOrDefault(h => h.Id == update.Id);
        switch (update.State)
        {
            case "incoming":
                if (item is not null)
                {
                    item.Status = "正在接收";
                    item.Progress = update.Total > 0 ? update.Done * 100d / update.Total : 0;
                    BroadcastHistoryUpdate(item);
                }
                _hub.Broadcast(JsonSerializer.Serialize(new { @event = "incoming", id = update.Id, done = update.Done, total = update.Total }));
                break;
            case "stored":
                _pending.Remove(update.Id);
                if (item is not null)
                {
                    item.Status = "已接收";
                    item.Progress = 100;
                    if (update.Names is { Length: > 0 }) item.Title = string.Join("、", update.Names.Take(2));
                    BroadcastHistoryUpdate(item);
                }
                _hub.Broadcast(JsonSerializer.Serialize(new
                {
                    @event = "stored",
                    id = update.Id,
                    names = update.Names ?? Array.Empty<string>()
                }));
                ShowToast("文件已保存到接收文件夹");
                break;
            case "lost":
                _pending.Remove(update.Id);
                if (item is not null)
                {
                    item.Status = update.Message == "cancelled" ? "已取消" : "接收失败";
                    BroadcastHistoryUpdate(item);
                }
                _hub.Broadcast(JsonSerializer.Serialize(new { @event = "lost", id = update.Id, reason = update.Message }));
                break;
        }
    }

    private void OnSendChanged(SendUpdate update)
    {
        var item = _history.FirstOrDefault(h => h.Id == update.Id);
        if (item is null)
        {
            item = new TransferItem { Id = update.Id, Title = "文件发送", Peer = "华为设备", Direction = "send" };
            _history.Insert(0, item);
            BroadcastHistoryInsert(item);
        }
        item.Status = update.State switch
        {
            "sent" => "已发送",
            "declined" => "对方拒绝",
            "cancelled" => "已取消",
            "failed" => "发送失败",
            _ => "正在发送"
        };
        item.Progress = update.State == "sent" ? 100 : update.Total > 0 ? update.Done * 100d / update.Total : 0;
        BroadcastHistoryUpdate(item);
        _hub.Broadcast(JsonSerializer.Serialize(new
        {
            @event = "send",
            id = update.Id,
            state = update.State,
            done = update.Done,
            total = update.Total,
            reason = update.Message
        }));
    }

    private void ShowToast(string text)
    {
        if (!_settings.Value.ShowNotifications) return;
        if (ToastService.TryShow("HWShare", text)) return;
        try { _tray.ShowBalloonTip(3000, "HWShare", text, ToolTipIcon.None); } catch { }
    }

    private void LaunchUi(string arguments)
    {
        if (_hub.HasUi)
        {
            _hub.Broadcast("{\"event\":\"activate\"}");
            return;
        }
        // 短时间内连续唤起时避免重复拉起界面进程。
        if ((DateTime.UtcNow - _lastUiLaunch).TotalSeconds < 2) return;
        _lastUiLaunch = DateTime.UtcNow;
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log("启动界面失败：" + ex.Message);
        }
    }

    private void Shutdown()
    {
        if (_exiting) return;
        _exiting = true;
        try { _tray.Visible = false; } catch { }
        try { _service.Dispose(); } catch { }
        try { _hub.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
        try { _marshal.Dispose(); } catch { }
        ExitThread();
    }

    private static void Log(string text)
    {
        try
        {
            AppPaths.Ensure();
            File.AppendAllText(Path.Combine(AppPaths.Logs, "daemon.log"), $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
        }
        catch { }
    }
}

/// <summary>隐藏控件：把后台线程事件编组回消息泵线程。</summary>
internal sealed class MarshalWindow : Control
{
    public MarshalWindow() => CreateHandle();
}
