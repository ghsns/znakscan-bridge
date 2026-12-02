namespace ZnakScanBridge.Core;

public enum DataDirectoryMode
{
    /// <summary>Explicit `--config &lt;path&gt;` (the folder of that file).</summary>
    ExplicitConfig,
    /// <summary>Explicit `--data-dir &lt;path&gt;`.</summary>
    DataDirArgument,
    /// <summary>Environment variable <c>ZNAKSCAN_BRIDGE_DATA</c>.</summary>
    Environment,
    /// <summary>A `config.json` next to the exe.</summary>
    Portable,
    /// <summary>%APPDATA%\ZnakScanBridge (default).</summary>
    AppData,
}

public sealed record DataDirectoryLocation(
    DataDirectoryMode Mode,
    string DataDir,
    string ConfigPath);

/// <summary>
/// Chooses the data folder: config.json, state.json, relay-state.json, error-queue.json
/// and logs always live together in one predictable directory.
/// Priority: --config, --data-dir, ZNAKSCAN_BRIDGE_DATA, portable (config.json next to
/// the exe), then %APPDATA%\ZnakScanBridge.
/// </summary>
public static class DataDirectory
{
    public const string EnvVariable = "ZNAKSCAN_BRIDGE_DATA";
    public const string ConfigFileName = "config.json";
    public static readonly string[] PortableFiles =
    {
        ConfigFileName,
        "state.json",
        "relay-state.json",
        "error-queue.json",
    };

    public static DataDirectoryLocation Resolve(
        string? explicitConfig,
        string? dataDirArgument,
        string? environmentValue,
        string exeDirectory,
        string appDataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitConfig))
        {
            var config = NormalizePath(explicitConfig);
            var dir = Path.GetDirectoryName(config) ?? NormalizePath(appDataDirectory);
            return new DataDirectoryLocation(DataDirectoryMode.ExplicitConfig, dir, config);
        }

        if (!string.IsNullOrWhiteSpace(dataDirArgument) || !string.IsNullOrWhiteSpace(environmentValue))
        {
            var useArgument = !string.IsNullOrWhiteSpace(dataDirArgument);
            var dir = NormalizePath(useArgument ? dataDirArgument! : environmentValue!);
            return new DataDirectoryLocation(
                useArgument ? DataDirectoryMode.DataDirArgument : DataDirectoryMode.Environment,
                dir,
                Path.Combine(dir, ConfigFileName));
        }

        var exeConfig = Path.Combine(NormalizePath(exeDirectory), ConfigFileName);
        if (File.Exists(exeConfig))
            return new DataDirectoryLocation(
                DataDirectoryMode.Portable, Path.GetDirectoryName(exeConfig)!, exeConfig);

        var appDataDir = NormalizePath(appDataDirectory);
        return new DataDirectoryLocation(
            DataDirectoryMode.AppData, appDataDir, Path.Combine(appDataDir, ConfigFileName));
    }

    /// <summary>
    /// Copies config/state/relay/error queue and the logs folder into <paramref name="targetDir"/>.
    /// Existing target files are overwritten; the source stays intact. Returns copied names.
    /// </summary>
    public static IReadOnlyList<string> CopyTo(string sourceDir, string targetDir, out string? error)
    {
        error = null;
        var copied = new List<string>();
        try
        {
            sourceDir = NormalizePath(sourceDir);
            targetDir = NormalizePath(targetDir);
            if (string.Equals(sourceDir, targetDir, StringComparison.OrdinalIgnoreCase))
            {
                error = "Целевая папка совпадает с текущей.";
                return copied;
            }

            Directory.CreateDirectory(targetDir);
            foreach (var name in PortableFiles)
            {
                var source = Path.Combine(sourceDir, name);
                if (!File.Exists(source))
                    continue;

                File.Copy(source, Path.Combine(targetDir, name), overwrite: true);
                copied.Add(name);
            }

            var logs = Path.Combine(sourceDir, "logs");
            if (Directory.Exists(logs))
            {
                var targetLogs = Path.Combine(targetDir, "logs");
                Directory.CreateDirectory(targetLogs);
                foreach (var file in Directory.EnumerateFiles(logs, "*", SearchOption.TopDirectoryOnly))
                {
                    File.Copy(file, Path.Combine(targetLogs, Path.GetFileName(file)), overwrite: true);
                    copied.Add("logs/" + Path.GetFileName(file));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
        }

        return copied;
    }

    public static string Describe(DataDirectoryMode mode) => mode switch
    {
        DataDirectoryMode.ExplicitConfig => "путь из --config",
        DataDirectoryMode.DataDirArgument => "путь из --data-dir",
        DataDirectoryMode.Environment => "путь из " + EnvVariable,
        DataDirectoryMode.Portable => "portable (config.json рядом с exe)",
        _ => "%APPDATA%\\ZnakScanBridge",
    };

    /// <summary>Fixed argument that makes autostart/restart read the same data folder.</summary>
    public static string[] StartupArguments(DataDirectoryLocation location)
    {
        return location.Mode switch
        {
            DataDirectoryMode.ExplicitConfig => new[] { "--config", location.ConfigPath },
            DataDirectoryMode.AppData => Array.Empty<string>(),
            _ => new[] { "--data-dir", location.DataDir },
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    private static string NormalizePath(string value)
    {
        var expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        return Path.GetFullPath(expanded);
    }
}
