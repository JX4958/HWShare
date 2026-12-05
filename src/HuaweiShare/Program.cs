using System.Runtime.InteropServices;

namespace HuaweiShare;

internal static class Program
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [STAThread]
    private static void Main(string[] args)
    {
        // 与开始菜单快捷方式的 AppUserModelID 一致，任务栏和通知才会用同一个图标。
        SetCurrentProcessExplicitAppUserModelID("HuaweiShare.Desktop");
        Diag.Write("Program.Main args=" + string.Join(' ', args));
        // 后台常驻只加载 WinForms，界面进程才加载 WPF。
        if (args.Contains("--daemon") || args.Contains("--background"))
        {
            Diag.Write("进入 DaemonHost.Run");
            DaemonHost.Run();
            return;
        }
        try
        {
            var app = new App { StartupArgs = args };
            Diag.Write("App 已创建，Run 开始");
            app.Run();
            Diag.Write("Run 返回");
        }
        catch (Exception ex)
        {
            Diag.Write("Main 异常：" + ex);
            throw;
        }
    }
}
