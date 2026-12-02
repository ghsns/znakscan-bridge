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
    string ConfigPath,
    string? Warning = null,
    bool CreatedFresh = false);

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
        string appDataDirectory,
        bool forcePortable = false,
        Func<string, bool>? directoryWritable = null)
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

        var exeDir = NormalizePath(exeDirectory);
        var exeConfig = Path.Combine(exeDir, ConfigFileName);
        var appDataDir = NormalizePath(appDataDirectory);
        var appDataConfig = Path.Combine(appDataDir, ConfigFileName);

        // Already portable: config.json next to the exe.
        if (File.Exists(exeConfig))
            return new DataDirectoryLocation(DataDirectoryMode.Portable, exeDir, exeConfig);

        // --portable: force the exe folder even when an AppData config exists.
        if (forcePortable)
            return PortableOrFallback(exeDir, appDataDir, appDataConfig, directoryWritable,
                "Задан --portable, но папка программы недоступна для записи");

        // Existing installation: settings already live in AppData, do not migrate silently.
        if (File.Exists(appDataConfig))
            return new DataDirectoryLocation(DataDirectoryMode.AppData, appDataDir, appDataConfig);

        // Fresh download: keep everything next to the exe when the folder is writable.
        return PortableOrFallback(exeDir, appDataDir, appDataConfig, directoryWritable,
            "Папка программы недоступна для записи (Program Files?), данные перенесены в AppData");
    }

    private static DataDirectoryLocation PortableOrFallback(
        string exeDir, string appDataDir, string appDataConfig,
        Func<string, bool>? directoryWritable, string warning)
    {
        var writable = directoryWritable ?? CanWrite;
        if (writable(exeDir))
        {
            return new DataDirectoryLocation(DataDirectoryMode.Portable, exeDir,
                Path.Combine(exeDir, ConfigFileName), CreatedFresh: true);
        }

        return new DataDirectoryLocation(DataDirectoryMode.AppData, appDataDir, appDataConfig,
            Warning: warning + ": " + appDataDir);
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// First run in a fresh folder: create state/relay/error-queue placeholders and
    /// logs, so the user sees the complete set next to the exe immediately.
    /// config.json itself is written by <see cref="ConfigStore"/>.
    /// </summary>
    public static IReadOnlyList<string> EnsureDataFiles(string dataDir)
    {
        var created = new List<string>();
        try
        {
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
            WriteIfMissing("state.json", "{\"version\":1,\"tasks\":{}}");
            WriteIfMissing("relay-state.json", "{\"version\":2,\"sessions\":{}}");
            WriteIfMissing("error-queue.json", "{\"version\":1,\"entries\":[]}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Reported by the caller; the stores recreate what they need.
        }

        return created;

        void WriteIfMissing(string name, string content)
        {
            var path = Path.Combine(dataDir, name);
            if (File.Exists(path))
                return;
            File.WriteAllText(path, content);
            created.Add(name);
        }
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
