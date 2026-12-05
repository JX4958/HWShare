using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HuaweiShare;

public sealed class AppSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string DownloadFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Huawei Share");
    public bool AutoStart { get; set; } = true;
    public bool AutoReceive { get; set; }
    public bool ShowNotifications { get; set; } = true;
    public bool DiscoveryEnabled { get; set; } = true;
    public bool ShowTrustedOnly { get; set; } = true;
    public List<string> TrustedDevices { get; set; } = new();
    public List<string> TrustedNames { get; set; } = new();

    public bool IsTrusted(string? id, string? name)
    {
        if (!string.IsNullOrWhiteSpace(id) && TrustedDevices.Contains(id)) return true;
        if (!string.IsNullOrWhiteSpace(name) &&
            TrustedNames.Any(n => string.Equals(n, name.Trim(), StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    public bool Trust(string? id, string? name)
    {
        var changed = false;
        if (!string.IsNullOrWhiteSpace(id) && !TrustedDevices.Contains(id))
        {
            TrustedDevices.Add(id);
            if (TrustedDevices.Count > 200) TrustedDevices.RemoveRange(0, TrustedDevices.Count - 200);
            changed = true;
        }
        var clean = name?.Trim();
        if (!string.IsNullOrWhiteSpace(clean) &&
            !TrustedNames.Any(n => string.Equals(n, clean, StringComparison.OrdinalIgnoreCase)))
        {
            TrustedNames.Add(clean);
            if (TrustedNames.Count > 200) TrustedNames.RemoveRange(0, TrustedNames.Count - 200);
            changed = true;
        }
        return changed;
    }
}

public static class AppPaths
{
    public static string Data { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HuaweiShare");
    public static string Logs => Path.Combine(Data, "Logs");
    public static string SettingsFile => Path.Combine(Data, "settings.json");
    public static string Identity => Path.Combine(Data, "identity.pem");

    public static void Ensure()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Logs);
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public AppSettings Value { get; private set; } = new();

    public void Load()
    {
        AppPaths.Ensure();
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                Value = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOptions) ?? new();
        }
        catch
        {
            Value = new AppSettings();
        }
        if (string.IsNullOrWhiteSpace(Value.DeviceName)) Value.DeviceName = Environment.MachineName;
        Value.DeviceName = SanitizeName(Value.DeviceName);
        if (string.IsNullOrWhiteSpace(Value.DownloadFolder)) Value.DownloadFolder = new AppSettings().DownloadFolder;
        Value.TrustedDevices ??= new();
        Value.TrustedNames ??= new();
        Directory.CreateDirectory(Value.DownloadFolder);
        EnsureIdentity();
    }

    public void Save()
    {
        AppPaths.Ensure();
        var temporary = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(Value, JsonOptions), new UTF8Encoding(false));
        File.Move(temporary, AppPaths.SettingsFile, true);
    }

    public static string SanitizeName(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 60 ? clean[..60] : clean;
    }

    public static void EnsureIdentity()
    {
        AppPaths.Ensure();
        if (File.Exists(AppPaths.Identity))
        {
            try
            {
                using var existing = RSA.Create();
                existing.ImportFromPem(File.ReadAllText(AppPaths.Identity));
                if (existing.KeySize == 2048) return;
            }
            catch { }
        }
        using var rsa = RSA.Create(2048);
        File.WriteAllText(AppPaths.Identity, rsa.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
    }

    public static string IdentityFingerprint()
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(AppPaths.Identity));
        var key = rsa.ExportSubjectPublicKeyInfo();
        return Convert.ToHexString(SHA256.HashData(key))[..16];
    }
}

public sealed record NetworkSelection(string Address, int Prefix, string InterfaceName)
{
    public static NetworkSelection? Find()
    {
        var candidates = new List<(NetworkSelection Selection, int Score)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var properties = nic.GetIPProperties();
            if (properties.GatewayAddresses.Count == 0) continue;
            foreach (var address in properties.UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.Address.IsIPv6LinkLocal) continue;
                var bytes = address.Address.GetAddressBytes();
                if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254)) continue;
                var score = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 1;
                candidates.Add((new NetworkSelection(address.Address.ToString(), MaskToPrefix(address.IPv4Mask), nic.Name), score));
            }
        }
        return candidates.OrderBy(x => x.Score).Select(x => x.Selection).FirstOrDefault();
    }

    private static int MaskToPrefix(System.Net.IPAddress? mask)
    {
        if (mask is null) return 24;
        var bits = mask.GetAddressBytes().SelectMany(b => Convert.ToString(b, 2).PadLeft(8, '0'));
        var prefix = bits.TakeWhile(b => b == '1').Count();
        return prefix is >= 8 and <= 30 ? prefix : 24;
    }
}
