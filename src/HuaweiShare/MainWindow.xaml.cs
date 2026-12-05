using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using RadioButton = System.Windows.Controls.RadioButton;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace HuaweiShare;

public partial class MainWindow : Window
{
    private readonly ITransferApi _service;
    private readonly SettingsStore _settings;
    private readonly ObservableCollection<DeviceItem> _devices = new();
    private readonly List<DeviceItem> _allDevices = new();
    private readonly ObservableCollection<TransferItem> _history;
    private bool _loaded;
    private bool _interactive;

    public MainWindow(ITransferApi service, SettingsStore settings, ObservableCollection<TransferItem>? history = null)
    {
        InitializeComponent();
        _service = service;
        _settings = settings;
        _history = history ?? new ObservableCollection<TransferItem>();
        Devices.ItemsSource = _devices;
        HistoryList.ItemsSource = _history;
        SelfName.Text = settings.Value.DeviceName;
        DeviceNameBox.Text = settings.Value.DeviceName;
        DownloadFolderText.Text = settings.Value.DownloadFolder;
        AutoStartToggle.IsChecked = settings.Value.AutoStart;
        AutoReceiveToggle.IsChecked = settings.Value.AutoReceive;
        NotificationToggle.IsChecked = settings.Value.ShowNotifications;
        TrustedOnlyToggle.IsChecked = settings.Value.ShowTrustedOnly;
        IdentityText.Text = "身份指纹：" + SettingsStore.IdentityFingerprint();
        foreach (var peer in service.Peers)
        {
            if (_allDevices.All(d => d.Id != peer.Id)) _allDevices.Add(peer);
        }
        _service.PeerFound += OnPeerFound;
        _service.PeerLost += OnPeerLost;
        _service.StatusChanged += OnStatus;
        _service.Diagnostic += OnDiagnostic;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                if (!_interactive)
                {
                    _interactive = true;
                    _ = _service.BeginDiscoveryAsync();
                }
            }
            else if (_interactive)
            {
                _interactive = false;
                _ = _service.EndDiscoveryAsync();
            }
        };
        StateChanged += (_, _) => { MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922"; WindowCorners.Apply(this); };
        _loaded = true;
        RefreshDevices();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(WindowProc);
        WindowCorners.Apply(this);
    }

    /// <summary>无边框窗口最大化时按工作区取尺寸，避免盖住任务栏或超出屏幕。</summary>
    private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        mmi.ptMaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
        mmi.ptMaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
        var maxWidth = info.rcWork.Right - info.rcWork.Left;
        var maxHeight = info.rcWork.Bottom - info.rcWork.Top;
        // 自动隐藏任务栏时 rcWork 等于整屏，底部留 1px 以便唤出任务栏。
        if (info.rcWork.Bottom >= info.rcMonitor.Bottom) maxHeight = Math.Max(1, maxHeight - 1);
        mmi.ptMaxSize.X = maxWidth;
        mmi.ptMaxSize.Y = maxHeight;
        mmi.ptMaxTrackSize.X = maxWidth;
        mmi.ptMaxTrackSize.Y = maxHeight;
        Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Device_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DeviceItem device }) return;
        using var dialog = new OpenFileDialog { Multiselect = true, Title = $"发送文件到 {device.Name}" };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) OpenSend(dialog.FileNames, device);
    }

    private void OnDiagnostic(string message) => Dispatcher.Invoke(() => ServiceStatus.Text = message);

    private void OnStatus(string status) => Dispatcher.Invoke(() =>
    {
        ServiceStatus.Text = status;
        NetworkText.Text = _service.NetworkText;
        StatusDot.Fill = new SolidColorBrush(status.Contains("可被") ? Color.FromRgb(18,183,106) : Color.FromRgb(249,112,102));
    });

    private void OnPeerFound(DeviceItem item) => Dispatcher.Invoke(() =>
    {
        var existing = _allDevices.FirstOrDefault(d => d.Id == item.Id);
        if (existing is null) _allDevices.Add(item);
        else
        {
            existing.Name = item.Name;
            existing.Model = item.Model;
            existing.Port = item.Port;
        }
        RefreshDevices();
    });

    private void OnPeerLost(string id) => Dispatcher.Invoke(() =>
    {
        var item = _allDevices.FirstOrDefault(d => d.Id == id);
        if (item is not null) _allDevices.Remove(item);
        RefreshDevices();
    });

    private void DisplayModeButton_Click(object sender, RoutedEventArgs e)
    {
        DisplayModePopup.IsOpen = !DisplayModePopup.IsOpen;
    }

    private void DisplayModeTrusted_Click(object sender, RoutedEventArgs e) => SetDisplayMode(true);

    private void DisplayModeAll_Click(object sender, RoutedEventArgs e) => SetDisplayMode(false);

    private void SetDisplayMode(bool trustedOnly)
    {
        _settings.Value.ShowTrustedOnly = trustedOnly;
        _settings.Save();
        if (TrustedOnlyToggle.IsChecked != trustedOnly) TrustedOnlyToggle.IsChecked = trustedOnly;
        DisplayModePopup.IsOpen = false;
        RefreshDevices();
    }

    public void RefreshDevices()
    {
        var trustedCount = _allDevices.Count(d => _settings.Value.IsTrusted(d.Id, d.Name));
        var trustedOnly = _settings.Value.ShowTrustedOnly;
        var visible = trustedOnly
            ? _allDevices.Where(d => _settings.Value.IsTrusted(d.Id, d.Name)).ToList()
            : _allDevices.ToList();
        _devices.Clear();
        foreach (var item in visible) _devices.Add(item);

        DisplayModeButton.Visibility = Visibility.Visible;
        DisplayModeLabel.Text = trustedOnly ? "显示：已分享设备" : "显示：全部设备";
        TrustedModeLabel.Text = $"只显示已分享（{trustedCount}）";
        AllModeLabel.Text = $"显示全部设备（{_allDevices.Count}）";
        TrustedCheck.Visibility = trustedOnly ? Visibility.Visible : Visibility.Collapsed;
        AllCheck.Visibility = trustedOnly ? Visibility.Collapsed : Visibility.Visible;

        NoDevices.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_devices.Count == 0)
        {
            if (trustedOnly && _allDevices.Count > 0)
            {
                EmptyTitle.Text = "暂无可显示的已分享设备";
                EmptyHint.Text = "点右上角显示模式菜单，选择“全部设备”后给手机发送一次即可";
            }
            else
            {
                EmptyTitle.Text = "正在扫描附近的华为设备";
                EmptyHint.Text = "请让手机与本电脑连接同一网络，并打开华为分享";
            }
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (HomePage is null || sender is not RadioButton nav) return;
        var tag = nav.Tag as string ?? "Home";
        HomePage.Visibility = tag == "Home" ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = tag == "History" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChooseFiles_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new OpenFileDialog { Multiselect = true, Title = "选择要发送的文件" };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) OpenSend(dialog.FileNames);
    }

    public void OpenSend(IReadOnlyList<string> files, DeviceItem? preferred = null)
    {
        var valid = files.Where(File.Exists).ToArray();
        if (valid.Length == 0)
        {
            MessageBox.Show("请选择有效的文件。文件夹请先压缩后再发送。", "HWShare", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var window = new SendWindow(_service, _settings, valid, preferred);
        if (IsVisible) window.Owner = this;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { window.ShowDialog(); }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(AppPaths.Logs, "app.log"), $"{DateTime.Now:HH:mm:ss.fff} 发送窗口异常：{ex}{Environment.NewLine}"); } catch { }
            System.Windows.MessageBox.Show(ex.Message, "HWShare");
        }
        finally { RefreshDevices(); }
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files) OpenSend(files);
    }

    private async void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _settings.Value.AutoReceive = AutoReceiveToggle.IsChecked == true;
        _settings.Value.ShowNotifications = NotificationToggle.IsChecked == true;
        _settings.Value.ShowTrustedOnly = TrustedOnlyToggle.IsChecked == true;
        RefreshDevices();
        try
        {
            ((App)Application.Current).UpdateAutoStart(AutoStartToggle.IsChecked == true);
            _settings.Value.AutoStart = AutoStartToggle.IsChecked == true;
        }
        catch
        {
            AutoStartToggle.IsChecked = _settings.Value.AutoStart;
            MessageBox.Show("无法更新开机启动项，请检查系统权限。", "HWShare");
        }
        await Task.Run(() => _settings.Save());
        await _service.ApplySettingsAsync();
    }

    private async void ApplyDeviceName_Click(object sender, RoutedEventArgs e)
    {
        var name = SettingsStore.SanitizeName(DeviceNameBox.Text);
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("设备名称不能为空。", "HWShare");
            return;
        }
        _settings.Value.DeviceName = name;
        DeviceNameBox.Text = name;
        SelfName.Text = name;
        _settings.Save();
        ServiceStatus.Text = "正在应用新设备名";
        await _service.ApplySettingsAsync();
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new FolderBrowserDialog { SelectedPath = _settings.Value.DownloadFolder, Description = "选择接收文件夹" };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        _settings.Value.DownloadFolder = dialog.SelectedPath;
        DownloadFolderText.Text = dialog.SelectedPath;
        _settings.Save();
        _ = _service.ApplySettingsAsync();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => ShellIntegration.OpenFolder(_settings.Value.DownloadFolder);

    private void ClearHistory_Click(object sender, RoutedEventArgs e) => _history.Clear();

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosed(EventArgs e)
    {
        // 断开服务事件，避免窗口关闭后仍被服务委托持有。
        _service.PeerFound -= OnPeerFound;
        _service.PeerLost -= OnPeerLost;
        _service.StatusChanged -= OnStatus;
        _service.Diagnostic -= OnDiagnostic;
        base.OnClosed(e);
    }
}
