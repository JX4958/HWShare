using Microsoft.Win32;
using System.Diagnostics;
using System.IO;

namespace HuaweiShare;

public static class ShellIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void ApplyAutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("HuaweiShare", $"\"{Environment.ProcessPath}\" --background");
        else key.DeleteValue("HuaweiShare", false);
    }

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }
}
