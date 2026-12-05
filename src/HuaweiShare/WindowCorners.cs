using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HuaweiShare;

internal static class WindowCorners
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int DwmwcpDoNotRound = 1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>让无边框窗口在 Windows 11 上使用系统圆角；最大化时保持直角。</summary>
    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var preference = window.WindowState == WindowState.Maximized ? DwmwcpDoNotRound : DwmwcpRound;
        try { _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int)); }
        catch { }
    }
}
