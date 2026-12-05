using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HuaweiShare;

public partial class SendWindow : Window
{
    private readonly ITransferApi _service;
    private readonly SettingsStore _settings;
    private readonly string[] _files;
    private readonly string _job = Guid.NewGuid().ToString("N");
    private bool _sending;
    private DeviceItem? _target;
    private bool _interactive;

    public SendWindow(ITransferApi service, SettingsStore settings, IReadOnlyList<string> files, DeviceItem? preferred = null)
    {
        InitializeComponent();
        _service = service;
        _settings = settings;
        _files = files.Where(File.Exists).ToArray();
        FileSummary.Text = $"{_files.Length} 个文件 · {Formatting.Bytes(_files.Sum(f => new FileInfo(f).Length))}";
        FileList.ItemsSource = _files.Select(f => new TextBlock { Text = Path.GetFileName(f), Margin = new Thickness(3), FontSize = 12, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(71,84,103)) });
        RefreshDevices();
        if (preferred is not null && DeviceList.ItemsSource is IEnumerable<DeviceItem> peers)
            DeviceList.SelectedItem = peers.FirstOrDefault(p => p.Id == preferred.Id);
        _service.PeerFound += OnPeer;
        _service.PeerLost += OnLost;
        _service.SendChanged += OnSendChanged;
        Loaded += (_, _) =>
        {
            _interactive = true;
            _ = _service.BeginDiscoveryAsync();
        };
        Closed += (_, _) =>
        {
            if (_interactive)
            {
                _interactive = false;
                _ = _service.EndDiscoveryAsync();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowCorners.Apply(this);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) return;
        DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void RefreshDevices()
    {
        var keep = (DeviceList.SelectedItem as DeviceItem)?.Id;
        var peers = _settings.Value.ShowTrustedOnly
            ? _service.Peers.Where(p => _settings.Value.IsTrusted(p.Id, p.Name)).ToList()
            : _service.Peers.ToList();
        DeviceList.ItemsSource = null;
        DeviceList.ItemsSource = peers;
        if (keep is not null) DeviceList.SelectedItem = peers.FirstOrDefault(p => p.Id == keep);
        EmptyPanel.Visibility = peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (peers.Count == 1 && DeviceList.SelectedItem is null) DeviceList.SelectedIndex = 0;
        if (peers.Count == 0 && _settings.Value.ShowTrustedOnly && _service.Peers.Count > 0)
        {
            EmptyTitle.Text = "没有已分享过的设备";
            EmptyHint.Text = "可在主页“显示模式”中切换到“显示全部设备”";
        }
        else
        {
            EmptyTitle.Text = "正在发现附近的华为设备";
            EmptyHint.Text = "请让手机与本电脑连接同一 WLAN，并开启华为分享";
        }
    }

    private void OnPeer(DeviceItem item) => Dispatcher.Invoke(RefreshDevices);
    private void OnLost(string id) => Dispatcher.Invoke(RefreshDevices);
    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e) => SendButton.IsEnabled = DeviceList.SelectedItem is DeviceItem && !_sending;

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceItem device || _sending) return;
        _target = device;
        _sending = true;
        SendButton.IsEnabled = false;
        DeviceList.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        ProgressText.Text = "正在准备文件，请在手机上确认接收…";
        try { await _service.SendAsync(_job, device.Id, _files); }
        catch (Exception ex)
        {
            ProgressText.Text = ex.Message;
            _sending = false;
            SendButton.IsEnabled = true;
            DeviceList.IsEnabled = true;
        }
    }

    private void OnSendChanged(SendUpdate update)
    {
        if (update.Id != _job) return;
        Dispatcher.Invoke(() =>
        {
            switch (update.State)
            {
                case "sending":
                    Progress.IsIndeterminate = update.Total == 0;
                    Progress.Value = update.Total > 0 ? Math.Min(100, update.Done * 100d / update.Total) : 0;
                    ProgressText.Text = update.Total > 0 ? $"正在发送  {Formatting.Bytes(update.Done)} / {Formatting.Bytes(update.Total)}" : "等待手机接收…";
                    break;
                case "sent":
                    _sending = false;
                    if (_target is not null && _settings.Value.Trust(_target.Id, _target.Name)) _settings.Save();
                    Progress.IsIndeterminate = false;
                    Progress.Value = 100;
                    ProgressText.Text = "发送完成";
                    SendButton.Content = "完成";
                    SendButton.IsEnabled = true;
                    SendButton.Click -= Send_Click;
                    SendButton.Click += (_, _) => Close();
                    break;
                case "declined": Fail("对方拒绝了本次传输"); break;
                case "cancelled": Fail("传输已取消"); break;
                case "failed": Fail(string.IsNullOrWhiteSpace(update.Message) ? "发送失败，请确认手机可见性后重试" : update.Message); break;
            }
        });
    }

    private void Fail(string message)
    {
        _sending = false;
        Progress.IsIndeterminate = false;
        ProgressText.Text = message;
        DeviceList.IsEnabled = true;
        SendButton.IsEnabled = DeviceList.SelectedItem is not null;
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_sending) await _service.CancelAsync(_job);
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _service.PeerFound -= OnPeer;
        _service.PeerLost -= OnLost;
        _service.SendChanged -= OnSendChanged;
        base.OnClosed(e);
    }
}
