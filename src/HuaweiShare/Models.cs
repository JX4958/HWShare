using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace HuaweiShare;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    protected void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DeviceItem : ObservableObject
{
    public required string Id { get; init; }
    private string _name = "华为设备";
    public string Name
    {
        get => _name;
        set
        {
            Set(ref _name, value);
            Notify(nameof(IsTablet));
            Notify(nameof(TabletVisibility));
            Notify(nameof(PhoneVisibility));
        }
    }
    private string _model = "Huawei";
    public string Model
    {
        get => _model;
        set { Set(ref _model, value); Notify(nameof(IsComputer)); Notify(nameof(IsTablet)); Notify(nameof(PcVisibility)); Notify(nameof(TabletVisibility)); Notify(nameof(PhoneVisibility)); }
    }
    public int? Port { get; set; }
    public bool IsComputer => _model.Contains("电脑") || _model.Contains("PC") || _model.Contains("Computer");
    public bool IsTablet => !IsComputer && (LooksLikeTablet(_model) || LooksLikeTablet(_name));
    private static bool LooksLikeTablet(string value) =>
        value.Contains("平板") || value.Contains("MatePad", StringComparison.OrdinalIgnoreCase)
        || value.Contains("MediaPad", StringComparison.OrdinalIgnoreCase) || value.Contains("Tablet", StringComparison.OrdinalIgnoreCase)
        || value.Contains("Pad", StringComparison.OrdinalIgnoreCase);
    public System.Windows.Visibility PcVisibility => IsComputer ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public System.Windows.Visibility TabletVisibility => IsTablet ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public System.Windows.Visibility PhoneVisibility => IsComputer || IsTablet ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
}

public sealed class TransferItem : ObservableObject
{
    public required string Id { get; init; }
    public required string Title { get; set; }
    public required string Peer { get; init; }
    public required string Direction { get; init; }
    public DateTime Time { get; init; } = DateTime.Now;
    private string _status = "等待中";
    public string Status { get => _status; set { Set(ref _status, value); Notify(nameof(DisplayTime)); } }
    private double _progress;
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public string DisplayTime => Time.ToString("HH:mm") + "  ·  " + Status;
}

public static class Formatting
{
    public static string Bytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 * 1024 => $"{bytes / 1073741824d:0.##} GB",
        >= 1024 * 1024 => $"{bytes / 1048576d:0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };
}
