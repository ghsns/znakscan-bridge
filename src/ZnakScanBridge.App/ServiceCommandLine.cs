using System.Runtime.InteropServices;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// Минимальный разбор командной строки службы. Вызывается до
/// <see cref="CliOptions.Parse"/> и до любого UI: <c>--service</c> не должен
/// приводить к MessageBox, а <c>--config</c> задаёт папку данных LocalSystem.
/// </summary>
internal static class ServiceCommandLine
{
    public const string ServiceFlag = "--service";

    /// <summary>True, когда процесс запущен SCM (или вручную) с <c>--service</c>.</summary>
    public static bool IsServiceRequested(string[] args) =>
        args.Any(arg => string.Equals(arg, ServiceFlag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Возвращает путь к config.json службы. Без <c>--config</c> используется
    /// <see cref="ServiceLayout.DefaultConfigPath"/> (C:\ProgramData\ZnakScanBridge).
    /// </summary>
    public static bool TryParse(string[] args, out string configPath, out string? error)
    {
        configPath = ServiceLayout.DefaultConfigPath;
        error = null;
        var hasService = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? value = null;
            var eq = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 0)
            {
                value = arg[(eq + 1)..];
                arg = arg[..eq];
            }

            switch (arg.ToLowerInvariant())
            {
                case "--service":
                    hasService = true;
                    break;

                case "--config":
                    if (value is null && i + 1 < args.Length &&
                        !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        value = args[++i];

                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error = "Служба: не указан путь после --config.";
                        return false;
                    }

                    configPath = value;
                    break;
            }
        }

        if (!hasService)
        {
            error = "Режим службы запускается только с параметром --service.";
            return false;
        }

        try
        {
            configPath = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(configPath.Trim().Trim('"')));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "Служба: некорректный путь config.json — " + ex.Message;
            return false;
        }
    }
}
