namespace ZnakScanBridge.Core;

/// <summary>
/// Retention for the Out folder. Out holds real marking codes (results and
/// uploads), so it must not grow forever. Deletion is best effort and never
/// touches directories outside Out.
/// </summary>
public static class OutRetention
{
    /// <summary>Alias used by 1С compatibility mode; protected while fresh.</summary>
    public const string ResultAliasName = "result.csv";

    /// <summary>1С report with codes; protected while fresh.</summary>
    public const string ReportName = "report.txt";

    /// <summary>These names are never deleted while younger than a day.</summary>
    public static readonly TimeSpan FreshProtection = TimeSpan.FromDays(1);

    /// <summary>
    /// Deletes files older than <paramref name="retentionDays"/>. 0 or less means
    /// «never clean». <c>result.csv</c> and <c>report.txt</c> younger than a day are
    /// kept even when the retention window allows deletion, because 1С may still be
    /// reading them. Leftover temp files (<c>.tmp*</c>, <c>*.part</c>) older than a
    /// day are always removed.
    /// </summary>
    public static int Cleanup(string? directory, int retentionDays, DateTimeOffset now)
    {
        if (retentionDays <= 0 || !IsUsable(directory, out var full))
            return 0;

        var cutoff = now.UtcDateTime.AddDays(-retentionDays);
        var fresh = now.UtcDateTime - FreshProtection;
        var removed = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists)
                        continue;

                    var modified = info.LastWriteTimeUtc;
                    if (FileNames.IsTempName(info.Name))
                    {
                        if (modified < fresh)
                        {
                            File.Delete(file);
                            removed++;
                        }

                        continue;
                    }

                    if (modified >= cutoff)
                        continue;

                    if (modified >= fresh &&
                        (string.Equals(info.Name, ResultAliasName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(info.Name, ReportName, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file may be open in 1С/Excel; keep it for the next pass.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable folder: nothing else to do.
        }

        return removed;
    }

    private static bool IsUsable(string? directory, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        try
        {
            full = Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!Directory.Exists(full))
            return false;

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
            return false;

        return !string.Equals(
            full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }
}
