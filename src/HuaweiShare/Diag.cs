using System.IO;

namespace HuaweiShare;

/// <summary>临时诊断日志：HWSHARE_DIAG=1 时写 %TEMP%\hwshare-{pid}.log。</summary>
internal static class Diag
{
    private static readonly object Gate = new();
    private static readonly bool On = Environment.GetEnvironmentVariable("HWSHARE_DIAG") == "1";
    private static readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"hwshare-{Environment.ProcessId}.log");

    public static void Write(string message)
    {
        if (!On) return;
        try
        {
            lock (Gate) File.AppendAllText(Path, $"{DateTime.Now:HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch { }
    }
}
