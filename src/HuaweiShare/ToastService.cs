using System.Drawing.Imaging;
using System.IO;
using System.Security;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace HuaweiShare;

internal static class ToastService
{
    private const string AppId = "HuaweiShare.Desktop";

    public static bool TryShow(string title, string text)
    {
        try
        {
            var icon = EnsureIcon();
            var xml = $"""
                <toast>
                  <visual>
                    <binding template="ToastGeneric">
                      <text>{SecurityElement.Escape(title)}</text>
                      <text>{SecurityElement.Escape(text)}</text>
                      <image placement="appLogoOverride" hint-crop="circle" src="{new Uri(icon).AbsoluteUri}"/>
                    </binding>
                  </visual>
                </toast>
                """;
            var document = new XmlDocument();
            document.LoadXml(xml);
            ToastNotificationManager.CreateToastNotifier(AppId).Show(new ToastNotification(document));
            return true;
        }
        catch (Exception ex)
        {
            Diag.Write("ToastService: " + ex);
            return false;
        }
    }

    private static string EnsureIcon()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HuaweiShare");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "toast-icon.png");
        if (File.Exists(path)) return path;

        using var icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        using var bitmap = icon.ToBitmap();
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }
}
