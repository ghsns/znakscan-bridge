using System.Diagnostics;
using Microsoft.Win32;

namespace ZnakScanBridge.App;

internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ZnakScanBridge";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string[]? startupArguments = null)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                        ?? throw new InvalidOperationException("Не удалось открыть раздел автозапуска реестра.");

        if (enabled)
            key.SetValue(ValueName, BuildCommand(startupArguments), RegistryValueKind.String);
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    public static string BuildCommand(string[]? startupArguments = null)
    {
        var exe = Environment.ProcessPath ??
                  Path.Combine(AppContext.BaseDirectory, "ZnakScanBridge.exe");
        var extra = startupArguments is { Length: > 0 }
            ? " " + string.Join(' ', startupArguments.Select(Quote))
            : "";

        if (string.Equals(Path.GetFileName(exe), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            var dll = Environment.GetCommandLineArgs()
                          .FirstOrDefault(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                      ?? Path.Combine(AppContext.BaseDirectory, "ZnakScanBridge.dll");
            return string.IsNullOrEmpty(dll)
                ? $"\"{exe}\" --minimized{extra}"
                : $"\"{exe}\" \"{dll}\" --minimized{extra}";
        }

        return $"\"{exe}\" --minimized{extra}";
    }

    private static string Quote(string value) =>
        value.Contains(' ') || value.Contains('"') ? $"\"{value.Replace("\"", "")}\"" : value;

    public static void OpenRunKey()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "regedit.exe",
                Arguments = $"/e \"{Path.Combine(Path.GetTempPath(), "ZnakScanBridge-autostart.reg")}\" \"HKEY_CURRENT_USER\\{RunKey}\"",
                UseShellExecute = true,
            });
        }
        catch { /* optional */ }
    }
}
