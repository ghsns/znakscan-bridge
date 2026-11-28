using System.Reflection;

namespace ZnakScanBridge.Core;

public static class BridgeInfo
{
    public const string ProductName = "ZnakScan Bridge";
    public const string ApiName = "znakscan-bridge";
    public const string DefaultVersion = "1.0.0";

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
