using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace HuaweiShare.Protocol;

/// <summary>向手机发送：认证、确认、通道建立和 DFile 批次。</summary>
internal sealed class SendSession
{
    private const uint MetaInfo = 0xFFFF0002;
    private const uint MetaAck = 0xFFFF0008;
    private static readonly byte[] MetaAckText = Encoding.ASCII.GetBytes("META_DEVICE_INFO_ACK\0");

    private readonly HuaweiProtocol _owner;
    private readonly ShareIdentity _identity;
    private readonly LanNetwork _network;
    private readonly LanPeer _peer;
    private readonly IReadOnlyList<string> _paths;
    private readonly CancellationTokenSource _session = new();
    private TcpClient _controlClient = null!;
    private NetworkStream _control = null!;
    private byte[] _sessionKey = Array.Empty<byte>();
    private byte[] _deviceHash = Array.Empty<byte>();
    private FileBatch _batch = null!;
    private ulong _sequence = 5;
    private bool _logicalSent;
    private bool _byteRequestSent;
    private bool _metaReplied;
    private bool _byteConnected;
    private bool _fileRequested;
    private TcpClient? _byteClient;
    private NetworkStream? _byteStream;
    private byte[]? _byteKey;
    private long _queued;

    public event Action<long, long>? Progress;
    public event Action<string>? Log;

    public SendSession(HuaweiProtocol owner, ShareIdentity identity, LanNetwork network, LanPeer peer, IReadOnlyList<string> paths)
    {
        _owner = owner;
        _identity = identity;
        _network = network;
        _peer = peer;
        _paths = paths;
    }

    public async Task RunAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _session.Token);
        var ct = linked.Token;
        _batch = FileBatch.FromPaths(_paths, ct);
        Progress?.Invoke(0, _batch.Size);

        _controlClient = new TcpClient(new IPEndPoint(IPAddress.Parse(_network.Address), 0));
        await _controlClient.ConnectAsync(_peer.Host, _peer.Port, ct).ConfigureAwait(false);
        _controlClient.NoDelay = true;
        _control = _controlClient.GetStream();
        Log?.Invoke($"连接 {_peer.Name} {_peer.Host}:{_peer.Port}");

        await OpenAuthAsync(ct).ConfigureAwait(false);
        var offer = FileBatch.Offer(_batch, _owner.DisplayName);
        await SendAppAsync(offer, ct).ConfigureAwait(false);
        Log?.Invoke("已发送文件请求，等待手机确认");

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new ProtocolException("response deadline");
            var frame = await Wire.ReadFrameAsync(_control, remaining, ct).ConfigureAwait(false);
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            if (frame.Module == 9)
            {
                var body = SessionCrypto.DecryptAppFrame(frame.Payload, _sessionKey);
                Log?.Invoke($"应用帧 seq={frame.Sequence}：{Convert.ToHexString(body)}");
                foreach (var (tag, value) in Wire.Tlvs(body))
                {
                    var fields = Wire.Tlvs(value).ToDictionary(pair => pair.Tag, pair => pair.Value);
                    if (tag == 1 && fields.TryGetValue(1, out var control) &&
                        (control.AsSpan().SequenceEqual("user_reject"u8) || control.AsSpan().SequenceEqual("receiverCancel"u8)))
                        throw new TransferException("对方已拒绝接收文件。首次传输时，请在手机的华为分享中选择“所有人可见”；之后选择“仅分享过的设备可见”也可接收。");
                    if (tag == 1 && fields.TryGetValue(1, out control) && control.AsSpan().SequenceEqual("user_confirm"u8))
                    {
                        if (!_logicalSent)
                        {
                            // 部分鸿蒙版本会忽略不带网络信息的逻辑连接，先要一次对端网络元数据。
                            Log?.Invoke($"网络请求：IP={_network.Address}");
                            var request = new List<byte>();
                            request.AddRange(Wire.Tlv(1, Array.Empty<byte>()));
                            request.AddRange(Wire.Tlv(2, Array.Empty<byte>()));
                            request.AddRange(Wire.Tlv(3, Array.Empty<byte>()));
                            request.AddRange(Wire.Tlv(4, _network.Address));
                            await SendAppAsync(Wire.Tlv(4, request.ToArray()), ct).ConfigureAwait(false);
                        }
                    }
                    if (tag == 5 && !_logicalSent)
                    {
                        _logicalSent = true;
                        Log?.Invoke($"逻辑连接：IP={_network.Address}");
                        await SendAppAsync(Wire.Tlv(10, Wire.Tlv(1, _network.Address)), ct).ConfigureAwait(false);
                    }
                    if (tag == 10 && fields.TryGetValue(1, out var logical) && Encoding.ASCII.GetString(logical) != _peer.Host)
                        throw new ProtocolException("logical peer differs from selected phone");
                }
            }
            else if (frame.Module == 21)
            {
                var channel = SessionCrypto.DecodeChannel(Wire.Frame(21, 0, 0, frame.Payload), _sessionKey);
                Log?.Invoke($"通道帧 type=0x{channel.Type:X8} module={channel.Module} seq={channel.Sequence} flags={channel.Flags} len={channel.Plain.Length}");
                switch (channel.Type)
                {
                    case MetaInfo:
                        if (!_metaReplied)
                        {
                            _metaReplied = true;
                            // 与接收路径一致：同一通道序号回元数据，再回 ACK。
                            await SendChannelAsync((MetaInfo, 5, channel.Sequence, 0), MetaJson(), ct).ConfigureAwait(false);
                            await SendChannelAsync((MetaAck, 5, channel.Sequence, 0), MetaAckText, ct).ConfigureAwait(false);
                        }
                        break;
                    case MetaAck:
                        await SendChannelAsync((MetaAck, 5, channel.Sequence, 0), MetaAckText, ct).ConfigureAwait(false);
                        await RequestByteChannelAsync(ct).ConfigureAwait(false);
                        break;
                    case 0xFFFF0004 when channel.Module == 16 && (channel.Flags & 1) != 0 && !_byteConnected:
                        _byteConnected = true;
                        await ConnectByteAsync(channel.Plain, ct).ConfigureAwait(false);
                        break;
                    case 0xFFFF0004 when channel.Module == 17 && (channel.Flags & 1) != 0 && !_fileRequested:
                    {
                        _fileRequested = true;
                        var value = ReceiveSession.ParseJson(channel.Plain);
                        var address = ReceiveSession.Str(value, "MY_IP") ?? "";
                        var port = ReceiveSession.Int(value, "P2P_PORT");
                        if (address != _peer.Host || port is < 1 or > 65535)
                            throw new ProtocolException("file endpoint differs from selected phone");
                        await SendFilesAsync(address, port, ct).ConfigureAwait(false);
                        return;
                    }
                }
            }
        }
    }

    private static byte[] FirstTlv(byte[] data, int expectedTag)
    {
        var offset = 0;
        var tag = Wire.ReadVarint(data, ref offset);
        var size = Wire.ReadVarint(data, ref offset);
        if (tag != expectedTag || size > data.Length - offset) throw new ProtocolException("unexpected TLV");
        return data[offset..(offset + size)];
    }

    private byte[] MetaJson() => ReceiveSession.Encode(new Dictionary<string, object?>
    {
        ["DEVICE_NAME"] = _owner.DisplayName,
        ["DEVICE_TYPE_ID"] = 12,
        ["META_NODE_ID"] = _identity.NodeId,
        ["FLAG"] = 100
    });

    private async Task OpenAuthAsync(CancellationToken token)
    {
        var opening = ReceiveSession.Encode(new Dictionary<string, object?>
        {
            ["CODE"] = 4,
            ["DEVICE_ID"] = _identity.Identity12,
            ["PEER_NETWORK_ID"] = _identity.Identity12,
            ["PKG_NAME"] = "ohos.InterConnection.iShare",
            ["SRC_BUS_NAME"] = "IShareEcologyAuthSession",
            ["DST_BUS_NAME"] = "IShareEcologyAuthSession",
            ["REQ_ID"] = "0",
            ["API_VERSION"] = 2,
            ["MTU_SIZE"] = 39968,
            ["ROUTE_TYPE"] = 2
        });
        await _control.WriteAsync(Wire.Frame(8, 1, 0, opening), token).ConfigureAwait(false);
        var reply = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
        var value = ReceiveSession.ParseJson(reply.Payload);
        if (reply.Module != 8 || reply.Flags != 1 || ReceiveSession.Int(value, "CODE") != 4)
            throw new ProtocolException("auth channel opening failed");

        var capabilityFields = new List<byte>();
        capabilityFields.AddRange(Wire.Tlv(1, "1"));
        capabilityFields.AddRange(Wire.Tlv(2, "1.0.0"));
        capabilityFields.AddRange(Wire.Tlv(3, Environment.OSVersion.Version.ToString()));
        capabilityFields.AddRange(Wire.Tlv(4, "x64"));
        await SendEnvelopeAsync(0, Array.Empty<byte>(), Wire.Tlv(2, capabilityFields.ToArray()), 2, token).ConfigureAwait(false);
        var capabilityFrame = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
        var (capabilityMode, capabilityBody) = Wire.UnpackEnvelope(capabilityFrame.Payload);
        Log?.Invoke("能力响应：" + Convert.ToHexString(capabilityBody));
        if (capabilityMode != 0) throw new ProtocolException("peer did not acknowledge capability request");
        var capabilityTlvs = Wire.Tlvs(capabilityBody);
        var versionField = capabilityTlvs.FirstOrDefault(item => item.Tag == 3);
        if (versionField.Value is null) throw new ProtocolException("peer did not acknowledge capability request");
        // 鸿蒙会在 tag 1 后追加能力字段，版本只取第一个 TLV。
        var versionText = Encoding.ASCII.GetString(FirstTlv(versionField.Value, 1));
        var secureVersion = versionText.Length is > 0 and <= 10 && versionText.All(char.IsDigit) && (int.Parse(versionText) & 1) == 1;

        await SendEnvelopeAsync(0, Array.Empty<byte>(), Wire.Tlv(6, Wire.Tlv(1, _identity.PublicDer)), 3, token)
            .ConfigureAwait(false);
        var peerPacket = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        var (peerMode, peerBody) = Wire.UnpackEnvelope(peerPacket.Payload);
        if (peerMode != 0) throw new ProtocolException("expected plaintext public key");
        var peerDer = SessionCrypto.UnwrapTlv(SessionCrypto.UnwrapTlv(peerBody, 6), 2);
        using var peerKey = RSA.Create();
        peerKey.ImportSubjectPublicKeyInfo(peerDer, out _);
        if (peerKey.KeySize != 2048) throw new ProtocolException("unexpected public key type");

        var nonce = RandomNumberGenerator.GetBytes(16);
        var key = RandomNumberGenerator.GetBytes(32);
        var plaintext = Wire.Tlv(6, Wire.Tlv(3, nonce.Concat(key).ToArray()));
        var cipher = Oaep.Encrypt(peerKey, plaintext, secureVersion);
        var metadata = Wire.Tlv(1, RandomNumberGenerator.GetBytes(8));
        await SendEnvelopeAsync(3, metadata, cipher, 4, token).ConfigureAwait(false);

        var answerFrame = await Wire.ReadFrameAsync(_control, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
        var (answerMode, answerBody) = Wire.UnpackEnvelope(answerFrame.Payload);
        if (answerMode != 3) throw new ProtocolException("expected RSA response");
        var decrypted = Oaep.Decrypt(_identity.Key, answerBody, secureVersion);
        var encryptedKey = SessionCrypto.UnwrapTlv(SessionCrypto.UnwrapTlv(decrypted, 6), 4);
        _sessionKey = SessionCrypto.AesGcmDecrypt(key, nonce, encryptedKey, ReadOnlySpan<byte>.Empty,
            "session key integrity verification failed");
        if (_sessionKey.Length != 32) throw new ProtocolException("unexpected session key size");
        _deviceHash = _identity.DeviceHash;
        Log?.Invoke("认证握手完成");
    }

    private async Task RequestByteChannelAsync(CancellationToken token)
    {
        if (_byteRequestSent) return;
        _byteRequestSent = true;
        var port = ReservePort();
        var value = ReceiveSession.Encode(new Dictionary<string, object?>
        {
            ["CODE"] = 3,
            ["P2P_IP"] = _network.Address,
            ["P2P_PORT"] = port,
            ["PROTOCOL_TYPE"] = 4
        });
        await SendChannelAsync((0xFFFF0004, 16, (ulong)RandomNumberGenerator.GetInt32(int.MaxValue), 0), value, token)
            .ConfigureAwait(false);
    }

    private int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Parse(_network.Address), 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task ConnectByteAsync(byte[] plain, CancellationToken token)
    {
        var value = ReceiveSession.ParseJson(plain);
        var address = ReceiveSession.Str(value, "P2P_IP") ?? "";
        var port = ReceiveSession.Int(value, "P2P_PORT");
        if (address != _peer.Host || port is < 1 or > 65535) throw new ProtocolException("byte endpoint differs from selected phone");
        _byteKey = RandomNumberGenerator.GetBytes(32);
        _byteClient = new TcpClient(new IPEndPoint(IPAddress.Parse(_network.Address), 0));
        await _byteClient.ConnectAsync(address, port, token).ConfigureAwait(false);
        _byteClient.NoDelay = true;
        _byteStream = _byteClient.GetStream();
        var handshake = ReceiveSession.Encode(new Dictionary<string, object?>
        {
            ["CODE"] = 1,
            ["API_VERSION"] = 2,
            ["BUS_NAME"] = "IShareReceiverBytesSession",
            ["CLIENT_BUS_NAME"] = "IShareSenderBytesSession",
            ["PKG_NAME"] = "ohos.InterConnection.iShare",
            ["MTU_SIZE"] = 4194304,
            ["TRANS_CAPABILITY"] = 0,
            ["ROUTE_TYPE"] = 2,
            ["DEVICE_ID"] = _identity.Identity12,
            ["BUSINESS_TYPE"] = 1,
            ["TRANS_FLAGS"] = 2,
            ["SESSION_KEY"] = Convert.ToBase64String(_byteKey)
        });
        var frame = SessionCrypto.EncryptChannel(_sessionKey,
            (Wire.Magic, 6, (ulong)RandomNumberGenerator.GetInt32(int.MaxValue), 0x94), handshake, 0);
        await _byteStream.WriteAsync(frame.AsMemory(24), token).ConfigureAwait(false);

        var response = await Wire.ReadFrameAsync(_byteStream, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        var wrapped = Wire.Frame(21, 0, 0, Wire.FrameWithType(Wire.Magic, response.Module, response.Sequence,
            response.Flags, response.Payload));
        var (_, module, _, flags, responsePlain) = SessionCrypto.DecodeChannel(wrapped, _sessionKey);
        var reply = ReceiveSession.ParseJson(responsePlain);
        if (module != 6 || (flags & 1) == 0 || ReceiveSession.Int(reply, "CODE") != 1 || reply.TryGetProperty("ERR_CODE", out _))
            throw new ProtocolException("byte handshake was not acknowledged");
        Log?.Invoke("字节通道已建立");

        var fileKey = RandomNumberGenerator.GetBytes(32);
        var fileHandshake = ReceiveSession.Encode(new Dictionary<string, object?>
        {
            ["MY_CHANNEL_ID"] = 1,
            ["MY_IP"] = _network.Address,
            ["DEVICE_ID"] = _identity.Identity12,
            ["CODE"] = 1538,
            ["API_VERSION"] = 2,
            ["BUSINESS_TYPE"] = 3,
            ["STREAM_TYPE"] = 255,
            ["CHANNEL_TYPE"] = 1,
            ["UDP_CONN_TYPE"] = 1,
            ["BUS_NAME"] = "IShareReceiverFileSession",
            ["CLIENT_BUS_NAME"] = "IShareSenderFileSession",
            ["PKG_NAME"] = "ohos.InterConnection.iShare",
            ["TRANS_CAPABILITY"] = 0,
            ["SESSION_KEY"] = Convert.ToBase64String(fileKey)
        });
        _pendingFileKey = fileKey;
        await SendChannelAsync((0xFFFF0004, 17, (ulong)RandomNumberGenerator.GetInt32(int.MaxValue), 0), fileHandshake, token)
            .ConfigureAwait(false);
    }

    private byte[]? _pendingFileKey;

    private async Task SendFilesAsync(string address, int port, CancellationToken token)
    {
        var fileKey = _pendingFileKey ?? throw new ProtocolException("file channel key missing");
        using var client = new TcpClient(new IPEndPoint(IPAddress.Parse(_network.Address), 0));
        await client.ConnectAsync(address, port, token).ConfigureAwait(false);
        client.NoDelay = true;
        var stream = client.GetStream();
        Log?.Invoke("文件通道已建立");

        await stream.WriteAsync(Dfile.Settings(), token).ConfigureAwait(false);
        var settings = await ReceiveSession.ReadDfileFrameAsync(stream, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        if (settings.Kind != 8 || !Dfile.IsSupportedSettings(settings.Payload))
            throw new ProtocolException("unsupported DFile settings");
        Log?.Invoke("DFile 参数已协商");

        await SendPreviewAsync(token).ConfigureAwait(false);
        Log?.Invoke("文件预览已确认");

        var incoming = Channel.CreateUnbounded<DfileFrame>();
        using var readerCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reader = Task.Run(async () =>
        {
            try
            {
                while (!readerCts.IsCancellationRequested)
                {
                    var frame = await ReceiveSession.ReadDfileFrameAsync(stream, TimeSpan.FromSeconds(120), readerCts.Token)
                        .ConfigureAwait(false);
                    if (!incoming.Writer.TryWrite(frame)) return;
                }
            }
            catch (Exception ex) when (ex is ProtocolException or IOException or OperationCanceledException or SocketException)
            {
                incoming.Writer.TryComplete(ex);
            }
        }, readerCts.Token);

        try
        {
            foreach (var packet in FileBatch.Headers(_batch))
                await stream.WriteAsync(Dfile.EncryptControl(fileKey, packet), token).ConfigureAwait(false);
            Log?.Invoke($"已发送文件清单（{_batch.Count} 个）");

            var sent = new HashSet<int>();
            var done = new HashSet<int>();
            while (true)
            {
                var frame = await ReadAckAsync(incoming.Reader, token).ConfigureAwait(false);
                if (frame.Kind == 11) continue;
                // 类型 5 是手机在传输中发来的进度/保活，忽略后继续。
                if (frame.Kind == 5) continue;
                if (frame.Kind == 9) throw new ProtocolException("phone reset transfer");
                if (frame.Kind is not (2 or 3 or 6)) throw new ProtocolException("unexpected batch control frame");
                var payload = Dfile.DecryptControl(fileKey, frame);
                var ids = ParseIds(payload, _batch.Count);
                if (frame.Kind == 6)
                {
                    if (!ids.All(sent.Contains)) throw new ProtocolException("premature batch DONE");
                    done.UnionWith(ids);
                    if (done.Count == _batch.Count)
                    {
                        await stream.WriteAsync(Dfile.EncryptControl(fileKey, Dfile.Packet(7, 0, 1, Array.Empty<byte>())), token)
                            .ConfigureAwait(false);
                        Progress?.Invoke(_batch.Size, _batch.Size);
                        return;
                    }
                    continue;
                }
                foreach (var id in ids)
                {
                    if (!sent.Add(id)) continue;
                    var entry = _batch.Entries[id - 1];
                    await SendFileAsync(stream, fileKey, id, entry, token).ConfigureAwait(false);
                }
                Progress?.Invoke(_queued, _batch.Size);
            }
        }
        finally
        {
            readerCts.Cancel();
            try { await reader.ConfigureAwait(false); } catch { }
        }
    }

    private async Task SendFileAsync(NetworkStream stream, byte[] fileKey, int fileId, BatchEntry entry,
        CancellationToken token)
    {
        using var source = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
            FileOptions.SequentialScan);
        var buffer = new byte[Dfile.ChunkSize];
        var lastReport = DateTime.UtcNow;
        uint sequence = 0;
        long offset = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            var end = offset + read == entry.Size;
            var flags = (byte)(end ? 3 : sequence == 0 ? 0 : 1);
            var packet = Dfile.DataChunk(fileKey, buffer.AsSpan(0, read), sequence, flags, fileId);
            await stream.WriteAsync(packet, token).ConfigureAwait(false);
            offset += read;
            _queued += read;
            sequence++;
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(200))
            {
                lastReport = DateTime.UtcNow;
                Progress?.Invoke(_queued, _batch.Size);
            }
        }
    }

    private async Task<DfileFrame> ReadAckAsync(ChannelReader<DfileFrame> reader, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            return await reader.ReadAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ProtocolException("batch send deadline");
        }
    }

    private static int[] ParseIds(byte[] payload, int count)
    {
        if (payload.Length == 0 || payload.Length % 2 != 0) throw new ProtocolException("invalid file ID list");
        var ids = new int[payload.Length / 2];
        for (var i = 0; i < ids.Length; i++) ids[i] = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(i * 2));
        if (ids.Distinct().Count() != ids.Length || ids.Any(id => id < 1 || id > count))
            throw new ProtocolException("unknown or duplicate file ID");
        return ids;
    }

    private async Task SendPreviewAsync(CancellationToken token)
    {
        if (_byteStream is null || _byteKey is null) throw new ProtocolException("file transport must be ready before preview");
        var inner = SessionCrypto.EncryptAppFrame(_identity, _sessionKey, FileBatch.Preview(_batch), 0);
        await WriteBytesFrameAsync(_byteStream, _byteKey, 0, inner.AsMemory(24), token).ConfigureAwait(false);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var (_, plain) = await ReadBytesFrameAsync(_byteStream, _byteKey, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            var body = SessionCrypto.DecryptAppFrame(plain, _sessionKey);
            var commands = Wire.Tlvs(body);
            if (commands.Count == 1 && commands[0].Tag == 1 &&
                Wire.Tlvs(commands[0].Value).Any(field => field.Tag == 8 && field.Value.AsSpan().SequenceEqual("previewOK"u8)))
                return;
            if (!(commands.Count == 1 && commands[0].Tag == 1 &&
                  Wire.Tlvs(commands[0].Value).Any(field => field.Tag == 15))) break;
        }
        throw new ProtocolException("file preview was not acknowledged");
    }

    private static async Task WriteBytesFrameAsync(NetworkStream stream, byte[] key, uint sequence, ReadOnlyMemory<byte> plain,
        CancellationToken token)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(nonce, sequence);
        RandomNumberGenerator.Fill(nonce.AsSpan(4));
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

    private static async Task<(uint Sequence, byte[] Plain)> ReadBytesFrameAsync(NetworkStream stream, byte[] key,
        TimeSpan timeout, CancellationToken token)
    {
        var header = new byte[16];
        await Wire.ReadExactAsync(stream, header, timeout, token).ConfigureAwait(false);
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        if (magic != Wire.Magic || size > 64 * 1024 * 1024 + 28) throw new ProtocolException("unsupported byte data frame");
        var payload = new byte[size];
        await Wire.ReadExactAsync(stream, payload, timeout, token).ConfigureAwait(false);
        return (sequence, SessionCrypto.AesGcmDecrypt(key, payload[..12], payload[12..], ReadOnlySpan<byte>.Empty,
            "byte data integrity failed"));
    }

    private Task SendEnvelopeAsync(int mode, byte[] metadata, byte[] body, ulong sequence, CancellationToken token) =>
        _control.WriteAsync(Wire.Frame(9, sequence, 0, Wire.Envelope(_identity.DeviceHash, mode, metadata, body)), token).AsTask();

    private Task SendAppAsync(byte[] body, CancellationToken token) =>
        _control.WriteAsync(SessionCrypto.EncryptAppFrame(_identity, _sessionKey, body, _sequence++), token).AsTask();

    private Task SendChannelAsync((uint Type, uint Module, ulong Sequence, uint Flags) header, byte[] plain, CancellationToken token) =>
        _control.WriteAsync(SessionCrypto.EncryptChannel(_sessionKey, header, plain, _sequence++), token).AsTask();

    public void Cancel() => _session.Cancel();

    public void Dispose()
    {
        _session.Cancel();
        try { _byteClient?.Close(); } catch { }
        try { _controlClient?.Close(); } catch { }
        _session.Dispose();
    }
}

/// <summary>RSAES-OAEP：SHA-256，MGF1 哈希可单独协商。</summary>
internal static class Oaep
{
    public static byte[] Encrypt(RSA key, byte[] message, bool mgfSha1)
    {
        if (!mgfSha1)
            return key.Encrypt(message, RSAEncryptionPadding.OaepSHA256);
        var parameters = key.ExportParameters(false);
        var k = parameters.Modulus!.Length;
        var hLen = 32;
        if (message.Length > k - 2 * hLen - 2) throw new ProtocolException("OAEP message too long");
        var label = SHA256.HashData(Array.Empty<byte>());
        var db = new byte[k - hLen - 1];
        label.CopyTo(db, 0);
        var padding = k - message.Length - 2 * hLen - 2;
        db[hLen + padding] = 1;
        message.CopyTo(db, hLen + padding + 1);
        var seed = RandomNumberGenerator.GetBytes(hLen);
        var dbMask = Mgf1(seed, k - hLen - 1, mgfSha1);
        for (var i = 0; i < db.Length; i++) db[i] ^= dbMask[i];
        var seedMask = Mgf1(db, hLen, mgfSha1);
        for (var i = 0; i < seed.Length; i++) seed[i] ^= seedMask[i];
        var em = new byte[k];
        seed.CopyTo(em, 1);
        db.CopyTo(em, 1 + hLen);
        var value = new System.Numerics.BigInteger(em, isUnsigned: true, isBigEndian: true);
        var modulus = new System.Numerics.BigInteger(parameters.Modulus!, isUnsigned: true, isBigEndian: true);
        var exponent = new System.Numerics.BigInteger(parameters.Exponent!, isUnsigned: true, isBigEndian: true);
        var cipher = System.Numerics.BigInteger.ModPow(value, exponent, modulus);
        var output = cipher.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (output.Length < k)
        {
            var padded = new byte[k];
            output.CopyTo(padded, k - output.Length);
            output = padded;
        }
        return output;
    }

    public static byte[] Decrypt(RSA key, byte[] ciphertext, bool mgfSha1)
    {
        if (!mgfSha1)
            return key.Decrypt(ciphertext, RSAEncryptionPadding.OaepSHA256);
        var parameters = key.ExportParameters(true);
        var k = parameters.Modulus!.Length;
        var c = new System.Numerics.BigInteger(ciphertext, isUnsigned: true, isBigEndian: true);
        var modulus = new System.Numerics.BigInteger(parameters.Modulus!, isUnsigned: true, isBigEndian: true);
        var d = new System.Numerics.BigInteger(parameters.D!, isUnsigned: true, isBigEndian: true);
        var m = System.Numerics.BigInteger.ModPow(c, d, modulus);
        var em = m.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (em.Length < k)
        {
            var padded = new byte[k];
            em.CopyTo(padded, k - em.Length);
            em = padded;
        }
        var hLen = 32;
        var maskedSeed = em[1..(1 + hLen)];
        var maskedDb = em[(1 + hLen)..];
        var seedMask = Mgf1(maskedDb, hLen, mgfSha1);
        var seed = new byte[hLen];
        for (var i = 0; i < hLen; i++) seed[i] = (byte)(maskedSeed[i] ^ seedMask[i]);
        var dbMask = Mgf1(seed, k - hLen - 1, mgfSha1);
        var db = new byte[maskedDb.Length];
        for (var i = 0; i < db.Length; i++) db[i] = (byte)(maskedDb[i] ^ dbMask[i]);
        var label = SHA256.HashData(Array.Empty<byte>());
        if (!db.AsSpan(0, hLen).SequenceEqual(label)) throw new ProtocolException("OAEP label mismatch");
        var index = hLen;
        while (index < db.Length && db[index] == 0) index++;
        if (index >= db.Length || db[index] != 1) throw new ProtocolException("OAEP padding mismatch");
        return db[(index + 1)..];
    }

    private static byte[] Mgf1(byte[] seed, int length, bool sha1)
    {
        var output = new byte[length];
        var offset = 0;
        for (var counter = 0; offset < length; counter++)
        {
            var input = new byte[seed.Length + 4];
            seed.CopyTo(input, 0);
            BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(seed.Length), (uint)counter);
            var digest = sha1 ? SHA1.HashData(input) : SHA256.HashData(input);
            var take = Math.Min(digest.Length, length - offset);
            digest.AsSpan(0, take).CopyTo(output.AsSpan(offset));
            offset += take;
        }
        return output;
    }
}
