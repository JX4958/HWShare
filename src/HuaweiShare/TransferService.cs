using System.Collections.Concurrent;
using System.IO;
using System.Net.NetworkInformation;

namespace HuaweiShare;

public sealed record ReceiveRequest(string Id, string Sender, long Total, int Count);
public sealed record ReceiveUpdate(string Id, string State, long Done, long Total, string Message, string[]? Names = null);
public sealed record SendUpdate(string Id, string State, long Done, long Total, string Message);

/// <summary>封装原生 C# 华为分享协议，并把事件转发给界面。</summary>
public sealed class TransferService : ITransferApi, IDisposable
{
    private readonly SettingsStore _settings;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ConcurrentDictionary<string, DeviceItem> _peers = new();
    private readonly System.Timers.Timer _watchdog = new(5000) { AutoReset = true };
    private readonly object _discoveryGate = new();
    private int _discoveryLeases;
    private HuaweiShare.Protocol.HuaweiProtocol? _native;
    private NetworkSelection? _network;
    private bool _disposing;
    private bool _starting;
    private int _restartRequested;

    public event Action<DeviceItem>? PeerFound;
    public event Action<string>? PeerLost;
    public event Action<ReceiveRequest>? ReceiveAsked;
    public event Action<ReceiveUpdate>? ReceiveChanged;
    public event Action<SendUpdate>? SendChanged;
    public event Action<string>? StatusChanged;
    public event Action<string>? Diagnostic;

    public bool IsRunning => _native?.IsRunning ?? false;
    public string NetworkText => _network is null ? "等待局域网连接" : $"{_network.InterfaceName} · {_network.Address}";
    public IReadOnlyList<DeviceItem> Peers => _peers.Values.ToArray();

    public TransferService(SettingsStore settings)
    {
        _settings = settings;
        _watchdog.Elapsed += async (_, _) => await WatchdogAsync();
        NetworkChange.NetworkAddressChanged += (_, _) => Interlocked.Exchange(ref _restartRequested, 1);
    }

    public async Task StartAsync()
    {
        if (_disposing) return;
        _watchdog.Start();
        await RestartAsync();
    }

    private async Task WatchdogAsync()
    {
        if (_disposing || _starting) return;
        var current = NetworkSelection.Find();
        var changed = current?.Address != _network?.Address || current?.Prefix != _network?.Prefix;
        if (Interlocked.Exchange(ref _restartRequested, 0) == 1) changed = true;
        if (changed || (_network is not null && !IsRunning)) await RestartAsync();
        else if (_network is null) await RestartAsync();
    }

    public async Task RestartAsync()
    {
        if (_disposing || !await _startLock.WaitAsync(0)) return;
        _starting = true;
        try
        {
            await StopAsync();
            _network = NetworkSelection.Find();
            if (_network is null)
            {
                StatusChanged?.Invoke("未连接局域网");
                return;
            }
            SettingsStore.EnsureIdentity();
            var native = new HuaweiShare.Protocol.HuaweiProtocol(_settings, _network.Address, _network.Prefix, _network.InterfaceName);
            native.PeerFound += item =>
            {
                _peers[item.Id] = item;
                PeerFound?.Invoke(item);
            };
            native.PeerLost += id =>
            {
                _peers.TryRemove(id, out _);
                PeerLost?.Invoke(id);
            };
            native.ReceiveAsked += request => ReceiveAsked?.Invoke(request);
            native.ReceiveChanged += update => ReceiveChanged?.Invoke(update);
            native.SendChanged += update => SendChanged?.Invoke(update);
            native.Diagnostic += message =>
            {
                Diagnostic?.Invoke(message);
                Log(message);
            };
            _native = native;
            await native.StartAsync();
            StatusChanged?.Invoke("可被华为设备发现");
            Log($"协议已启动：{_network.Address}/{_network.Prefix}；固定身份 {SettingsStore.IdentityFingerprint()}");
            if (System.Threading.Volatile.Read(ref _discoveryLeases) > 0) SetDiscoveryCore(true);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("服务启动失败");
            Diagnostic?.Invoke(FriendlyError(ex));
            Log("启动失败：" + ex.Message);
        }
        finally { _starting = false; _startLock.Release(); }
    }

    public Task RespondAsync(string id, bool accept)
    {
        _native?.Answer(id, accept);
        return Task.CompletedTask;
    }

    public Task CancelAsync(string id)
    {
        _native?.Cancel(id);
        return Task.CompletedTask;
    }

    public Task BeginDiscoveryAsync()
    {
        bool activate;
        lock (_discoveryGate) { activate = ++_discoveryLeases == 1; }
        if (activate) SetDiscoveryCore(true);
        return Task.CompletedTask;
    }

    public Task EndDiscoveryAsync()
    {
        bool deactivate;
        lock (_discoveryGate)
        {
            deactivate = --_discoveryLeases <= 0;
            if (deactivate) _discoveryLeases = 0;
        }
        if (deactivate) SetDiscoveryCore(false);
        return Task.CompletedTask;
    }

    public Task SetDiscoveryAsync(bool on)
    {
        SetDiscoveryCore(on);
        return Task.CompletedTask;
    }

    private void SetDiscoveryCore(bool on) => _native?.SetDiscovery(on);

    /// <summary>重新读取设置；设备名或接收目录变化时重启协议。</summary>
    public Task ApplySettingsAsync()
    {
        var before = _settings.Value.DeviceName + "|" + _settings.Value.DownloadFolder;
        _settings.Load();
        var after = _settings.Value.DeviceName + "|" + _settings.Value.DownloadFolder;
        return before == after ? Task.CompletedTask : RestartAsync();
    }

    public async Task SendAsync(string id, string peer, IReadOnlyList<string> files)
    {
        if (!IsRunning) throw new InvalidOperationException("互传服务尚未就绪，请稍后重试。");
        if (!_peers.ContainsKey(peer)) throw new InvalidOperationException("设备已离线，请刷新设备列表后重试。");
        var valid = files.Where(File.Exists).Select(Path.GetFullPath).ToArray();
        if (valid.Length != files.Count) throw new InvalidOperationException("部分文件不存在或不可访问。");
        var native = _native ?? throw new InvalidOperationException("互传服务尚未就绪，请稍后重试。");
        await Task.Run(() => native.SendAsync(id, peer, valid));
    }

    private async Task StopAsync()
    {
        var native = _native;
        _native = null;
        if (native is not null)
        {
            try { await native.StopAsync().ConfigureAwait(false); } catch { }
            try { native.Dispose(); } catch { }
        }
        if (!_disposing)
            foreach (var peer in _peers.Keys) PeerLost?.Invoke(peer);
        _peers.Clear();
    }

    private void Log(string message)
    {
        try { Directory.CreateDirectory(AppPaths.Logs); File.AppendAllText(Path.Combine(AppPaths.Logs, "service.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); } catch { }
    }

    private static string FriendlyError(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "没有访问运行组件的权限，请重新安装。",
        _ => ex.Message
    };

    public void Dispose()
    {
        _disposing = true;
        _watchdog.Stop();
        _watchdog.Dispose();
        var stop = Task.Run(StopAsync);
        stop.Wait(5000);
        _startLock.Dispose();
    }
}
