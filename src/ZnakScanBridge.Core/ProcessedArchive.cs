namespace ZnakScanBridge.Core;

/// <summary>
/// Maintenance for the Processed folder. It is the archive of finished tasks:
/// those files are never offered to phones again and are kept for history.
/// Deletion is best effort and never touches directories outside Processed.
/// </summary>
public static class ProcessedArchive
{
    /// <summary>Number of files currently kept in the archive.</summary>
    public static int CountFiles(string directory)
    {
        if (!IsUsable(directory, out var full))
            return 0;

        try
        {
            return Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Deletes archived files older than <paramref name="olderThanUtc"/>.</summary>
    public static int Cleanup(string directory, DateTimeOffset olderThanUtc)
    {
        if (!IsUsable(directory, out var full))
            return 0;

        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= olderThanUtc.UtcDateTime)
                        continue;
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file may be open in another program; keep it for the next pass.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable directory: nothing else to do.
        }

        return removed;
    }

    /// <summary>Deletes every archived file (not subdirectories).</summary>
    public static int Clear(string directory)
    {
        if (!IsUsable(directory, out var full))
            return 0;

        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Locked file: report what was actually removed.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable directory: nothing else to do.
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

        // Never treat a drive root as an archive folder.
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
            return false;
        return !string.Equals(
            full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }
}
