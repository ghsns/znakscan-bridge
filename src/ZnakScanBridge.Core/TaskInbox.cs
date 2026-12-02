using System.Security.Cryptography;

namespace ZnakScanBridge.Core;

public enum TaskInboxStatus
{
    Added,
    AlreadyQueued,
    Rejected,
}

public sealed record TaskInboxResult(TaskInboxStatus Status, string? Path, string Message);

/// <summary>
/// Puts a file chosen in Explorer into the inbox under a <c>task_</c> name, which
/// is the naming the queue expects (<see cref="FileNames.IsTaskFile"/>). The copy
/// goes through a <c>.part</c> file, so a half-written task is never picked up.
/// </summary>
public static class TaskInbox
{
    /// <summary>Inbox name for a selected file: <c>task_&lt;stem&gt;.csv</c>.</summary>
    public static string TaskName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        // Any recognized task name (task*, accept_*, ship_*…) keeps its name; a
        // random file gets the conventional `task_` prefix.
        if (FileNames.IsTaskFile(name))
            return name;

        var ext = Path.GetExtension(name).ToLowerInvariant();
        var stem = FileNames.SafeStem(FileNames.TaskStem(name));
        return $"task_{stem}{ext}";
    }

    public static TaskInboxResult Send(string sourcePath, string inDir)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return new TaskInboxResult(TaskInboxStatus.Rejected, null, "файл не выбран");

        sourcePath = sourcePath.Trim().Trim('"');
        if (!File.Exists(sourcePath))
            return new TaskInboxResult(TaskInboxStatus.Rejected, null, $"Файл не найден: {sourcePath}");

        if (!FileNames.HasAllowedExtension(sourcePath))
            return new TaskInboxResult(TaskInboxStatus.Rejected, null,
                $"{Path.GetFileName(sourcePath)}: нужен файл .csv или .json");

        var full = Path.GetFullPath(sourcePath);
        var targetDir = Path.GetFullPath(inDir);
        Directory.CreateDirectory(targetDir);

        var name = TaskName(Path.GetFileName(full));
        var candidate = Path.Combine(targetDir, name);

        // The same task is already waiting: do not create a duplicate package.
        if (File.Exists(candidate) && SameContent(full, candidate))
            return new TaskInboxResult(TaskInboxStatus.AlreadyQueued, candidate,
                $"{name}: уже в очереди");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var destination = FileNames.UniquePath(targetDir, name);
            var temp = destination + ".part";
            try
            {
                File.Copy(full, temp, overwrite: true);
                File.Move(temp, destination);
                return new TaskInboxResult(TaskInboxStatus.Added, destination, name);
            }
            catch (IOException) when (attempt < 2)
            {
                // A name collision between UniquePath and Move: pick another one.
                TryDelete(temp);
            }
        }

        return new TaskInboxResult(TaskInboxStatus.Rejected, null,
            $"{name}: не удалось скопировать в папку заданий");
    }

    private static bool SameContent(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a);
            var fb = new FileInfo(b);
            if (fa.Length != fb.Length)
                return false;

            using var sa = File.OpenRead(a);
            using var sb = File.OpenRead(b);
            return SHA256.HashData(sa).AsSpan().SequenceEqual(SHA256.HashData(sb));
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort
        }
    }
}
