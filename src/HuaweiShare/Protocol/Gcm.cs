using System.Security.Cryptography;

namespace HuaweiShare.Protocol;

/// <summary>
/// 支持任意长度 nonce 的 AES-GCM。.NET 的 AesGcm 只接受 96 位 nonce，
/// 而华为分享的应用帧使用 128 位 nonce。
/// </summary>
internal static class Gcm
{
    public static byte[] Encrypt(byte[] key, byte[] nonce, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad)
    {
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        Encrypt(key, nonce, plain, cipher, tag, aad);
        var result = new byte[cipher.Length + 16];
        cipher.CopyTo(result, 0);
        tag.CopyTo(result, cipher.Length);
        return result;
    }

    public static void Encrypt(byte[] key, byte[] nonce, ReadOnlySpan<byte> plain, Span<byte> cipher, Span<byte> tag,
        ReadOnlySpan<byte> aad)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        var h = new byte[16];
        aes.EncryptEcb(new byte[16], h, PaddingMode.None);
        var j0 = InitialCounter(h, nonce);
        var counter = (byte[])j0.Clone();
        var stream = new byte[16];
        for (var offset = 0; offset < plain.Length; offset += 16)
        {
            Increment(counter);
            aes.EncryptEcb(counter, stream, PaddingMode.None);
            var take = Math.Min(16, plain.Length - offset);
            for (var i = 0; i < take; i++) cipher[offset + i] = (byte)(plain[offset + i] ^ stream[i]);
        }
        var s = GHash(h, aad, cipher);
        var mask = new byte[16];
        aes.EncryptEcb(j0, mask, PaddingMode.None);
        for (var i = 0; i < 16; i++) tag[i] = (byte)(s[i] ^ mask[i]);
    }

    public static byte[] Decrypt(byte[] key, byte[] nonce, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> tag,
        ReadOnlySpan<byte> aad, string error)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        var h = new byte[16];
        aes.EncryptEcb(new byte[16], h, PaddingMode.None);
        var j0 = InitialCounter(h, nonce);
        var s = GHash(h, aad, cipher);
        var mask = new byte[16];
        aes.EncryptEcb(j0, mask, PaddingMode.None);
        var expected = new byte[16];
        for (var i = 0; i < 16; i++) expected[i] = (byte)(s[i] ^ mask[i]);
        if (!CryptographicOperations.FixedTimeEquals(expected, tag)) throw new ProtocolException(error);
        var plain = new byte[cipher.Length];
        var counter = (byte[])j0.Clone();
        var stream = new byte[16];
        for (var offset = 0; offset < cipher.Length; offset += 16)
        {
            Increment(counter);
            aes.EncryptEcb(counter, stream, PaddingMode.None);
            var take = Math.Min(16, cipher.Length - offset);
            for (var i = 0; i < take; i++) plain[offset + i] = (byte)(cipher[offset + i] ^ stream[i]);
        }
        return plain;
    }

    private static byte[] InitialCounter(byte[] h, byte[] nonce)
    {
        if (nonce.Length == 12)
        {
            var j0 = new byte[16];
            nonce.CopyTo(j0, 0);
            j0[15] = 1;
            return j0;
        }
        var padded = new byte[(nonce.Length + 15) / 16 * 16];
        nonce.CopyTo(padded, 0);
        var x = new byte[16];
        var block = new byte[16];
        for (var offset = 0; offset < padded.Length; offset += 16)
        {
            Array.Clear(block);
            padded.AsSpan(offset, 16).CopyTo(block);
            Xor(x, block);
            Multiply(x, h);
        }
        Array.Clear(block);
        WriteUInt64(block.AsSpan(8), (ulong)nonce.Length * 8);
        Xor(x, block);
        Multiply(x, h);
        return x;
    }

    private static byte[] GHash(byte[] h, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> cipher)
    {
        var x = new byte[16];
        var block = new byte[16];
        for (var offset = 0; offset < aad.Length; offset += 16)
        {
            Array.Clear(block);
            var take = Math.Min(16, aad.Length - offset);
            aad.Slice(offset, take).CopyTo(block);
            Xor(x, block);
            Multiply(x, h);
        }
        for (var offset = 0; offset < cipher.Length; offset += 16)
        {
            Array.Clear(block);
            var take = Math.Min(16, cipher.Length - offset);
            cipher.Slice(offset, take).CopyTo(block);
            Xor(x, block);
            Multiply(x, h);
        }
        Array.Clear(block);
        WriteUInt64(block.AsSpan(0), (ulong)aad.Length * 8);
        WriteUInt64(block.AsSpan(8), (ulong)cipher.Length * 8);
        Xor(x, block);
        Multiply(x, h);
        return x;
    }

    private static void Multiply(byte[] x, byte[] h)
    {
        var z = new byte[16];
        var v = (byte[])h.Clone();
        for (var bit = 0; bit < 128; bit++)
        {
            if (((x[bit >> 3] >> (7 - (bit & 7))) & 1) != 0) Xor(z, v);
            var lsb = (v[15] & 1) != 0;
            for (var i = 15; i > 0; i--) v[i] = (byte)((v[i] >> 1) | (v[i - 1] << 7));
            v[0] >>= 1;
            if (lsb) v[0] ^= 0xE1;
        }
        Buffer.BlockCopy(z, 0, x, 0, 16);
    }

    private static void Xor(byte[] target, byte[] value)
    {
        for (var i = 0; i < 16; i++) target[i] ^= value[i];
    }

    private static void Increment(byte[] counter)
    {
        for (var i = 15; i >= 12; i--)
        {
            if (++counter[i] != 0) break;
        }
    }

    private static void WriteUInt64(Span<byte> target, ulong value)
    {
        for (var i = 7; i >= 0; i--)
        {
            target[i] = (byte)value;
            value >>= 8;
        }
    }
}
