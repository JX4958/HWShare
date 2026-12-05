using System.Windows;
using System.Windows.Threading;

namespace HuaweiShare;

public partial class ReceiveWindow : Window
{
    private readonly ReceiveRequest _request;
    private readonly ITransferApi _service;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _seconds = 45;
    private bool _answered;
    private bool _completed;
    private bool _dismissible;

    public ReceiveWindow(ReceiveRequest request, ITransferApi service)
    {
        InitializeComponent();
        _request = request;
        _service = service;
        SenderText.Text = $"“{request.Sender}” 想向您分享文件";
        DetailText.Text = $"{Math.Max(request.Count, 1)} 个文件 · {Formatting.Bytes(request.Total)}";
        _timer.Tick += async (_, _) =>
        {
            _seconds--;
            CountdownText.Text = $"正在接收 · {_seconds} 秒后超时";
            if (_seconds > 0) return;
            _timer.Stop();
            if (!_answered) await Reject();
        };
        Loaded += (_, _) => Position();
        _timer.Start();
    }

    private void Position()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 18;
        Top = area.Bottom - Height - 18;
    }

    private async void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (_answered) return;
        _answered = true;
        _timer.Stop();
        await _service.RespondAsync(_request.Id, true);
        AcceptButton.Visibility = Visibility.Collapsed;
        RejectButton.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        CountdownText.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        ProgressText.Text = "正在等待发送方…";
        CountdownText.Text = "请保持两台设备处于同一网络";
    }

    private async void Reject_Click(object sender, RoutedEventArgs e) => await Reject();

    private async Task Reject()
    {
        if (!_answered) await _service.RespondAsync(_request.Id, false);
        _answered = true;
        Close();
    }

    public void Update(ReceiveUpdate update)
    {
        if (update.Id != _request.Id) return;
        switch (update.State)
        {
            case "incoming":
                Progress.IsIndeterminate = false;
                Progress.Value = update.Total > 0 ? Math.Min(100, update.Done * 100d / update.Total) : 0;
                ProgressText.Text = $"正在接收  {Formatting.Bytes(update.Done)} / {Formatting.Bytes(update.Total)}";
                break;
            case "stored":
                _completed = true;
                _dismissible = true;
                _timer.Stop();
                Progress.IsIndeterminate = false;
                Progress.Value = 100;
                ProgressText.Text = "接收完成，已保存到接收文件夹";
                CountdownText.Text = "即将关闭";
                var close = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                close.Tick += (_, _) => { close.Stop(); Close(); };
                close.Start();
                break;
            case "lost":
                _timer.Stop();
                _dismissible = true;
                AcceptButton.Visibility = Visibility.Collapsed;
                RejectButton.Visibility = Visibility.Collapsed;
                ProgressPanel.Visibility = Visibility.Visible;
                Progress.IsIndeterminate = false;
                ProgressText.Text = update.Message == "cancelled" ? "对方已取消传输" : "传输未完成，请重试";
                CountdownText.Visibility = Visibility.Visible;
                CountdownText.Text = "点击空白处关闭";
                break;
        }
    }

    private void Header_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }

    private void Window_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_dismissible) Close();
    }

    protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_answered && !_completed) await _service.RespondAsync(_request.Id, false);
        _timer.Stop();
        base.OnClosing(e);
    }
}
