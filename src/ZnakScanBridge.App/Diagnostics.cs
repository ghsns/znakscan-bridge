using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// «Отчёт об ошибке»: packs the recent log files and crash records into one zip
/// the user can attach to a letter. Nothing is uploaded automatically; the file
/// is written to %TEMP%, shown in Explorer, and the user decides whether to send
/// it. The token, relay keys, device names and local user name are never written
/// into the report.
/// </summary>
internal static class Diagnostics
{
    public const string SupportEmail = "ZnakScan@mail.ru";

    private const long MaxLogBytes = 4 * 1024 * 1024;

    /// <summary>Newest crash file written in the last <paramref name="within"/>.</summary>
    public static string? RecentCrash(string logDir, TimeSpan? within = null)
    {
        try
        {
            if (!Directory.Exists(logDir))
                return null;
            var limit = DateTime.UtcNow - (within ?? TimeSpan.FromDays(7));
            return Directory.GetFiles(logDir, "crash-*.log")
                .Where(file => File.GetLastWriteTimeUtc(file) >= limit)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Builds the zip and returns its full path.</summary>
    public static string BuildReport(AppConfig config, string logDir, string configPath)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ZnakScanDiag");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"znakscan-bridge-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteText(zip, "info.txt", Info(config, configPath));
        WriteText(zip, "README.txt",
            "Отчёт " + AppInfo.Title + ".\r\n\r\n" +
            "Внутри: версия и настройки (без ключей), журналы работы и записи о сбоях.\r\n" +
            "Прикрепите этот файл к письму в поддержку.\r\n");

        var logs = 0;
        foreach (var file in RecentFiles(logDir, "*.log", 5))
        {
            if (!TryAddFile(zip, "logs/" + Path.GetFileName(file), file))
                continue;
            logs++;
        }

        WriteText(zip, "summary.txt",
            $"Файлов журнала: {logs}\r\n" +
            $"Записей о сбоях: {RecentFiles(logDir, "crash-*.log", 5).Count}\r\n");
        return path;
    }

    /// <summary>Opens Explorer with the report selected.</summary>
    public static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // Explorer is a convenience only; the path is also shown in the dialog.
        }
    }

    /// <summary>Opens the default mail app with the subject and a short body.</summary>
    public static void ComposeMail(string reportPath)
    {
        var subject = Uri.EscapeDataString(AppInfo.Title + ": отчёт об ошибке");
        var body = Uri.EscapeDataString(
            "Здравствуйте!\r\n\r\n" +
            "Прикладываю отчёт " + AppInfo.Title + ".\r\n" +
            "Что делали и что пошло не так:\r\n\r\n\r\n" +
            "Файл отчёта: " + reportPath + "\r\n");
        try
        {
            Process.Start(new ProcessStartInfo($"mailto:{SupportEmail}?subject={subject}&body={body}")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // No mail client: the user still has the file in Explorer.
        }
    }

    private static string Info(AppConfig config, string configPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine(AppInfo.Title + " — отчёт об ошибке");
        sb.AppendLine("дата: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("версия: " + AppInfo.Version);
        sb.AppendLine("windows: " + Environment.OSVersion.VersionString + ", 64-bit=" +
                      Environment.Is64BitOperatingSystem);
        sb.AppendLine("net: " + Environment.Version);
        sb.AppendLine();
        sb.AppendLine("Настройки (без ключей):");
        sb.AppendLine("  port: " + config.Port);
        sb.AppendLine("  lan: " + config.AllowCgnat);
        sb.AppendLine("  deleteAfterProcess: " + config.DeleteAfterProcess);
        sb.AppendLine("  processedRetentionDays: " + config.ProcessedRetentionDays);
        sb.AppendLine("  outRetentionDays: " + config.OutRetentionDays);
        sb.AppendLine("  copyResultCsvFor1C: " + config.CopyResultCsvFor1C);
        sb.AppendLine("  secureFolders: " + config.SecureFolders);
        sb.AppendLine("  oneCGroup: " + (string.IsNullOrWhiteSpace(config.OneCGroup) ? "—" : config.OneCGroup));
        sb.AppendLine("  relayEnabled: " + config.RelayEnabled);
        sb.AppendLine("  relayUrl: " + config.RelayUrl);
        sb.AppendLine("  pairedDevices: " + config.PairedDevices.Count);
        sb.AppendLine("  autostart: " + config.Autostart);
        sb.AppendLine("  minimizeToTrayOnClose: " + config.MinimizeToTrayOnClose);
        sb.AppendLine("  in: " + Mask(config.InDir));
        sb.AppendLine("  out: " + Mask(config.OutDir));
        sb.AppendLine("  processed: " + Mask(config.ProcessedDir));
        sb.AppendLine("  config: " + Mask(configPath));
        sb.AppendLine();
        sb.AppendLine("Ключи (Token, RelayBridgeKey, RelayDeviceSecret) и имена");
        sb.AppendLine("подключённых устройств в отчёт не включаются.");
        return sb.ToString();
    }

    private static string Mask(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;
        var user = Environment.UserName;
        if (!string.IsNullOrEmpty(user))
            path = path.Replace(user, "<пользователь>", StringComparison.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
            path = path.Replace(profile, "<профиль>", StringComparison.OrdinalIgnoreCase);
        return path;
    }

    private static List<string> RecentFiles(string dir, string pattern, int count)
    {
        try
        {
            if (!Directory.Exists(dir))
                return new List<string>();
            return Directory.GetFiles(dir, pattern)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(count)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void WriteText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    /// <summary>Adds a log file, keeping only its tail when it is too large.</summary>
    private static bool TryAddFile(ZipArchive zip, string name, string path)
    {
        try
        {
            var info = new FileInfo(path);
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var output = entry.Open();
            if (info.Length <= MaxLogBytes)
            {
                using var input = File.OpenRead(path);
                input.CopyTo(output);
                return true;
            }

            // Huge log: keep the last 4 MB, which is where the failure is.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(-MaxLogBytes, SeekOrigin.End);
            stream.CopyTo(output);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
