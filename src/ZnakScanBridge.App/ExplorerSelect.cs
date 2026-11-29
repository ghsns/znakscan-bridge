using System.Diagnostics;

namespace ZnakScanBridge.App;

internal sealed record ExplorerTarget(string Folder, string? File, bool Select);

/// <summary>
/// Opens Explorer with a file selected (`explorer.exe /select,"..."`), or the
/// containing folder when the file was deleted/moved. If a task file was acked,
/// it now lives in Processed; that copy is selected instead.
/// </summary>
internal static class ExplorerSelect
{
    public static string BuildArguments(string path) => $"/select,\"{path}\"";

    public static ExplorerTarget ResolveTarget(string path, string processedDir)
    {
        var full = Path.GetFullPath(path);
        if (Directory.Exists(full))
            return new ExplorerTarget(full, null, false);

        if (File.Exists(full))
            return new ExplorerTarget(Path.GetDirectoryName(full) ?? full, full, true);

        var name = Path.GetFileName(full);
        var processedFull = string.IsNullOrWhiteSpace(processedDir)
            ? ""
            : Path.GetFullPath(processedDir);
        if (processedFull.Length > 0)
        {
            var processed = FindInProcessed(processedFull, name);
            if (processed is not null)
                return new ExplorerTarget(Path.GetDirectoryName(processed) ?? processedFull, processed, true);
        }

        var folder = Path.GetDirectoryName(full);
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            return new ExplorerTarget(folder, null, false);

        if (processedFull.Length > 0 && Directory.Exists(processedFull))
            return new ExplorerTarget(processedFull, null, false);

        return new ExplorerTarget(folder ?? "", null, false);
    }

    public static bool TryOpen(string path, string processedDir)
    {
        try
        {
            var target = ResolveTarget(path, processedDir);
            if (target.Select && target.File is { } file)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = BuildArguments(file),
                    UseShellExecute = true,
                });
                return true;
            }

            if (string.IsNullOrWhiteSpace(target.Folder) || !Directory.Exists(target.Folder))
                return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = target.Folder,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindInProcessed(string processedDir, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var exact = Path.Combine(processedDir, name);
        if (File.Exists(exact))
            return exact;

        // TaskStore.UniquePath renames duplicates to "stem-N.ext".
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        if (string.IsNullOrWhiteSpace(stem))
            return null;

        try
        {
            return Directory.EnumerateFiles(processedDir, $"{stem}-*{ext}")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
