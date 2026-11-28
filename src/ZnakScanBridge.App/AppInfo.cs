using System.Reflection;

namespace ZnakScanBridge.App;

internal static class AppInfo
{
    public static string Version
    {
        get
        {
            var info = typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            return typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "1.0.1";
        }
    }

    public const string Title = "ZnakScan Bridge";
    public const string MutexName = @"Local\ZnakScanBridge.SingleInstance";
    public const string ShowEventName = @"Local\ZnakScanBridge.Show";
}
