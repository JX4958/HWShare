using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HuaweiShare.Protocol;

internal sealed record LanPeer(string Id, string Host, int Port, string Name, string Brand, string Kind, DateTime LastSeen);

/// <summary>UDP 5684 上的 CoAP 设备发现报文。</summary>
internal static class Coap
{
    public const int Port = 5684;
    public const string Multicast = "224.0.0.1";
    private const int ShareCapability = 256;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static LanPeer? Parse(ReadOnlySpan<byte> data, string host, LanNetwork local)
    {
        if (!local.Contains(host) || host == local.Address) throw new ProtocolException("discovery source is not on selected LAN");
        if (data.Length is < 4 or > 8192 || data[0] >> 6 != 1 || (data[0] & 15) > 8)
            throw new ProtocolException("invalid CoAP header");
        var messageType = (data[0] >> 4) & 3;
        var tokenSize = data[0] & 15;
        if (messageType is not (0 or 1) || data[1] != 2 || 4 + tokenSize > data.Length)
            throw new ProtocolException("unsupported discovery message");
        var offset = 4 + tokenSize;
        var number = 0;
        var options = new List<(int Number, byte[] Value)>();
        while (offset < data.Length && data[offset] != 255)
        {
            var initial = data[offset++];
            number += ReadExtended(data, ref offset, initial >> 4);
            var length = ReadExtended(data, ref offset, initial & 15);
            if (offset + length > data.Length || options.Count >= 16) throw new ProtocolException("truncated discovery option");
            options.Add((number, data.Slice(offset, length).ToArray()));
            offset += length;
        }
        var values = new Dictionary<int, byte[]>();
        foreach (var (key, value) in options)
        {
            if (values.ContainsKey(key)) throw new ProtocolException("duplicate discovery option");
            values[key] = value;
        }
        if (!values.TryGetValue(11, out var path) || Encoding.ASCII.GetString(path) != "device_discover" ||
            options.Any(o => o.Number is not (3 or 11 or 12)))
            throw new ProtocolException("unsupported discovery resource");
        var uriHostOk = !values.TryGetValue(3, out var uriHost) || MatchesHost(uriHost, host, local);
        if (!uriHostOk) throw new ProtocolException("discovery Uri-Host differs from LAN pair");
        if (values.TryGetValue(12, out var format) && Encoding.ASCII.GetString(format) != "2")
            throw new ProtocolException("unsupported discovery content format");
        if (offset >= data.Length - 1) throw new ProtocolException("missing discovery payload");
        var payload = data[(offset + 1)..];
        if (payload.EndsWith("\0"u8)) payload = payload[..^1];

        using var document = JsonDocument.Parse(payload.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new ProtocolException("not a discovery record");
        if (!root.TryGetProperty("wlanIp", out var wlan) || wlan.GetString() != host)
            throw new ProtocolException("discovery address mismatch");
        var type = root.TryGetProperty("type", out var typeElement) && typeElement.TryGetInt32(out var typeValue) ? typeValue : -1;
        var kind = type switch { 12 => "computer", 14 => "phone", 17 => "tablet", _ => "unknown" };
        var business = root.TryGetProperty("bType", out var bType) && bType.TryGetInt32(out var b) ? b : -1;
        if (!(business == 5 || (business is 0 or 4 && kind is "phone" or "tablet")))
            throw new ProtocolException("discovery business mismatch");
        if (!root.TryGetProperty("capabilityBitmap", out var caps) || caps.ValueKind != JsonValueKind.Array ||
            caps.GetArrayLength() is < 1 or > 4)
            throw new ProtocolException("invalid capability bitmap");
        var firstCap = caps[0].GetInt64();
        if ((firstCap & ShareCapability) == 0 && kind is not ("phone" or "tablet"))
            throw new ProtocolException("not a Huawei Share record");
        var mode = root.TryGetProperty("mode", out var modeElement) && modeElement.TryGetInt32(out var m) ? m : -1;
        if (mode is not (0 or 1 or 2 or 10)) throw new ProtocolException("unsupported discovery mode");
        if (!root.TryGetProperty("serviceData", out var service) || service.GetString() is not { Length: <= 256 } serviceText)
            throw new ProtocolException("invalid discovery service data");
        var ports = serviceText.Split(',').Where(part => part.StartsWith("port:", StringComparison.Ordinal)).ToArray();
        if (ports.Length != 1 || !int.TryParse(ports[0][5..], out var port) || port is < 1 or > 65535)
            throw new ProtocolException("invalid discovery port");
        if (!root.TryGetProperty("deviceId", out var deviceId) || deviceId.GetString() is not { Length: >= 1 and <= 512 } identity)
            throw new ProtocolException("invalid discovery identity");
        var name = root.TryGetProperty("devicename", out var nameElement) ? nameElement.GetString() : "Huawei";
        if (string.IsNullOrEmpty(name) || name.Length > 100 || name.Any(c => c < 32)) name = "Huawei";
        var brand = "Huawei";
        if (kind == "computer" && root.TryGetProperty("extendServiceData", out var extension) &&
            extension.GetString() is { } extensionText &&
            extensionText.Split(',').Any(item => item.StartsWith("osType:", StringComparison.Ordinal) && item[7..] == "2"))
            brand = "Apple";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host + "\0" + identity))).ToLowerInvariant();
        return new LanPeer("huawei:" + hash, host, port, name, brand, kind, DateTime.UtcNow);
    }

    private static int ReadExtended(ReadOnlySpan<byte> data, ref int offset, int nibble)
    {
        if (nibble < 13) return nibble;
        var count = nibble == 13 ? 1 : nibble == 14 ? 2 : 0;
        if (count == 0 || offset + count > data.Length) throw new ProtocolException("invalid CoAP option length");
        var value = 0;
        for (var i = 0; i < count; i++) value = (value << 8) | data[offset++];
        return value + (count == 1 ? 13 : 269);
    }

    private static bool MatchesHost(byte[] uriHost, string host, LanNetwork local)
    {
        var text = Encoding.ASCII.GetString(uriHost);
        return text == local.Address || text == host || text == local.Broadcast || text == Multicast;
    }

    public static byte[] Advertisement(string localAddress, int port, string identity, string name, LanNetwork network,
        bool discovering, string deviceHash = "2850086000423183172")
    {
        var value = new Dictionary<string, object?>
        {
            ["deviceId"] = "{\"UDID\":\"" + identity + "\"}",
            ["devicename"] = name.Length > 60 ? name[..60] : name,
            ["type"] = 12,
            ["hicomversion"] = "",
            ["mode"] = discovering ? 1 : 10,
            ["deviceHash"] = deviceHash,
            ["serviceData"] = "port:" + port + ",",
            ["extendServiceData"] = "osType:2,nbVer:9,rssi:-58,abl:8",
            ["wlanIp"] = localAddress,
            ["capabilityBitmap"] = new[] { ShareCapability },
            ["bType"] = 5,
            ["seqNo"] = RandomNumberGenerator.GetInt32(65536)
        };
        if (discovering) value["coapUri"] = "coap://" + localAddress + ":5684/device_discover";
        var json = JsonSerializer.SerializeToUtf8Bytes(value, Json);

        var host = network.Broadcast;
        byte[] hostOption;
        if (host.Length < 13)
        {
            hostOption = new byte[1 + host.Length];
            hostOption[0] = (byte)(0x30 | host.Length);
            Encoding.ASCII.GetBytes(host).CopyTo(hostOption, 1);
        }
        else
        {
            hostOption = new byte[2 + host.Length];
            hostOption[0] = 0x3D;
            hostOption[1] = (byte)(host.Length - 13);
            Encoding.ASCII.GetBytes(host).CopyTo(hostOption, 2);
        }
        var mid = RandomNumberGenerator.GetInt32(65536);
        var option = new byte[] { 0x8D, 0x02, (byte)'d', (byte)'e', (byte)'v', (byte)'i', (byte)'c', (byte)'e', (byte)'_',
            (byte)'d', (byte)'i', (byte)'s', (byte)'c', (byte)'o', (byte)'v', (byte)'e', (byte)'r', 0xFF };
        var packet = new byte[4 + hostOption.Length + option.Length + json.Length];
        packet[0] = 0x50;
        packet[1] = 0x02;
        packet[2] = (byte)(mid >> 8);
        packet[3] = (byte)mid;
        var offset = 4;
        hostOption.CopyTo(packet, offset);
        offset += hostOption.Length;
        option.CopyTo(packet, offset);
        offset += option.Length;
        json.CopyTo(packet, offset);
        return packet;
    }

    public static byte[] Ack(ReadOnlySpan<byte> request) => new byte[] { 0x60, 0x00, request[2], request[3] };
}

internal sealed class LanNetwork
{
    private readonly uint _addressValue;
    private readonly uint _mask;

    public LanNetwork(string address, int prefix, string interfaceName)
    {
        Address = address;
        Prefix = prefix;
        InterfaceName = interfaceName;
        _addressValue = ToValue(address);
        _mask = prefix is >= 8 and <= 30 ? uint.MaxValue << (32 - prefix) : 0xFFFFFF00;
    }

    public string Address { get; }
    public int Prefix { get; }
    public string InterfaceName { get; }

    public string Broadcast
    {
        get
        {
            var value = _addressValue | ~_mask;
            return $"{value >> 24}.{(value >> 16) & 255}.{(value >> 8) & 255}.{value & 255}";
        }
    }

    public bool Contains(string host)
    {
        if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        var value = ToValue(host);
        return (value & _mask) == (_addressValue & _mask);
    }

    private static uint ToValue(string host)
    {
        var parts = host.Split('.');
        return parts.Length != 4 ? 0 : (uint.Parse(parts[0]) << 24) | (uint.Parse(parts[1]) << 16) | (uint.Parse(parts[2]) << 8) | uint.Parse(parts[3]);
    }
}
