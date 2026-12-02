using System.Reflection;
using ZnakScanBridge.Core;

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

    /// <summary>Window title, tray tooltip and dialog captions. One line to rename the program.</summary>
    public const string Title = BridgeInfo.UiProductName;
    public const string Tagline = BridgeInfo.UiTagline;
    public const string MutexName = @"Local\ZnakScanBridge.SingleInstance";
    public const string ShowEventName = @"Local\ZnakScanBridge.Show";
}
