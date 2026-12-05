using System.Diagnostics;
using System.IO;
using System.Windows;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace HuaweiShare;

/// <summary>界面进程：按需启动，窗口关闭后退出。</summary>
public partial class App : Application
{
    private SettingsStore? _settings;
    private DaemonClient? _client;
    private MainWindow? _main;
    private SingleInstanceServer? _single;
    private bool _promptOnly;
    private readonly HashSet<string> _promptShown = new();
    private readonly Dictionary<string, ReceiveWindow> _receives = new();

    /// <summary>Program.Main 传入的命令行参数。</summary>
    public string[] StartupArgs { get; set; } = Array.Empty<string>();

    public App()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Resources = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HuaweiShare;component/Themes/Styles.xaml", UriKind.Absolute)
        };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Diag.Write("OnStartup");
        try { await StartAsync(); }
        catch (Exception ex)
        {
            Diag.Write("StartAsync 异常：" + ex);
            MessageBox.Show("HWShare 启动失败：" + ex.Message, "HWShare", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task StartAsync()
    {
        var args = StartupArgs;
        Diag.Write("StartAsync args=" + string.Join(' ', args));
        var sendIndex = Array.IndexOf(args, "--send");
        var sendFiles = sendIndex >= 0 ? args.Skip(sendIndex + 1).ToArray() : Array.Empty<string>();

        // 右键发送优先交给已打开的主进程；主程序未运行时只打开发送窗。
        if (sendIndex >= 0 && SingleInstanceServer.Send(new AppCommand("send", sendFiles)))
        {
            Diag.Write("发送请求已交给现有主进程");
            Shutdown();
            return;
        }

        _settings = new SettingsStore();
        _settings.Load();
        _client = new DaemonClient();
        Diag.Write("设置与客户端已建立");

        if (args.Contains("--shutdown"))
        {
            await _client.TryShutdownAsync();
            Shutdown();
            return;
        }

        var connected = await _client.ConnectAsync();
        Diag.Write("首次连接结果=" + connected);
        if (!connected) await StartDaemonAndConnectAsync();
        Diag.Write("已连接后台");

        _client.Activated += () => _main?.ShowFromTray();
        _client.Closing += () => Shutdown();
        _client.ReceiveAsked += request => ShowReceive(request);
        _client.ReceiveChanged += update =>
        {
            if (_receives.TryGetValue(update.Id, out var receive)) receive.Update(update);
        };
        _client.CurrentTrusted = (devices, names) => ApplyTrusted(devices, names);

        _promptOnly = args.Contains("--prompt");

        if (!_promptOnly && sendIndex < 0)
        {
            _single = new SingleInstanceServer();
            if (!_single.IsPrimary)
            {
                // 已有界面进程：转交激活请求，本进程不建窗口。
                SingleInstanceServer.Send(new AppCommand("activate", null));
                Shutdown();
                return;
            }
            _single.CommandReceived += command => Dispatcher.Invoke(() => HandleCommand(command));
            _single.Start();

            Diag.Write("创建主窗口");
            _main = new MainWindow(_client, _settings, _client.History);
            _main.Closed += (_, _) => ShutdownIfIdle();
            Diag.Write("显示主窗口");
            _main.Show();
            Diag.Write("主窗口已显示");
            _ = _client.RefreshAsync();
        }

        foreach (var request in _client.Pending) ShowReceive(request);

        if (sendIndex >= 0)
        {
            OpenSend(sendFiles);
            return;
        }

        if (_promptOnly && _promptShown.Count == 0) Shutdown();
    }

    private async Task StartDaemonAndConnectAsync()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--daemon") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法启动后台服务：" + ex.Message);
        }
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(200);
            if (await _client!.ConnectAsync(300)) return;
        }
        throw new InvalidOperationException("后台服务未响应，请稍后重试。");
    }

    private void OpenSend(IReadOnlyList<string> files)
    {
        var valid = files.Where(File.Exists).ToArray();
        if (valid.Length == 0)
        {
            MessageBox.Show("请选择有效的文件。文件夹请先压缩后再发送。", "HWShare", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        if (_main is { IsVisible: true })
        {
            _main.OpenSend(valid);
            return;
        }
        if (_main is not null)
        {
            _main.ShowFromTray();
            _main.OpenSend(valid);
            return;
        }
        var window = new SendWindow(_client!, _settings!, valid, null);
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Closed += (_, _) => ShutdownIfIdle();
        window.Show();
    }

    private void HandleCommand(AppCommand command)
    {
        if (command.Action == "activate")
        {
            _main?.ShowFromTray();
            return;
        }
        if (command.Action == "send" && command.Files is { Length: > 0 })
            OpenSend(command.Files);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }

    private void ShutdownIfIdle()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Windows.OfType<Window>().Any(w => w.IsVisible)) return;
            Shutdown();
        }));
    }

    private void ShowReceive(ReceiveRequest request)
    {
        if (_receives.TryGetValue(request.Id, out var open))
        {
            open.Activate();
            return;
        }
        if (!_promptShown.Add(request.Id)) return;
        var window = new ReceiveWindow(request, _client!);
        _receives[request.Id] = window;
        window.Closed += (_, _) =>
        {
            _receives.Remove(request.Id);
            _promptShown.Remove(request.Id);
            if (!_promptOnly) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!Windows.OfType<Window>().Any(w => w.IsVisible)) Shutdown();
            }));
        };
        window.Topmost = true;   // 先浮到最前，显示后立刻取消置顶，避免一直压着别的窗口
        window.Show();
        window.Activate();
        window.Topmost = false;
    }

    private void ApplyTrusted(string[]? devices, string[]? names)
    {
        if (_settings is null) return;
        if (devices is not null) _settings.Value.TrustedDevices = devices.ToList();
        if (names is not null) _settings.Value.TrustedNames = names.ToList();
        _main?.RefreshDevices();
    }

    public void UpdateAutoStart(bool enabled)
    {
        ShellIntegration.ApplyAutoStart(enabled);
        _settings!.Value.AutoStart = enabled;
        _settings.Save();
    }
}
