using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace HuaweiShare.Protocol;

/// <summary>
/// 华为分享协议：UDP 5684 发现、RSA 身份握手、AES-GCM 通道和 DFile 传输。
/// </summary>
public sealed class HuaweiProtocol : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly ShareIdentity _identity;
    private readonly LanNetwork _network;
    private readonly ConcurrentDictionary<string, LanPeer> _peers = new();
    private readonly ConcurrentDictionary<string, DateTime> _answered = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _decisions = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _sends = new();
    private readonly object _sessionGate = new();
    private readonly string _stagingPrefix = ".anDrop-Huawei-";
    private UdpClient? _udp;
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private Task? _discoveryLoop;
    private Task? _acceptLoop;
    private ReceiveSession? _activeReceive;
    private string? _activeReceiveId;
    private volatile bool _discovering;
    private volatile bool _running;

    public event Action<DeviceItem>? PeerFound;
    public event Action<string>? PeerLost;
    public event Action<ReceiveRequest>? ReceiveAsked;
    public event Action<ReceiveUpdate>? ReceiveChanged;
    public event Action<SendUpdate>? SendChanged;
    public event Action<string>? Diagnostic;

    public bool IsRunning => _running;
    public string DisplayName => _settings.Value.DeviceName;
    internal int ListenPort => _listener is null ? 0 : ((IPEndPoint)_listener.LocalEndpoint).Port;
    internal ShareIdentity TestIdentity => _identity;
    internal LanNetwork TestNetwork => _network;
    public IReadOnlyList<DeviceItem> Peers => _peers.Values
        .Select(p => new DeviceItem { Id = "hw:" + p.Id, Name = p.Name, Model = Model(p), Port = p.Port })
        .ToArray();

    public HuaweiProtocol(SettingsStore settings, string address, int prefix, string interfaceName)
    {
        _settings = settings;
        _network = new LanNetwork(address, prefix, interfaceName);
        _identity = ShareIdentity.LoadOrCreate(AppPaths.Identity);
    }

    private static string Model(LanPeer peer) =>
        $"{peer.Brand} {(peer.Kind switch { "phone" => "手机", "tablet" => "平板", "computer" => "电脑", _ => "" })}".Trim();

    public async Task StartAsync()
    {
        if (_running) return;
        _lifetime = new CancellationTokenSource();
        _listener = ListenOnRange();
        _udp = OpenDiscoverySocket();
        _running = true;
        Log($"协议层就绪：TCP {_listener.LocalEndpoint}，身份 {_identity.Identity12}");
        _discoveryLoop = Task.Run(() => DiscoveryLoopAsync(_lifetime.Token));
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_lifetime.Token));
        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (!_running) return;
        _running = false;
        _lifetime?.Cancel();
        try { _udp?.Close(); } catch { }
        try { _listener?.Stop(); } catch { }
        CancelAll();
        if (_discoveryLoop is not null) await SafeWait(_discoveryLoop);
        if (_acceptLoop is not null) await SafeWait(_acceptLoop);
        _lifetime?.Dispose();
        _lifetime = null;
        _udp = null;
        _listener = null;
        foreach (var peer in _peers.Keys) PeerLost?.Invoke("hw:" + peer);
        _peers.Clear();
    }

    private static async Task SafeWait(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { }
    }

    private TcpListener ListenOnRange()
    {
        // 固定端口段，安装器的防火墙规则可以只开这一小段。
        for (var port = 38790; port < 38820; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                return listener;
            }
            catch (SocketException) { }
        }
        var fallback = new TcpListener(IPAddress.Any, 0);
        fallback.Start();
        return fallback;
    }

    private UdpClient OpenDiscoverySocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.ExclusiveAddressUse = true;
        socket.EnableBroadcast = true;
        socket.Bind(new IPEndPoint(IPAddress.Any, Coap.Port));
        try
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                new MulticastOption(IPAddress.Parse(Coap.Multicast), IPAddress.Parse(_network.Address)));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                IPAddress.Parse(_network.Address).GetAddressBytes());
        }
        catch (SocketException ex)
        {
            Log("组播不可用，仍使用广播与单播：" + ex.SocketErrorCode);
        }
        return new UdpClient { Client = socket };
    }

    public void SetDiscovery(bool on) => _discovering = on;

    private async Task DiscoveryLoopAsync(CancellationToken token)
    {
        var idle = TimeSpan.FromSeconds(3);
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!_settings.Value.DiscoveryEnabled)
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    continue;
                }
                var packet = Coap.Advertisement(_network.Address, ((IPEndPoint)_listener!.LocalEndpoint).Port,
                    _identity.Identity12, _settings.Value.DeviceName, _network, false);
                SendDatagram(_network.Broadcast, packet);
                SendDatagram(Coap.Multicast, packet);
                if (_discovering)
                {
                    var scanning = Coap.Advertisement(_network.Address, ((IPEndPoint)_listener!.LocalEndpoint).Port,
                        _identity.Identity12, _settings.Value.DeviceName, _network, true);
                    SendDatagram(_network.Broadcast, scanning);
                    SendDatagram(Coap.Multicast, scanning);
                }
                ExpirePeers();
                _ = Task.Run(() => ReceiveDatagramsAsync(token), token);
                await Task.Delay(idle, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Log("发现循环异常：" + ex.Message);
                await Task.Delay(2000, token).ConfigureAwait(false);
            }
        }
    }

    private async Task ReceiveDatagramsAsync(CancellationToken token)
    {
        var udp = _udp;
        if (udp is null) return;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(2.4);
        while (!token.IsCancellationRequested && DateTime.UtcNow < until)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(400));
                var result = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                HandleDatagram(result.Buffer, result.RemoteEndPoint);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
            catch (Exception ex) { Log("发现报文处理失败：" + ex.Message); }
        }
    }

    private void HandleDatagram(byte[] data, IPEndPoint remote)
    {
        if (!_running || !_settings.Value.DiscoveryEnabled) return;
        if (remote.Port != Coap.Port || !_network.Contains(remote.Address.ToString())) return;
        LanPeer? peer;
        try
        {
            peer = Coap.Parse(data, remote.Address.ToString(), _network);
        }
        catch (Exception ex) when (ex is ProtocolException or System.Text.Json.JsonException)
        {
            return;
        }
        if (peer is null) return;
        var known = _peers.TryGetValue(peer.Id, out var previous);
        _peers[peer.Id] = peer;
        if (!known || previous!.Name != peer.Name)
        {
            Log($"发现设备 {peer.Name} {peer.Host}:{peer.Port}");
            PeerFound?.Invoke(new DeviceItem { Id = "hw:" + peer.Id, Name = peer.Name, Model = Model(peer), Port = peer.Port });
        }
        if (_peers.Count > 64)
        {
            var oldest = _peers.OrderBy(pair => pair.Value.LastSeen).First();
            _peers.TryRemove(oldest.Key, out _);
        }
        if (data.Length > 4 && data[0] >> 4 == 0) SendDatagram(peer.Host, Coap.Ack(data));
        var now = DateTime.UtcNow;
        if (!_answered.TryGetValue(peer.Host, out var last) || now - last >= TimeSpan.FromSeconds(2))
        {
            _answered[peer.Host] = now;
            if (_answered.Count > 64)
            {
                var oldest = _answered.OrderBy(pair => pair.Value).First();
                _answered.TryRemove(oldest.Key, out _);
            }
            SendDatagram(peer.Host, Coap.Advertisement(_network.Address, ((IPEndPoint)_listener!.LocalEndpoint).Port,
                _identity.Identity12, _settings.Value.DeviceName, _network, false));
        }
    }

    private void ExpirePeers()
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(10);
        foreach (var (id, peer) in _peers)
        {
            if (peer.LastSeen >= cutoff) continue;
            if (_peers.TryRemove(id, out _)) PeerLost?.Invoke("hw:" + id);
        }
    }

    private void SendDatagram(string host, byte[] data)
    {
        try
        {
            var target = host switch
            {
                "broadcast" => _network.Broadcast,
                "multicast" => Coap.Multicast,
                _ => host
            };
            if (target != _network.Broadcast && target != Coap.Multicast && !_network.Contains(target)) return;
            _udp?.Send(data, data.Length, new IPEndPoint(IPAddress.Parse(target), Coap.Port));
        }
        catch (Exception ex) { Log("发送发现报文失败：" + ex.Message); }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            _ = Task.Run(() => HandleIncomingAsync(client, token), token);
        }
    }

    private async Task HandleIncomingAsync(TcpClient client, CancellationToken token)
    {
        var host = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
        try
        {
            if (!_network.Contains(host))
            {
                Log("拒绝非本网段连接");
                client.Close();
                return;
            }
            var peer = _peers.Values.Where(p => p.Host == host).OrderByDescending(p => p.LastSeen).FirstOrDefault();
            if (peer is null && Environment.GetEnvironmentVariable("HWSHARE_TEST_LOOPBACK") != "1")
            {
                Log("拒绝未发现设备的连接");
                client.Close();
                return;
            }
            peer ??= new LanPeer("huawei:test", host, 0, "Test", "Huawei", "phone", DateTime.UtcNow);
            ReceiveSession? session = null;
            lock (_sessionGate)
            {
                if (_activeReceive is not null)
                {
                    Log("已有接收会话，拒绝新连接");
                    client.Close();
                    return;
                }
            }
            session = new ReceiveSession(_identity, _network, client, peer, _settings.Value.DeviceName,
                _settings.Value.DownloadFolder, _stagingPrefix);
            session.Progress += (id, done, total) => ReceiveChanged?.Invoke(new ReceiveUpdate(id, "incoming", done, total, "正在接收"));
            session.Stored += (id, names) => ReceiveChanged?.Invoke(new ReceiveUpdate(id, "stored", 0, 0, "接收完成", names));
            session.Lost += (id, reason) => ReceiveChanged?.Invoke(new ReceiveUpdate(id, "lost", 0, 0, reason));
            session.Log += Log;
            var id = "hr:" + Guid.NewGuid().ToString("N");
            session.Id = id;
            lock (_sessionGate)
            {
                _activeReceive = session;
                _activeReceiveId = id;
            }
            try
            {
                var offer = await session.HandshakeAsync(token).ConfigureAwait(false);
                if (offer is null) return;
                var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _decisions[id] = decision;
                ReceiveAsked?.Invoke(new ReceiveRequest(id, peer.Name, offer.Value.Total, offer.Value.Count));
                bool accepted;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    try
                    {
                        accepted = await decision.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { accepted = false; }
                }
                _decisions.TryRemove(id, out _);
                if (!accepted)
                {
                    await session.RejectAsync(token).ConfigureAwait(false);
                    session.NotifyLost("已拒绝");
                    return;
                }
                await session.RunAsync(token).ConfigureAwait(false);
            }
            finally
            {
                lock (_sessionGate)
                {
                    if (ReferenceEquals(_activeReceive, session))
                    {
                        _activeReceive = null;
                        _activeReceiveId = null;
                    }
                }
                session.Dispose();
            }
        }
        catch (OperationCanceledException) { client.Close(); }
        catch (Exception ex)
        {
            Log("接收失败：" + ex.Message);
            ReceiveChanged?.Invoke(new ReceiveUpdate(_activeReceiveId ?? "", "lost", 0, 0, Friendly(ex)));
            client.Close();
        }
    }

    public bool Answer(string id, bool accept)
    {
        if (_decisions.TryGetValue(id, out var decision))
        {
            decision.TrySetResult(accept);
            return true;
        }
        return false;
    }

    public void Cancel(string id)
    {
        if (id.StartsWith("hr:", StringComparison.Ordinal))
        {
            lock (_sessionGate) _activeReceive?.Cancel();
        }
        else if (_sends.TryGetValue(id, out var cts)) cts.Cancel();
    }

    public async Task SendAsync(string jobId, string peerId, IReadOnlyList<string> files)
    {
        var key = peerId.StartsWith("hw:", StringComparison.Ordinal) ? peerId[3..] : peerId;
        if (!_peers.TryGetValue(key, out var peer))
        {
            SendChanged?.Invoke(new SendUpdate(jobId, "failed", 0, 0, "此设备已不可用。请打开华为分享后重新选择。"));
            return;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime?.Token ?? CancellationToken.None);
        if (!_sends.TryAdd(jobId, cts)) { cts.Dispose(); return; }
        try
        {
            var session = new SendSession(this, _identity, _network, peer, files);
            session.Progress += (done, total) => SendChanged?.Invoke(new SendUpdate(jobId, "sending", done, total, ""));
            session.Log += Log;
            await session.RunAsync(cts.Token).ConfigureAwait(false);
            SendChanged?.Invoke(new SendUpdate(jobId, "sent", 0, 0, ""));
        }
        catch (OperationCanceledException)
        {
            SendChanged?.Invoke(new SendUpdate(jobId, "cancelled", 0, 0, ""));
        }
        catch (Exception ex)
        {
            var message = ex is TransferException transfer ? transfer.Message : Friendly(ex);
            SendChanged?.Invoke(new SendUpdate(jobId, "failed", 0, 0, message));
            Log("发送失败：" + ex.Message);
        }
        finally
        {
            _sends.TryRemove(jobId, out _);
            cts.Dispose();
        }
    }

    private void CancelAll()
    {
        lock (_sessionGate) _activeReceive?.Cancel();
        foreach (var cts in _sends.Values) cts.Cancel();
        foreach (var decision in _decisions.Values) decision.TrySetResult(false);
        _decisions.Clear();
    }

    private static string Friendly(Exception ex) => ex switch
    {
        ProtocolException when ex.Message.Contains("deadline") => "等待手机确认超时。请解锁手机，将华为分享设为“所有人可见（10 分钟）”后重试。",
        ProtocolException when ex.Message.Contains("closed") => "手机在确认前断开了连接。请解锁手机、保持华为分享页面开启，并设为“所有人可见（10 分钟）”后重试。",
        ProtocolException when ex.Message == "phone cancelled transfer" => "对方已取消传输。",
        _ => "华为分享传输失败。"
    };

    internal void Log(string message)
    {
        try { Diagnostic?.Invoke(message); } catch { }
    }

    public void Dispose()
    {
        try { StopAsync().Wait(2000); } catch { }
        _identity.Key.Dispose();
    }
}

internal sealed class TransferException : Exception
{
    public TransferException(string message) : base(message) { }
}
