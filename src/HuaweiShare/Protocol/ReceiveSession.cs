using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HuaweiShare.Protocol;

/// <summary>一次手机入站会话：认证、确认、通道建立和 DFile 接收。</summary>
internal sealed class ReceiveSession : IDisposable
{
    private const uint MetaInfo = 0xFFFF0002;
    private const uint MetaAck = 0xFFFF0008;
    private static readonly byte[] MetaAckText = Encoding.ASCII.GetBytes("META_DEVICE_INFO_ACK\0");
    private const int PreviewMtu = 64 * 1024 * 1024;

    private readonly ShareIdentity _identity;
    private readonly LanNetwork _network;
    private readonly TcpClient _client;
    private readonly LanPeer _peer;
    private readonly string _displayName;
    private readonly string _destination;
    private readonly string _stagingPrefix;
    private readonly CancellationTokenSource _session = new();
    private readonly TaskCompletionSource<string> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NetworkStream _control = null!;
    private byte[] _sessionKey = Array.Empty<byte>();
    private int _count;
    private long _total;
    private string _staging = "";
    private readonly Dictionary<int, ReceivedFile> _files = new();
    private readonly List<TcpListener> _listeners = new();
    private long _received;
    private DateTime _lastProgress;
    private bool _doneSent;
    private bool _storedRaised;
    private string[]? _publishedNames;
    private int _sequence;

    public string Id { get; set; } = "";
    public event Action<string, long, long>? Progress;
    public event Action<string, string[]>? Stored;
    public event Action<string, string>? Lost;
    public event Action<string>? Log;

    private sealed class ReceivedFile
    {
        public required byte[] Name { get; init; }
        public required long Size { get; init; }
        public long Written { get; set; }
        public int Sequence { get; set; }
        public FileStream? Stream { get; set; }
        public DateTime LastWrite { get; set; }
        public bool Complete => Written == Size;
    }

    public ReceiveSession(ShareIdentity identity, LanNetwork network, TcpClient client,
        LanPeer peer, string displayName, string destination, string stagingPrefix)
    {
        _identity = identity;
        _network = network;
        _client = client;
        _peer = peer;
        _displayName = displayName;
        _destination = destination;
        _stagingPrefix = stagingPrefix;
    }

    public void Cancel() => _session.Cancel();

    public void NotifyLost(string reason) => Lost?.Invoke(Id, reason);

    /// <summary>认证开场到加密 offer，返回待接收文件的数量和总大小。</summary>
    public async Task<(int Count, long Total)?> HandshakeAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _session.Token);
        var ct = linked.Token;
        _client.NoDelay = true;
        _control = _client.GetStream();
        var opening = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        if (opening.Module != 8) throw new ProtocolException("unsupported receive session");
        var value = ParseJson(opening.Payload);
        if (Int(value, "CODE") != 4 || Str(value, "DST_BUS_NAME") != "IShareEcologyAuthSession")
            throw new ProtocolException("unsupported receive session");
        var reply = Encode(new Dictionary<string, object?>
        {
            ["CODE"] = 4,
            ["DEVICE_ID"] = _identity.Identity12.ToLowerInvariant(),
            ["PEER_NETWORK_ID"] = _identity.Identity12.ToLowerInvariant(),
            ["API_VERSION"] = 2,
            ["PKG_NAME"] = "ohos.InterConnection.iShare",
            ["SRC_BUS_NAME"] = "IShareEcologyAuthSession",
            ["DST_BUS_NAME"] = "IShareEcologyAuthSession",
            ["REQ_ID"] = "0",
            ["MTU_SIZE"] = 39968,
            ["ROUTE_TYPE"] = 2
        });
        await SendAsync(Wire.Frame(8, 0, 1, reply), ct).ConfigureAwait(false);

        var capabilities = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        var (mode, body) = Wire.UnpackEnvelope(capabilities.Payload);
        if (mode != 0) throw new ProtocolException("expected plaintext capability request");
        SessionCrypto.UnwrapTlv(body, 2);
        await SendAsync(Wire.Frame(9, 0, 0, Wire.Envelope(_identity.DeviceHash, 0, Array.Empty<byte>(),
            Wire.Tlv(3, Wire.Tlv(1, "")))), ct).ConfigureAwait(false);

        var publicKeyRequest = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        (mode, body) = Wire.UnpackEnvelope(publicKeyRequest.Payload);
        if (mode != 0) throw new ProtocolException("expected public key request");
        var peerDer = SessionCrypto.UnwrapTlv(SessionCrypto.UnwrapTlv(body, 6), 1);
        using var peerKey = RSA.Create();
        peerKey.ImportSubjectPublicKeyInfo(peerDer, out _);
        if (peerKey.KeySize != 2048) throw new ProtocolException("unsupported peer public key");
        await SendAsync(Wire.Frame(9, 0, 0, Wire.Envelope(_identity.DeviceHash, 0, Array.Empty<byte>(),
            Wire.Tlv(6, Wire.Tlv(2, _identity.PublicDer)))), ct).ConfigureAwait(false);

        var challengeFrame = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        (mode, body) = Wire.UnpackEnvelope(challengeFrame.Payload);
        if (mode != 3) throw new ProtocolException("expected RSA challenge");
        var challenge = SessionCrypto.UnwrapTlv(SessionCrypto.UnwrapTlv(
            _identity.Key.Decrypt(body, RSAEncryptionPadding.OaepSHA256), 6), 3);
        if (challenge.Length != 48) throw new ProtocolException("invalid challenge length");
        _sessionKey = RandomNumberGenerator.GetBytes(32);
        var encryptedKey = SessionCrypto.AesGcmEncrypt(challenge[16..], challenge[..16], _sessionKey, ReadOnlySpan<byte>.Empty);
        var answer = peerKey.Encrypt(Wire.Tlv(6, Wire.Tlv(4, encryptedKey)), RSAEncryptionPadding.OaepSHA256);
        var metadata = Wire.Tlv(1, RandomNumberGenerator.GetBytes(8));
        await SendAsync(Wire.Frame(9, 0, 0, Wire.Envelope(_identity.DeviceHash, 3, metadata, answer)), ct).ConfigureAwait(false);

        var offerFrame = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        var offer = SessionCrypto.DecryptAppFrame(offerFrame.Payload, _sessionKey);
        var fields = Wire.Tlvs(SessionCrypto.UnwrapTlv(offer, 7));
        var map = fields.ToDictionary(pair => pair.Tag, pair => pair.Value);
        if (!map.TryGetValue(3, out var countBytes) || !map.TryGetValue(4, out var sizeBytes)) return null;
        if (!int.TryParse(Encoding.ASCII.GetString(countBytes), out var count) ||
            !long.TryParse(Encoding.ASCII.GetString(sizeBytes), out var size)) return null;
        if (count is < 1 or > Dfile.MaxFiles || size < 0) return null;
        _count = count;
        _total = size;
        Log?.Invoke($"收到传输请求：{count} 个文件，{size} 字节，来自 {_peer.Name}");
        return (count, size);
    }

    public async Task RejectAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _session.Token);
        await SendAsync(SessionCrypto.EncryptAppFrame(_identity, _sessionKey, Wire.Tlv(1, Wire.Tlv(1, "user_reject")), 5),
            linked.Token).ConfigureAwait(false);
    }

    /// <summary>已接受：打开字节/文件通道并接收，直到手机确认完成。</summary>
    public async Task RunAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _session.Token);
        var ct = linked.Token;
        Directory.CreateDirectory(_destination);
        CleanStaleStaging();
        _staging = Path.Combine(_destination, _stagingPrefix + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_staging);
        await SendAsync(SessionCrypto.EncryptAppFrame(_identity, _sessionKey, Wire.Tlv(1, Wire.Tlv(1, "user_confirm")), 5), ct)
            .ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            var read = Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(90), ct);
            var completed = await Task.WhenAny(read, _finished.Task).ConfigureAwait(false);
            if (completed == _finished.Task) break;
            var frame = await read.ConfigureAwait(false);
            await HandleControlFrameAsync(frame.Module, frame.Payload, ct).ConfigureAwait(false);
        }
        var outcome = await _finished.Task.ConfigureAwait(false);
        if (outcome != "done") throw new ProtocolException(outcome);
        CloseFileStreams();
        var names = _publishedNames ?? Publish();
        RaiseStored(names);
        Log?.Invoke($"接收完成：{string.Join("、", names)}");
    }

    private async Task HandleControlFrameAsync(uint module, byte[] payload, CancellationToken token)
    {
        switch (module)
        {
            case 9:
            {
                var body = SessionCrypto.DecryptAppFrame(payload, _sessionKey);
                foreach (var (tag, value) in Wire.Tlvs(body))
                {
                    var fields = Wire.Tlvs(value).ToDictionary(pair => pair.Tag, pair => pair.Value);
                    switch (tag)
                    {
                        case 4:
                            if (fields.TryGetValue(4, out var requested) && requested.Length > 0 &&
                                Encoding.ASCII.GetString(requested) != _peer.Host)
                                throw new ProtocolException("network request differs from selected phone");
                            {
                                var response = new List<byte>();
                                response.AddRange(Wire.Tlv(1, Array.Empty<byte>()));
                                response.AddRange(Wire.Tlv(2, Array.Empty<byte>()));
                                response.AddRange(Wire.Tlv(3, "true"));
                                response.AddRange(Wire.Tlv(4, _network.Address));
                                await SendAppAsync(Wire.Tlv(5, response.ToArray()), token).ConfigureAwait(false);
                            }
                            break;
                        case 10:
                            if (!fields.TryGetValue(1, out var peerField) || Encoding.ASCII.GetString(peerField) != _peer.Host)
                                throw new ProtocolException("logical peer differs from selected phone");
                            await SendAppAsync(Wire.Tlv(10, Wire.Tlv(1, _network.Address)), token).ConfigureAwait(false);
                            break;
                        case 1:
                            if (fields.TryGetValue(1, out var control) &&
                                (control.AsSpan().SequenceEqual("senderCancel"u8) ||
                                 control.AsSpan().SequenceEqual("receiverCancel"u8) ||
                                 control.AsSpan().SequenceEqual("user_reject"u8)))
                                throw new ProtocolException("phone cancelled transfer");
                            break;
                    }
                }
                break;
            }
            case 21:
            {
                var channel = SessionCrypto.DecodeChannel(Wire.Frame(21, 0, 0, payload), _sessionKey);
                switch (channel.Type)
                {
                    case MetaInfo:
                    {
                        var meta = Encode(new Dictionary<string, object?>
                        {
                            ["DEVICE_NAME"] = _displayName,
                            ["DEVICE_TYPE_ID"] = 12,
                            ["META_NODE_ID"] = _identity.NodeId,
                            ["FLAG"] = 100
                        });
                        await SendChannelAsync((MetaInfo, 5, 0, 0), meta, token).ConfigureAwait(false);
                        await SendChannelAsync((MetaAck, 5, channel.Sequence, 0), MetaAckText, token).ConfigureAwait(false);
                        break;
                    }
                    case MetaAck:
                        break;
                    case 0xFFFF0004 when channel.Module == 16 && channel.Flags == 0:
                    {
                        var listener = NewListener(out var port);
                        var response = Encode(new Dictionary<string, object?>
                        {
                            ["CODE"] = 3,
                            ["P2P_IP"] = _network.Address,
                            ["P2P_PORT"] = port,
                            ["PROTOCOL_TYPE"] = 4
                        });
                        await SendChannelAsync((channel.Type, 16, channel.Sequence, channel.Flags | 1), response, token)
                            .ConfigureAwait(false);
                        _ = Task.Run(() => AcceptByteAsync(listener, token), token);
                        break;
                    }
                    case 0xFFFF0004 when channel.Module == 17 && channel.Flags == 0:
                    {
                        var value = ParseJson(channel.Plain);
                        if (Int(value, "CODE") != 1538 || Str(value, "MY_IP") != _peer.Host ||
                            Str(value, "BUS_NAME") != "IShareReceiverFileSession")
                            throw new ProtocolException("unsupported file endpoint request");
                        var fileKey = Convert.FromBase64String(Str(value, "SESSION_KEY") ?? "");
                        if (fileKey.Length != 32) throw new ProtocolException("unexpected channel key length");
                        var listener = NewListener(out var port);
                        var response = Encode(new Dictionary<string, object?>
                        {
                            ["MY_CHANNEL_ID"] = 1,
                            ["P2P_PORT"] = port,
                            ["MY_IP"] = _network.Address,
                            ["CODE"] = 1538,
                            ["STREAM_TYPE"] = 255,
                            ["PKG_NAME"] = "ohos.InterConnection.iShare",
                            ["BUSINESS_TYPE"] = 3,
                            ["API_VERSION"] = 0,
                            ["TRANS_CAPABILITY"] = 0,
                            ["UDP_CHANNEL_CAPABILITY"] = 0
                        });
                        await SendChannelAsync((channel.Type, 17, channel.Sequence, channel.Flags | 1), response, token)
                            .ConfigureAwait(false);
                        _ = Task.Run(() => AcceptFileAsync(listener, fileKey, token), token);
                        break;
                    }
                }
                break;
            }
        }
    }

    private TcpListener NewListener(out int port)
    {
        for (var candidate = 38790; candidate < 38820; candidate++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Parse(_network.Address), candidate);
                listener.Start();
                _listeners.Add(listener);
                port = candidate;
                return listener;
            }
            catch (SocketException) { }
        }
        var fallback = new TcpListener(IPAddress.Parse(_network.Address), 0);
        fallback.Start();
        _listeners.Add(fallback);
        port = ((IPEndPoint)fallback.LocalEndpoint).Port;
        return fallback;
    }

    private async Task AcceptByteAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            if ((client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() != _peer.Host) return;
            var stream = client.GetStream();
            var handshake = await Wire.ReadFrameAsync(stream, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            var wrapped = Wire.Frame(21, 0, 0, Wire.FrameWithType(Wire.Magic, handshake.Module, handshake.Sequence,
                handshake.Flags, handshake.Payload));
            var (type, module, sequence, flags, plain) = SessionCrypto.DecodeChannel(wrapped, _sessionKey);
            var value = ParseJson(plain);
            if (module != 6 || Int(value, "CODE") != 1 || Str(value, "BUS_NAME") != "IShareReceiverBytesSession")
                throw new ProtocolException("unsupported byte channel request");
            var byteKey = Convert.FromBase64String(Str(value, "SESSION_KEY") ?? "");
            if (byteKey.Length != 32) throw new ProtocolException("unexpected channel key length");
            var response = Encode(new Dictionary<string, object?>
            {
                ["CODE"] = 1,
                ["API_VERSION"] = 2,
                ["MTU_SIZE"] = PreviewMtu,
                ["DEVICE_ID"] = _identity.NodeId,
                ["PKG_NAME"] = "ohos.InterConnection.iShare",
                ["TRANS_CAPABILITY"] = 0,
                ["AUTH_STATE"] = ""
            });
            var reply = SessionCrypto.EncryptChannel(_sessionKey, (type, 6, sequence, flags | 1), response, 0);
            await stream.WriteAsync(reply.AsMemory(24), token).ConfigureAwait(false);
            Log?.Invoke("字节通道已建立");

            var previewAcked = false;
            for (var attempt = 0; attempt < 6 && !previewAcked; attempt++)
            {
                var (seq, previewPlain) = await ReadBytesFrameAsync(stream, byteKey, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
                var body = SessionCrypto.DecryptAppFrame(previewPlain, _sessionKey);
                var commands = Wire.Tlvs(body);
                if (commands.Count == 1 && commands[0].Tag == 8)
                {
                    var fields = Wire.Tlvs(commands[0].Value).ToDictionary(pair => pair.Tag, pair => pair.Value);
                    if (!fields.ContainsKey(11)) throw new ProtocolException("unsupported batch preview");
                    var ack = SessionCrypto.EncryptAppFrame(_identity, _sessionKey, Wire.Tlv(1, Wire.Tlv(8, "previewOK")), 0);
                    await WriteBytesFrameAsync(stream, byteKey, seq, ack.AsMemory(24), token).ConfigureAwait(false);
                    previewAcked = true;
                    Log?.Invoke("文件预览已确认");
                }
                else if (!(commands.Count == 1 && commands[0].Tag == 1 &&
                           Wire.Tlvs(commands[0].Value).Any(field => field.Tag == 15)))
                {
                    throw new ProtocolException("file preview was not acknowledged");
                }
            }
            if (!previewAcked) throw new ProtocolException("file preview acknowledgement limit exceeded");
        }
        catch (Exception ex) when (ex is ProtocolException or IOException or SocketException or OperationCanceledException)
        {
            Log?.Invoke("字节通道结束：" + ex.Message);
        }
    }

    private async Task AcceptFileAsync(TcpListener listener, byte[] fileKey, CancellationToken token)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            if ((client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() != _peer.Host) return;
            var stream = client.GetStream();
            client.NoDelay = true;
            Log?.Invoke("文件通道已建立");
            var settingsSeen = false;
            var transaction = (ushort)0;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
            while (true)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) throw new ProtocolException("batch receive deadline");
                var frame = await ReadDfileFrameAsync(stream, remaining, token).ConfigureAwait(false);
                if (frame.Kind == 8 && !settingsSeen)
                {
                    if (!Dfile.IsSupportedSettings(frame.Payload)) throw new ProtocolException("unsupported batch WLAN settings");
                    await stream.WriteAsync(Dfile.Settings(), token).ConfigureAwait(false);
                    settingsSeen = true;
                    continue;
                }
                if (!settingsSeen) throw new ProtocolException("file settings expected first");
                if (frame.Kind == 11) continue;
                if (frame.Kind == 1)
                {
                    if (frame.Session != 0 || frame.Flags != 0) throw new ProtocolException("batch header transaction mismatch");
                    if (transaction != 0 && frame.Transaction != transaction)
                        throw new ProtocolException("batch header transaction mismatch");
                    transaction = frame.Transaction;
                    var entries = FileBatch.ParseHeader(Dfile.DecryptControl(fileKey, frame), _count);
                    foreach (var (fileId, entry) in entries)
                    {
                        if (_files.TryGetValue(fileId, out var known))
                        {
                            if (!known.Name.AsSpan().SequenceEqual(entry.Name) || known.Size != entry.Size)
                                throw new ProtocolException("batch file ID changed");
                            continue;
                        }
                        _files[fileId] = new ReceivedFile { Name = entry.Name, Size = entry.Size };
                        if (entry.Size == 0)
                            File.WriteAllBytes(Path.Combine(_staging, fileId.ToString()), Array.Empty<byte>());
                    }
                    var total = _files.Values.Sum(f => f.Size);
                    if (total > _total || (_files.Count == _count && total != _total))
                        throw new ProtocolException("batch metadata total differs from accepted offer");
                    var ids = entries.Keys.OrderBy(id => id).ToArray();
                    var ack = new byte[ids.Length * 2];
                    for (var i = 0; i < ids.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(i * 2), (ushort)ids[i]);
                    await stream.WriteAsync(Dfile.EncryptControl(fileKey, Dfile.Packet(2, 0, transaction, ack)), token)
                        .ConfigureAwait(false);
                    await CompleteIfReadyAsync(stream, fileKey, transaction, token).ConfigureAwait(false);
                    deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
                    continue;
                }
                if (frame.Kind == 4 && frame.Transaction == transaction)
                {
                    if (frame.Payload.Length < 6) throw new ProtocolException("short batch DATA");
                    var fileId = BinaryPrimitives.ReadUInt16BigEndian(frame.Payload);
                    if (!_files.TryGetValue(fileId, out var entry) || entry.Complete)
                        throw new ProtocolException("unexpected batch DATA file ID");
                    var chunk = Dfile.DecryptDataChunk(fileKey, frame, (uint)entry.Sequence, fileId);
                    if (entry.Written + chunk.Length > entry.Size) throw new ProtocolException("batch DATA size exceeded");
                    var end = entry.Written + chunk.Length == entry.Size;
                    var expectedFlags = (byte)(end ? 3 : entry.Sequence == 0 ? 0 : 1);
                    if (frame.Flags != expectedFlags) throw new ProtocolException("batch DATA flag mismatch");
                    await WriteStagedAsync(entry, fileId, chunk, token).ConfigureAwait(false);
                    entry.Sequence++;
                    _received += chunk.Length;
                    if (DateTime.UtcNow - _lastProgress > TimeSpan.FromMilliseconds(200))
                    {
                        _lastProgress = DateTime.UtcNow;
                        Progress?.Invoke(Id, _received, _total);
                    }
                    if (end) CloseStream(entry);
                    await CompleteIfReadyAsync(stream, fileKey, transaction, token).ConfigureAwait(false);
                    deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
                    continue;
                }
                if (frame.Kind == 7 && _doneSent)
                {
                    if (Dfile.DecryptControl(fileKey, frame).Length != 0) throw new ProtocolException("invalid batch DONE ACK");
                    TryPublish();
                    _finished.TrySetResult("done");
                    return;
                }
                if (frame.Kind == 9) throw new ProtocolException("phone reset transfer");
                throw new ProtocolException("unsupported batch receive stage");
            }
        }
        catch (OperationCanceledException) { _finished.TrySetResult("cancelled"); }
        catch (Exception ex)
        {
            Log?.Invoke("文件通道失败：" + ex.Message);
            _finished.TrySetResult(ex is ProtocolException ? ex.Message : "receive failed");
        }
    }

    private async Task CompleteIfReadyAsync(NetworkStream stream, byte[] fileKey, ushort transaction, CancellationToken token)
    {
        if (_doneSent || _files.Count != _count || !_files.Values.All(f => f.Complete)) return;
        Progress?.Invoke(Id, _received, _total);
        TryPublish();
        var ids = _files.Keys.OrderBy(id => id).ToArray();
        var done = new byte[ids.Length * 2];
        for (var i = 0; i < ids.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(done.AsSpan(i * 2), (ushort)ids[i]);
        await stream.WriteAsync(Dfile.EncryptControl(fileKey, Dfile.Packet(6, 0, transaction, done)), token)
            .ConfigureAwait(false);
        _doneSent = true;
        Log?.Invoke("已发送 DFile 完成确认，等待对方 ACK");
    }

    private async Task WriteStagedAsync(ReceivedFile entry, int fileId, byte[] chunk, CancellationToken token)
    {
        entry.Stream ??= new FileStream(Path.Combine(_staging, fileId.ToString()), FileMode.Append, FileAccess.Write,
            FileShare.None, 1 << 20, FileOptions.Asynchronous);
        await entry.Stream.WriteAsync(chunk, token).ConfigureAwait(false);
        entry.Written += chunk.Length;
        entry.LastWrite = DateTime.UtcNow;
        if (_files.Values.Count(f => f.Stream is not null) > 40)
        {
            var oldest = _files.Where(pair => pair.Value.Stream is not null && pair.Key != fileId)
                .OrderBy(pair => pair.Value.LastWrite).FirstOrDefault();
            if (oldest.Value is not null) CloseStream(oldest.Value);
        }
    }

    private static void CloseStream(ReceivedFile entry)
    {
        try { entry.Stream?.Dispose(); } catch { }
        entry.Stream = null;
    }

    private void CloseFileStreams()
    {
        foreach (var entry in _files.Values) { try { entry.Stream?.Dispose(); } catch { } entry.Stream = null; }
    }

    private void TryPublish()
    {
        if (_publishedNames is not null) return;
        if (_files.Count != _count || !_files.Values.All(f => f.Complete)) return;
        CloseFileStreams();
        _publishedNames = Publish();
        RaiseStored(_publishedNames);
        Log?.Invoke($"已保存 {_publishedNames.Length} 个文件");
    }

    private void RaiseStored(string[] names)
    {
        if (_storedRaised) return;
        _storedRaised = true;
        Stored?.Invoke(Id, names);
    }

    private string[] Publish()
    {
        Directory.CreateDirectory(_destination);
        var names = new List<string>();
        foreach (var (fileId, entry) in _files.OrderBy(pair => pair.Key))
        {
            var source = Path.Combine(_staging, fileId.ToString());
            if (!File.Exists(source)) continue;
            var name = SafeWindowsName(Encoding.UTF8.GetString(entry.Name));
            var target = UniqueTarget(name);
            File.Move(source, target, false);
            names.Add(Path.GetFileName(target));
        }
        try { Directory.Delete(_staging, true); } catch { }
        return names.ToArray();
    }

    private string UniqueTarget(string name)
    {
        var target = Path.Combine(_destination, name);
        if (!File.Exists(target)) return target;
        var stem = Path.GetFileNameWithoutExtension(name);
        var suffix = Path.GetExtension(name);
        for (var attempt = 1; attempt < 10000; attempt++)
        {
            target = Path.Combine(_destination, $"{stem} ({attempt}){suffix}");
            if (!File.Exists(target)) return target;
        }
        throw new ProtocolException("too many filename collisions");
    }

    private static string SafeWindowsName(string name)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
        var clean = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (clean is "" or "." or "..") clean = "file";
        return clean.Length > 180 ? clean[..180] : clean;
    }

    private void CleanStaleStaging()
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_destination, _stagingPrefix + "*"))
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) > TimeSpan.FromMinutes(10))
                    Directory.Delete(directory, true);
            }
        }
        catch { }
    }

    private async Task SendAppAsync(byte[] body, CancellationToken token) =>
        await SendAsync(SessionCrypto.EncryptAppFrame(_identity, _sessionKey, body, (ulong)Interlocked.Increment(ref _sequence)), token)
            .ConfigureAwait(false);

    private async Task SendChannelAsync((uint Type, uint Module, ulong Sequence, uint Flags) header, byte[] plain, CancellationToken token) =>
        await SendAsync(SessionCrypto.EncryptChannel(_sessionKey, header, plain, (ulong)Interlocked.Increment(ref _sequence)), token)
            .ConfigureAwait(false);

    private async Task SendAsync(byte[] data, CancellationToken token) =>
        await _control.WriteAsync(data, token).ConfigureAwait(false);

    private static async Task<(uint Sequence, byte[] Plain)> ReadBytesFrameAsync(NetworkStream stream, byte[] key,
        TimeSpan timeout, CancellationToken token)
    {
        var header = new byte[16];
        await Wire.ReadExactAsync(stream, header, timeout, token).ConfigureAwait(false);
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        if (magic != Wire.Magic || flags != 0 || size is < 28 or > PreviewMtu + 28)
            throw new ProtocolException("unsupported byte data frame");
        var payload = new byte[size];
        await Wire.ReadExactAsync(stream, payload, timeout, token).ConfigureAwait(false);
        var plain = SessionCrypto.AesGcmDecrypt(key, payload[..12], payload[12..], ReadOnlySpan<byte>.Empty,
            "byte data integrity failed");
        return (sequence, plain);
    }

    private static async Task WriteBytesFrameAsync(NetworkStream stream, byte[] key, uint sequence, ReadOnlyMemory<byte> plain, CancellationToken token)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = SessionCrypto.AesGcmEncrypt(key, nonce, plain.Span, ReadOnlySpan<byte>.Empty);
        var frame = new byte[16 + 12 + cipher.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, Wire.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), (uint)(12 + cipher.Length));
        nonce.CopyTo(frame, 16);
        cipher.CopyTo(frame, 28);
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
    }

    internal static async Task<DfileFrame> ReadDfileFrameAsync(NetworkStream stream, TimeSpan timeout, CancellationToken token)
    {
        var header = new byte[8];
        await Wire.ReadExactAsync(stream, header, timeout, token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6));
        if (header[0] is < 1 or > 14 || size > Dfile.MaxDataPayload) throw new ProtocolException("invalid DFile framing");
        var payload = new byte[size];
        await Wire.ReadExactAsync(stream, payload, timeout, token).ConfigureAwait(false);
        return Dfile.Parse(header, payload);
    }

    internal static JsonElement ParseJson(ReadOnlySpan<byte> data)
    {
        var trimmed = data;
        while (trimmed.Length > 0 && trimmed[^1] == 0) trimmed = trimmed[..^1];
        return JsonDocument.Parse(trimmed.ToArray()).RootElement.Clone();
    }

    internal static byte[] Encode(Dictionary<string, object?> value) =>
        JsonSerializer.SerializeToUtf8Bytes(value).Concat(new byte[] { 0 }).ToArray();

    internal static int Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : int.MinValue;

    internal static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose()
    {
        _session.Cancel();
        CloseFileStreams();
        try { _client.Close(); } catch { }
        foreach (var listener in _listeners) { try { listener.Stop(); } catch { } }
        _listeners.Clear();
        try { if (_staging.Length > 0 && Directory.Exists(_staging)) Directory.Delete(_staging, true); } catch { }
        _session.Dispose();
    }
}
