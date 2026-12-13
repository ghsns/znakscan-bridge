using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// «Отчёт об ошибке»: packs the recent log files and crash records into one zip.
/// Nothing is uploaded automatically; the user reviews the form and decides whether
/// to send it. Text logs and info.txt pass through <see cref="SupportLogMasker"/>:
/// phone names, the Windows user/profile, IP addresses, In/Out/Processed paths and
/// task/result file names are replaced. Secrets never enter the report.
/// </summary>
internal static class Diagnostics
{
    public const string SupportEmail = "ZnakScan@mail.ru";

    /// <summary>Newest log tail kept per file; the overall budget is below.</summary>
    private const long MaxLogTailBytes = 4 * 1024 * 1024;
    /// <summary>Total source-log budget before the zip-size check (compression shrinks it).</summary>
    private const long InitialLogBudgetBytes = 7 * 1024 * 1024;
    private const int MaxLogFiles = 5;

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

    /// <summary>Builds the masked zip and returns its full path (≤ 9 MB).</summary>
    public static string BuildReport(AppConfig config, string logDir, string configPath)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ZnakScanDiag");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"znakscan-bridge-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var masker = new SupportLogMasker(config);

        // Masked text may still be incompressible; rebuild with a smaller log
        // budget until the resulting zip fits under the server limit.
        var budget = InitialLogBudgetBytes;
        while (true)
        {
            using var memory = new MemoryStream();
            BuildZip(memory, config, logDir, configPath, masker, budget);
            if (memory.Length <= SupportReportDefaults.MaxZipBytes || budget == 0)
            {
                File.WriteAllBytes(path, memory.ToArray());
                return path;
            }

            budget /= 2;
        }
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

    /// <summary>Opens the default mail app with the subject, comment and a short body.</summary>
    public static void ComposeMail(string reportPath, string? comment = null)
    {
        var subject = Uri.EscapeDataString(AppInfo.Title + ": отчёт об ошибке");
        var details = string.IsNullOrWhiteSpace(comment) ? "" : comment.Trim() + "\r\n\r\n";
        var body = Uri.EscapeDataString(
            "Здравствуйте!\r\n\r\n" +
            "Прикладываю отчёт " + AppInfo.Title + ".\r\n" +
            "Что делали и что пошло не так:\r\n" + details +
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

    private static void BuildZip(
        Stream output,
        AppConfig config,
        string logDir,
        string configPath,
        SupportLogMasker masker,
        long logBudget)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        WriteText(zip, "info.txt", masker.Mask(Info(config, configPath)));
        WriteText(zip, "README.txt",
            "Отчёт " + AppInfo.Title + ".\r\n\r\n" +
            "Внутри: версия и настройки (без ключей), журналы работы и записи о сбоях.\r\n" +
            "Журналы замаскированы: имена телефонов, пользователь Windows, IP-адреса,\r\n" +
            "пути In/Out/Processed и имена файлов заданий заменены служебными метками.\r\n" +
            "В отчёте остаются технические данные: версия, ОС, тексты ошибок и коды.\r\n" +
            "Прикрепите этот файл к письму в поддержку или отправьте из окна «Отчёт об ошибке».\r\n");

        var logs = AddMaskedLogs(zip, logDir, masker, logBudget);
        WriteText(zip, "summary.txt",
            $"Файлов журнала: {logs}\r\n" +
            $"Записей о сбоях: {RecentFiles(logDir, "crash-*.log", MaxLogFiles).Count}\r\n");
    }

    private static int AddMaskedLogs(
        ZipArchive zip, string logDir, SupportLogMasker masker, long budget)
    {
        if (budget <= 0)
            return 0;

        var added = 0;
        long remaining = budget;
        foreach (var file in RecentFiles(logDir, "*.log", MaxLogFiles))
        {
            if (remaining <= 0)
                break;

            try
            {
                var tail = ReadTail(file, (int)Math.Min(MaxLogTailBytes, remaining), out var truncated);
                if (tail.Length == 0)
                    continue;
                if (truncated)
                    tail = "…\r\n" + tail;

                var masked = masker.Mask(tail);
                var bytes = Encoding.UTF8.GetBytes(masked);
                if (bytes.Length > remaining)
                    bytes = TailUtf8(bytes, (int)remaining);
                if (bytes.Length == 0)
                    continue;

                var entry = zip.CreateEntry("logs/" + Path.GetFileName(file), CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(bytes, 0, bytes.Length);
                remaining -= bytes.Length;
                added++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                           RegexMatchTimeoutException)
            {
                // A locked or vanished log must not break the report.
            }
        }

        return added;
    }

    private static string ReadTail(string path, int maxBytes, out bool truncated)
    {
        truncated = false;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        var take = (int)Math.Min(length, Math.Max(0, maxBytes));
        if (take <= 0)
            return "";

        truncated = take < length;
        stream.Seek(-take, SeekOrigin.End);
        var buffer = new byte[take];
        var read = 0;
        while (read < take)
        {
            var chunk = stream.Read(buffer, read, take - read);
            if (chunk <= 0)
                break;
            read += chunk;
        }

        return new UTF8Encoding(false, false).GetString(buffer, 0, read);
    }

    private static byte[] TailUtf8(byte[] bytes, int maxBytes)
    {
        if (maxBytes <= 0)
            return Array.Empty<byte>();
        if (bytes.Length <= maxBytes)
            return bytes;

        var start = bytes.Length - maxBytes;
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80)
            start++;
        var result = new byte[bytes.Length - start];
        Buffer.BlockCopy(bytes, start, result, 0, result.Length);
        return result;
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
        sb.AppendLine("  secureFolders: " + config.SecureFolders);
        sb.AppendLine("  oneCGroup: " + (string.IsNullOrWhiteSpace(config.OneCGroup) ? "—" : config.OneCGroup));
        sb.AppendLine("  relayEnabled: " + config.RelayEnabled);
        sb.AppendLine("  relayUrl: " + config.RelayUrl);
        sb.AppendLine("  pairedDevices: " + config.PairedDevices.Count);
        sb.AppendLine("  autostart: " + config.Autostart);
        sb.AppendLine("  minimizeToTrayOnClose: " + config.MinimizeToTrayOnClose);
        sb.AppendLine("  in: " + config.InDir);
        sb.AppendLine("  out: " + config.OutDir);
        sb.AppendLine("  processed: " + config.ProcessedDir);
        sb.AppendLine("  config: " + configPath);
        sb.AppendLine();
        sb.AppendLine("Ключи (ScanApiKey, RelayBridgeKey, RelayDeviceSecret, SupportReportKey)");
        sb.AppendLine("и имена подключённых устройств в отчёт не включаются.");
        return sb.ToString();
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
}
