using System.IO;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HuaweiShare.Protocol;

internal readonly record struct DfileFrame(byte Kind, byte Flags, ushort Session, ushort Transaction, byte[] Payload);

/// <summary>DFile 帧、控制加密和文件批次。</summary>
internal static class Dfile
{
    public const int MaxDataPayload = 14720;
    public const int ChunkSize = 1422;
    public const int MaxFiles = 65535;
    public const long MaxSendFile = 1422L * uint.MaxValue;
    public const long MaxSendTotal = long.MaxValue;

    public static byte[] Packet(byte kind, byte flags, ushort transaction, ReadOnlySpan<byte> payload)
    {
        if (kind is < 1 or > 14 || payload.Length > MaxDataPayload) throw new ProtocolException("invalid outgoing DFile frame");
        var packet = new byte[8 + payload.Length];
        packet[0] = kind;
        packet[1] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), transaction);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), (ushort)payload.Length);
        payload.CopyTo(packet.AsSpan(8));
        return packet;
    }

    public static DfileFrame Parse(ReadOnlySpan<byte> header, byte[] payload)
    {
        var kind = header[0];
        var size = BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
        if (kind is < 1 or > 14 || size > MaxDataPayload || size != payload.Length)
            throw new ProtocolException("invalid DFile framing");
        return new DfileFrame(kind, header[1], BinaryPrimitives.ReadUInt16BigEndian(header[2..]),
            BinaryPrimitives.ReadUInt16BigEndian(header[4..]), payload);
    }

    public static byte[] Settings()
    {
        var payload = new byte[100];
        BinaryPrimitives.WriteUInt16BigEndian(payload, 1472);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(12), 0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16), 1472);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(20), 0x100);
        payload[91] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(92), 0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(96), 1);
        return Packet(8, 0, 0, payload);
    }

    public static bool IsSupportedSettings(ReadOnlySpan<byte> payload) =>
        payload.Length >= 100 &&
        BinaryPrimitives.ReadUInt16BigEndian(payload[2..]) == 2 &&
        (BinaryPrimitives.ReadUInt32BigEndian(payload[20..]) & 0x100) != 0 &&
        payload[91] == 1 &&
        (BinaryPrimitives.ReadUInt32BigEndian(payload[96..]) & 1) != 0;

    public static byte[] EncryptControl(byte[] key, byte[] packet)
    {
        var kind = packet[0];
        var flags = packet[1];
        var session = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));
        var transaction = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4));
        var plain = new byte[8 + packet.Length];
        // 鸿蒙按大端微秒时间戳解析；小端 .NET tick 会被拒绝。
        var micros = (ulong)(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency * 1_000_000d);
        BinaryPrimitives.WriteUInt64BigEndian(plain, micros);
        packet.CopyTo(plain, 8);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = SessionCrypto.AesGcmEncrypt(key[..16], nonce, plain, Aad);
        var payload = new byte[cipher.Length + 12];
        cipher.CopyTo(payload, 0);
        nonce.CopyTo(payload, cipher.Length);
        var output = new byte[8 + payload.Length];
        output[0] = kind;
        output[1] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(2), session);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(4), transaction);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(6), (ushort)payload.Length);
        payload.CopyTo(output, 8);
        return output;
    }

    public static byte[] DecryptControl(byte[] key, DfileFrame frame)
    {
        var payload = frame.Payload;
        if (payload.Length < 44) throw new ProtocolException("truncated encrypted DFile control");
        var plain = SessionCrypto.AesGcmDecrypt(key[..16], payload[^12..], payload[..^12], Aad,
            "DFile control integrity verification failed");
        var innerKind = plain[8];
        var innerFlags = plain[9];
        var innerSession = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(10));
        var innerTransaction = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(12));
        var innerSize = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(14));
        if (innerKind != frame.Kind || innerFlags != frame.Flags || innerSession != frame.Session ||
            innerTransaction != frame.Transaction || innerSize != plain.Length - 16)
            throw new ProtocolException("DFile authenticated header mismatch");
        return plain[16..];
    }

    public static byte[] DataChunk(byte[] key, ReadOnlySpan<byte> content, uint sequence, byte flags, int fileId)
    {
        if (content.Length is < 1 or > ChunkSize || fileId is < 1 or > MaxFiles) throw new ProtocolException("invalid DFile data chunk");
        var plain = new byte[8 + content.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plain, (ushort)fileId);
        BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(6), 1);
        content.CopyTo(plain.AsSpan(8));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = SessionCrypto.AesGcmEncrypt(key[..16], nonce, plain, Aad);
        var payload = new byte[6 + cipher.Length + 12];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)fileId);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(2), sequence);
        cipher.CopyTo(payload, 6);
        nonce.CopyTo(payload, 6 + cipher.Length);
        return Packet(4, flags, 1, payload);
    }

    public static byte[] DecryptDataChunk(byte[] key, DfileFrame frame, uint sequence, int expectedFileId)
    {
        var payload = frame.Payload;
        if (frame.Kind != 4 || frame.Flags is not (0 or 1 or 3) || frame.Session != 0 || payload.Length is < 42 or > MaxDataPayload)
            throw new ProtocolException("unsupported data framing");
        var fileId = BinaryPrimitives.ReadUInt16BigEndian(payload);
        var chunkSequence = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(2));
        if (fileId != expectedFileId || chunkSequence != sequence) throw new ProtocolException("unexpected data sequence");
        var plain = SessionCrypto.AesGcmDecrypt(key[..16], payload[^12..], payload[6..^12], Aad, "data integrity failed");
        if (plain.Length < 8) throw new ProtocolException("short data header");
        if (BinaryPrimitives.ReadUInt16BigEndian(plain) != expectedFileId ||
            BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(2)) != sequence ||
            BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(6)) != frame.Transaction)
            throw new ProtocolException("authenticated data header differs");
        return plain[8..];
    }

    private static ReadOnlySpan<byte> Aad => "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"u8;
}

internal sealed class BatchEntry
{
    public required string Path { get; init; }
    public required byte[] Name { get; init; }
    public required long Size { get; init; }
}

internal sealed class FileBatch
{
    public required IReadOnlyList<BatchEntry> Entries { get; init; }
    public long Size => Entries.Sum(e => e.Size);
    public int Count => Entries.Count;

    public static string SafeName(string name)
    {
        var text = name.Normalize(NormalizationForm.FormC);
        if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) > 255 || text is "." or ".." ||
            text.EndsWith(' ') || text.EndsWith('.') || text.Any(c => c is '/' or '\\' or ':' or '\0' || c < 32))
            throw new ProtocolException("invalid single file basename");
        return text.ToLowerInvariant();
    }

    /// <summary>先校验路径；文件内容在发送时再流式读取。</summary>
    public static FileBatch FromPaths(IReadOnlyList<string> paths, CancellationToken token)
    {
        if (paths.Count is < 1 or > Dfile.MaxFiles) throw new ProtocolException("file count exceeds DFile range");
        var entries = new List<BatchEntry>();
        var names = new HashSet<string>();
        long total = 0;
        foreach (var raw in paths)
        {
            token.ThrowIfCancellationRequested();
            var path = System.IO.Path.GetFullPath(raw);
            var info = new FileInfo(path);
            if (!info.Exists) throw new ProtocolException("source file is missing");
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new ProtocolException("links are not supported");
            var name = System.IO.Path.GetFileName(path);
            var key = SafeName(name);
            if (!names.Add(key)) throw new ProtocolException("duplicate basenames");
            if (info.Length > Dfile.MaxSendFile) throw new ProtocolException("file exceeds DFile range");
            total += info.Length;
            if (total > Dfile.MaxSendTotal) throw new ProtocolException("batch exceeds DFile range");
            entries.Add(new BatchEntry
            {
                Path = path,
                Name = Encoding.UTF8.GetBytes(name),
                Size = info.Length
            });
        }
        return new FileBatch { Entries = entries };
    }

    public static IEnumerable<byte[]> Headers(FileBatch batch)
    {
        var payload = new List<byte> { (byte)(batch.Count >> 8), (byte)batch.Count };
        foreach (var (entry, index) in batch.Entries.Select((entry, index) => (entry, index)))
        {
            var unit = new byte[12 + entry.Name.Length];
            BinaryPrimitives.WriteUInt16BigEndian(unit, (ushort)(index + 1));
            BinaryPrimitives.WriteUInt64BigEndian(unit.AsSpan(2), (ulong)entry.Size);
            BinaryPrimitives.WriteUInt16BigEndian(unit.AsSpan(10), (ushort)entry.Name.Length);
            entry.Name.CopyTo(unit, 12);
            if (payload.Count + unit.Length > 1400)
            {
                yield return Dfile.Packet(1, 0, 1, payload.ToArray());
                payload = new List<byte> { (byte)(batch.Count >> 8), (byte)batch.Count };
            }
            payload.AddRange(unit);
        }
        yield return Dfile.Packet(1, 0, 1, payload.ToArray());
    }

    public static Dictionary<int, (byte[] Name, long Size)> ParseHeader(byte[] payload, int expectedCount)
    {
        if (payload.Length < 14 || BinaryPrimitives.ReadUInt16BigEndian(payload) != expectedCount)
            throw new ProtocolException("batch count mismatch");
        var entries = new Dictionary<int, (byte[] Name, long Size)>();
        var offset = 2;
        while (offset < payload.Length)
        {
            if (payload.Length - offset < 12) throw new ProtocolException("truncated batch metadata");
            var fileId = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(offset));
            var size = (long)BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(offset + 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(offset + 10));
            offset += 12;
            if (!SafeNameOk(payload.AsSpan(offset, Math.Min(length, payload.Length - offset))) || offset + length > payload.Length)
                throw new ProtocolException("truncated batch filename");
            var name = payload[offset..(offset + length)];
            offset += length;
            if (fileId is < 1 || fileId > expectedCount || entries.ContainsKey(fileId))
                throw new ProtocolException("batch file ID mismatch");
            entries[fileId] = (name, size);
        }
        if (entries.Values.Select(e => SafeName(Encoding.UTF8.GetString(e.Name))).Distinct().Count() != entries.Count)
            throw new ProtocolException("duplicate batch filename");
        return entries;
    }

    private static bool SafeNameOk(ReadOnlySpan<byte> name)
    {
        try
        {
            var text = Encoding.UTF8.GetString(name);
            return SafeName(text).Length > 0;
        }
        catch (Exception e) when (e is ProtocolException or DecoderFallbackException) { return false; }
    }

    public static byte[] Offer(FileBatch batch, string displayName)
    {
        var names = batch.Entries.Select(e => Encoding.UTF8.GetString(e.Name)).ToArray();
        var extensions = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var suffix = System.IO.Path.GetExtension(name).ToLowerInvariant();
            extensions[suffix] = extensions.GetValueOrDefault(suffix) + 1;
        }
        var photoOnly = names.All(name => PhotoExtensions.Contains(System.IO.Path.GetExtension(name).ToLowerInvariant()));
        var fields = new List<byte>();
        fields.AddRange(Wire.Tlv(1, photoOnly ? "1" : "3"));
        fields.AddRange(Wire.Tlv(2, displayName));
        fields.AddRange(Wire.Tlv(3, batch.Count.ToString()));
        fields.AddRange(Wire.Tlv(4, batch.Size.ToString()));
        fields.AddRange(Wire.Tlv(5, "0"));
        fields.AddRange(Wire.Tlv(6, batch.Count.ToString()));
        fields.AddRange(Wire.Tlv(7, System.Text.Json.JsonSerializer.Serialize(extensions)));
        fields.AddRange(Wire.Tlv(16, "0"));
        return Wire.Tlv(7, fields.ToArray());
    }

    public static byte[] Preview(FileBatch batch)
    {
        var names = string.Join('|', batch.Entries.Select(e => Encoding.UTF8.GetString(e.Name)));
        var metadata = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            date_added = Enumerable.Repeat(-1, batch.Count).ToArray(),
            date_taken = Enumerable.Repeat(-1, batch.Count).ToArray(),
            detail_time = Enumerable.Repeat("", batch.Count).ToArray()
        });
        return Wire.Tlv(8, Wire.Tlv(11, names).Concat(Wire.Tlv(13, metadata)).ToArray());
    }

    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.Ordinal)
    {
        ".jpg", ".jpeg", ".jpe", ".png", ".heic", ".heif", ".avif", ".webp", ".gif", ".bmp", ".tif", ".tiff"
    };
}

