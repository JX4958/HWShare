using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace HuaweiShare.Protocol;

/// <summary>
/// SoftBus 局域网帧：24 字节小端头、7 位 varint（末字节最高位置 1）和 TLV 字段。
/// </summary>
internal static class Wire
{
    public const uint Magic = 0xBABEFACE;
    public const int HeaderSize = 24;
    public const int MaxFrame = 65536;

    public static byte[] Frame(uint module, ulong sequence, uint flags, ReadOnlySpan<byte> payload) =>
        FrameWithType(Magic, module, sequence, flags, payload);

    /// <summary>24 字节头，首字可自定义；通道帧用 0xFFFF000x。</summary>
    public static byte[] FrameWithType(uint type, uint module, ulong sequence, uint flags, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, type);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), module);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20), (uint)payload.Length);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public static (uint Type, uint Module, ulong Sequence, uint Flags, uint Length) ReadInnerHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize) throw new ProtocolException("short inner header");
        return (BinaryPrimitives.ReadUInt32LittleEndian(data),
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
            BinaryPrimitives.ReadUInt64LittleEndian(data[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[20..]));
    }

    public static async Task<(uint Module, ulong Sequence, uint Flags, byte[] Payload)> ReadFrameAsync(
        Stream stream, TimeSpan timeout, CancellationToken token)
    {
        var header = new byte[HeaderSize];
        await ReadExactAsync(stream, header, timeout, token).ConfigureAwait(false);
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var module = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
        if (magic != Magic || length > MaxFrame) throw new ProtocolException("invalid frame header");
        var payload = new byte[length];
        await ReadExactAsync(stream, payload, timeout, token).ConfigureAwait(false);
        return (module, sequence, flags, payload);
    }

    public static async Task ReadExactAsync(Stream stream, Memory<byte> buffer, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer[offset..], cts.Token).ConfigureAwait(false);
                if (read == 0) throw new ProtocolException("incomplete frame or connection closed");
                offset += read;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ProtocolException("incomplete frame or response deadline");
        }
    }

    public static void WriteVarint(List<byte> output, int value)
    {
        if (value < 0 || value >= 1 << 28) throw new ProtocolException("varint outside range");
        while (value >= 128)
        {
            output.Add((byte)(value & 127));
            value >>= 7;
        }
        output.Add((byte)(value | 128));
    }

    public static int ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        var value = 0;
        for (var shift = 0; shift < 28; shift += 7)
        {
            if (offset >= data.Length) throw new ProtocolException("truncated varint");
            var b = data[offset++];
            value |= (b & 127) << shift;
            if ((b & 128) != 0) return value;
        }
        throw new ProtocolException("oversized varint");
    }

    public static byte[] Tlv(int tag, ReadOnlySpan<byte> value)
    {
        var output = new List<byte>(value.Length + 8);
        WriteVarint(output, tag);
        WriteVarint(output, value.Length);
        output.AddRange(value.ToArray());
        return output.ToArray();
    }

    public static byte[] Tlv(int tag, string value) => Tlv(tag, Encoding.UTF8.GetBytes(value));

    public static List<(int Tag, byte[] Value)> Tlvs(ReadOnlySpan<byte> data)
    {
        var items = new List<(int, byte[])>();
        var offset = 0;
        while (offset < data.Length)
        {
            if (items.Count >= 64) throw new ProtocolException("too many control fields");
            var tag = ReadVarint(data, ref offset);
            var size = ReadVarint(data, ref offset);
            if (size > data.Length - offset) throw new ProtocolException("truncated control field");
            items.Add((tag, data.Slice(offset, size).ToArray()));
            offset += size;
        }
        return items;
    }

    /// <summary>信封：16 字节密钥哈希、版本 1、协议 101、模式、元数据、正文。</summary>
    public static byte[] Envelope(ReadOnlySpan<byte> deviceHash, int mode, ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> body)
    {
        var output = new List<byte>(deviceHash.Length + metadata.Length + body.Length + 16);
        output.AddRange(deviceHash.ToArray());
        WriteVarint(output, 1);
        WriteVarint(output, 101);
        WriteVarint(output, mode);
        WriteVarint(output, metadata.Length);
        output.AddRange(metadata.ToArray());
        WriteVarint(output, body.Length);
        output.AddRange(body.ToArray());
        return output.ToArray();
    }

    public static (int Mode, byte[] Body) UnpackEnvelope(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16) throw new ProtocolException("short envelope");
        var offset = 16;
        var version = ReadVarint(payload, ref offset);
        var protocol = ReadVarint(payload, ref offset);
        var mode = ReadVarint(payload, ref offset);
        var metadata = ReadVarint(payload, ref offset);
        if (version != 1 || protocol != 101) throw new ProtocolException("unsupported envelope");
        offset += metadata;
        var size = ReadVarint(payload, ref offset);
        if (offset + size != payload.Length) throw new ProtocolException("invalid envelope length");
        return (mode, payload.Slice(offset, size).ToArray());
    }
}

internal sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
    public ProtocolException(string message, Exception inner) : base(message, inner) { }
}
