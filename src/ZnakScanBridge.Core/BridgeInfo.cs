using System.Reflection;

namespace ZnakScanBridge.Core;

public static class BridgeInfo
{
    /// <summary>
    /// Name reported by the API (<c>name</c> in <c>/health</c> and <c>/status</c>).
    /// Clients may rely on it, so it is not the user-facing name — see
    /// <see cref="UiProductName"/> for what people see on the PC.
    /// </summary>
    public const string ProductName = "ZnakScan Bridge";

    /// <summary>User-facing name of the desktop program (window title, tray, dialogs, pages).</summary>
    public const string UiProductName = "Модуль связи с телефоном";

    /// <summary>Small brand line under the title in the window header.</summary>
    public const string UiTagline = "ZnakScan · обмен заданиями и результатами с 1С/Excel";

    public const string ApiName = "znakscan-bridge";
    public const string DefaultVersion = "1.0.1";

    public static string Version
    {
        get
        {
            var asm = typeof(BridgeInfo).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }

            return asm.GetName().Version?.ToString(3) ?? DefaultVersion;
        }
    }
}
