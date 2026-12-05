using System.IO;

namespace HuaweiShare;

public sealed record ReceiveRequest(string Id, string Sender, long Total, int Count);
public sealed record ReceiveUpdate(string Id, string State, long Done, long Total, string Message, string[]? Names = null);
public sealed record SendUpdate(string Id, string State, long Done, long Total, string Message);

public sealed class AppSettings
{
    public string DeviceName { get; set; } = "Test";
    public string DownloadFolder { get; set; } = Path.Combine(Path.GetTempPath(), "hwshare-recv");
    public bool DiscoveryEnabled { get; set; } = true;
}

public sealed class SettingsStore
{
    public AppSettings Value { get; set; } = new();
    public void Load() { }
}

public static class AppPaths
{
    public static string Identity => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HuaweiShare", "identity.pem");
}

public sealed class DeviceItem
{
    public required string Id { get; init; }
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public int? Port { get; set; }
}

public sealed record NetworkSelection(string Address, int Prefix, string InterfaceName)
{
    public static string Ssid() => "";
}
