using System.Diagnostics;

namespace StarCodeDev;

public static class Log
{
    private static string? path;
    private static readonly object sync = new();
    public static void Init(string id)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarCodeDev", id);
        Directory.CreateDirectory(dir);
        path = Path.Combine(dir, "updater.log");
    }
    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        lock (sync) { if (path != null) File.AppendAllText(path, line + Environment.NewLine); }
    }
}

public static class Notify
{
    public static void Toast(string appId, string title, string message)
    {
        // 后台触发系统 Toast，绝不阻塞 UI 线程；失败时调用方仍有托盘气泡提示。
        try
        {
            var ps = "$ErrorActionPreference='Stop';[Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime]|Out-Null;[Windows.Data.Xml.Dom.XmlDocument,Windows.Data.Xml.Dom,ContentType=WindowsRuntime]|Out-Null;$x=New-Object Windows.Data.Xml.Dom.XmlDocument;$x.LoadXml([Environment]::GetEnvironmentVariable('STARCODEDEV_TOAST_XML'));$t=[Windows.UI.Notifications.ToastNotification]::new($x);[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier([Environment]::GetEnvironmentVariable('STARCODEDEV_TOAST_APP')).Show($t)";
            var start = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + ps.Replace("\"", "\\\"") + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.EnvironmentVariables["STARCODEDEV_TOAST_APP"] = appId;
            start.EnvironmentVariables["STARCODEDEV_TOAST_XML"] = $"<toast><visual><binding template=\"ToastGeneric\"><text>{Escape(title)}</text><text>{Escape(message)}</text></binding></visual></toast>";
            Process.Start(start)?.Dispose();
        }
        catch (Exception e) { Log.Write($"系统通知失败：{e.Message}"); }
    }

    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
