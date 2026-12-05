using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace HuaweiShare.Protocol;

/// <summary>RSA-2048 身份、鸿蒙密钥哈希和 AES-GCM 会话加密。</summary>
internal sealed class ShareIdentity
{
    public required RSA Key { get; init; }
    public required byte[] PublicDer { get; init; }
    public required byte[] DeviceHash { get; init; }   // 16 个 ASCII 十六进制字符
    public required string Identity12 { get; init; }   // ProtocolV2 身份，大写十六进制
    public required string NodeId { get; init; }       // 64 个十六进制字符

    public static ShareIdentity LoadOrCreate(string path)
    {
        RSA? key = null;
        if (File.Exists(path))
        {
            try
            {
                var candidate = RSA.Create();
                candidate.ImportFromPem(File.ReadAllText(path));
                if (candidate.KeySize == 2048) key = candidate;
                else candidate.Dispose();
            }
            catch { }
        }
        if (key is null)
        {
            key = RSA.Create(2048);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = path + "." + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
            File.WriteAllText(temporary, key.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
            File.Move(temporary, path, true);
        }
        return FromKey(key);
    }

    public static ShareIdentity FromKey(RSA key)
    {
        var der = key.ExportSubjectPublicKeyInfo();
        var digest = KeyHash(der);
        return new ShareIdentity
        {
            Key = key,
            PublicDer = der,
            DeviceHash = Encoding.ASCII.GetBytes(Convert.ToHexString(digest.AsSpan(0, 8))),
            Identity12 = Convert.ToHexString(digest.AsSpan(0, 6)),
            NodeId = MetaNodeId(der)
        };
    }

    public static byte[] KeyHash(byte[] publicDer)
    {
        using var hmac = new HMACSHA256(publicDer.AsSpan(0, 16).ToArray());
        return hmac.ComputeHash(publicDer);
    }

    private static string MetaNodeId(byte[] publicDer)
    {
        using var hmac = new HMACSHA256(publicDer.AsSpan(0, 16).ToArray());
        var message = new byte[18 + publicDer.Length];
        Encoding.ASCII.GetBytes("anDrop META_NODE_ID\0").CopyTo(message, 0);
        publicDer.CopyTo(message, 18);
        return Convert.ToHexString(hmac.ComputeHash(message));
    }
}

internal static class SessionCrypto
{
    public static byte[] EncryptAppFrame(ShareIdentity identity, byte[] sessionKey, ReadOnlySpan<byte> body, ulong sequence)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var cipher = AesGcmEncrypt(sessionKey, nonce, body, ReadOnlySpan<byte>.Empty);
        var metadata = Wire.Tlv(1, nonce);
        var envelope = Wire.Envelope(identity.DeviceHash, 2, metadata, cipher);
        return Wire.Frame(9, sequence, 0, envelope);
    }

    public static byte[] DecryptAppFrame(ReadOnlySpan<byte> framePayload, byte[] sessionKey)
    {
        var (mode, body) = Wire.UnpackEnvelope(framePayload);
        if (mode != 2) throw new ProtocolException("expected AES control response");
        // 元数据夹在信封头和密文之间，需重新遍历信封。
        var offset = 16;
        Wire.ReadVarint(framePayload, ref offset); // version
        Wire.ReadVarint(framePayload, ref offset); // protocol
        Wire.ReadVarint(framePayload, ref offset); // mode
        var metadataSize = Wire.ReadVarint(framePayload, ref offset);
        var metadata = framePayload.Slice(offset, metadataSize).ToArray();
        var nonce = UnwrapTlv(metadata, 1);
        if (nonce.Length is not (12 or 16)) throw new ProtocolException("unexpected AES nonce size");
        return AesGcmDecrypt(sessionKey, nonce, body, ReadOnlySpan<byte>.Empty, "control integrity verification failed");
    }

    public static byte[] EncryptChannel(byte[] key, (uint Type, uint Module, ulong Sequence, uint Flags) header, ReadOnlySpan<byte> plain, ulong sequence)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = AesGcmEncrypt(key, nonce, plain, ReadOnlySpan<byte>.Empty);
        var payload = new byte[12 + cipher.Length];
        nonce.CopyTo(payload, 0);
        cipher.CopyTo(payload, 12);
        var inner = Wire.FrameWithType(header.Type, header.Module, header.Sequence, header.Flags, payload);
        // 通道独占 socket 时，内层头与帧头占同样的槽位。
        return Wire.Frame(21, sequence, 0, inner);
    }

    public static (uint Type, uint Module, ulong Sequence, uint Flags, byte[] Plain) DecodeChannel(ReadOnlySpan<byte> data, byte[] key)
    {
        if (data.Length < 2 * Wire.HeaderSize + 28) throw new ProtocolException("truncated channel frame");
        var outer = Wire.ReadInnerHeader(data);
        if (outer.Type != Wire.Magic || outer.Module != 21 || outer.Length != data.Length - Wire.HeaderSize)
            throw new ProtocolException("invalid channel framing");
        var inner = Wire.ReadInnerHeader(data[Wire.HeaderSize..]);
        if (inner.Length != data.Length - 2 * Wire.HeaderSize) throw new ProtocolException("invalid inner channel length");
        var nonce = data.Slice(2 * Wire.HeaderSize, 12).ToArray();
        var plain = AesGcmDecrypt(key, nonce, data[(2 * Wire.HeaderSize + 12)..], ReadOnlySpan<byte>.Empty,
            "channel integrity verification failed");
        return (inner.Type, inner.Module, inner.Sequence, inner.Flags, plain);
    }

    public static byte[] AesGcmEncrypt(byte[] key, byte[] nonce, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad) =>
        Gcm.Encrypt(key, nonce, plain, aad);

    public static byte[] AesGcmDecrypt(byte[] key, byte[] nonce, ReadOnlySpan<byte> cipherAndTag, ReadOnlySpan<byte> aad, string error)
    {
        if (cipherAndTag.Length < 16) throw new ProtocolException("truncated AES payload");
        var cipher = cipherAndTag[..^16];
        var tag = cipherAndTag[^16..];
        return Gcm.Decrypt(key, nonce, cipher, tag, aad, error);
    }

    public static byte[] UnwrapTlv(ReadOnlySpan<byte> data, int expectedTag)
    {
        var offset = 0;
        var tag = Wire.ReadVarint(data, ref offset);
        var size = Wire.ReadVarint(data, ref offset);
        if (tag != expectedTag || offset + size != data.Length) throw new ProtocolException("unexpected TLV");
        return data[offset..].ToArray();
    }
}

