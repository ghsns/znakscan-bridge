using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>Folders the portable copy receives: <c>&lt;target&gt;\In</c>, <c>Out</c>, <c>Processed</c>.</summary>
public sealed record PortableMigrationPlan(
    string TargetDir,
    string InDir,
    string OutDir,
    string ProcessedDir);

/// <summary>
/// Outcome of <see cref="PortableMigration.Apply"/>: per-folder counts, warnings and
/// an error. A file counts as <c>moved</c> only when it was copied and the original
/// was deleted; anything left in place counts as <c>copied</c>.
/// </summary>
public sealed record PortableMigrationResult(
    PortableMigrationPlan Plan,
    int InCopied,
    int OutCopied,
    int ProcessedCopied,
    int InMoved,
    int OutMoved,
    int ProcessedMoved,
    IReadOnlyList<string> Warnings,
    string? Error)
{
    public int Copied => InCopied + OutCopied + ProcessedCopied;
    public int Moved => InMoved + OutMoved + ProcessedMoved;
    public int Total => Copied + Moved;
    public bool Ok => Error is null;
}

/// <summary>
/// «Сделать переносимым»: moves the Bridge data folder (config/state/logs) into the
/// target and brings the task folders In/Out/Processed along with it, then rewrites
/// <c>&lt;target&gt;\config.json</c> so it points at <c>&lt;target&gt;\In|Out|Processed</c>.
///
/// A 1С infobase folder (<c>1Cv8.1CD</c>/<c>1Cv8Log</c> in the folder or one of its
/// three parents) is never modified: files are only copied there, originals stay.
/// </summary>
public static class PortableMigration
{
    public const string OneCDataFile = "1Cv8.1CD";
    public const string OneCLogDir = "1Cv8Log";
    private const int OneCAncestorDepth = 3;

    /// <summary>Where the In/Out/Processed folders of a portable copy live.</summary>
    public static PortableMigrationPlan Plan(string targetDir)
    {
        var target = NormalizeDir(targetDir);
        return new PortableMigrationPlan(
            target,
            Path.Combine(target, "In"),
            Path.Combine(target, "Out"),
            Path.Combine(target, "Processed"));
    }

    /// <summary>
    /// True when <paramref name="directory"/> is a 1С infobase folder or lies directly
    /// under one (e.g. <c>C:\1c_UT11\Out</c> for a base in <c>C:\1c_UT11</c>).
    /// Read-only: only existence checks, nothing is created.
    /// </summary>
    public static bool LooksLikeOneCBase(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        string dir;
        try
        {
            dir = NormalizeDir(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        for (var depth = 0; depth <= OneCAncestorDepth && dir.Length > 0; depth++)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, OneCDataFile)) ||
                    Directory.Exists(Path.Combine(dir, OneCLogDir)) ||
                    File.Exists(Path.Combine(dir, OneCLogDir)))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            dir = Path.GetDirectoryName(dir) ?? "";
        }

        return false;
    }

    /// <summary>
    /// Copies <paramref name="sourceDataDir"/> (config/state/relay/error-queue/logs) into
    /// <paramref name="targetDir"/>, then copies or moves the task/result/archive files
    /// from the current <paramref name="currentConfig"/> folders into the target
    /// In/Out/Processed, and finally rewrites the target config.json.
    /// On failure <paramref name="error"/> is set and the target config is left as copied.
    /// </summary>
    public static PortableMigrationResult Apply(
        string sourceDataDir,
        string targetDir,
        AppConfig? currentConfig,
        bool moveFiles,
        out string? error)
    {
        error = null;
        var warnings = new List<string>();
        var counts = new Counters();

        PortableMigrationPlan plan;
        string sourceRoot;
        try
        {
            plan = Plan(targetDir);
            sourceRoot = NormalizeDir(sourceDataDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "Некорректная папка данных: " + ex.Message;
            return Build(SafePlan(targetDir), counts, warnings, error);
        }

        if (SameDir(sourceRoot, plan.TargetDir))
        {
            error = "Целевая папка совпадает с текущей.";
            return Build(plan, counts, warnings, error);
        }

        try
        {
            Directory.CreateDirectory(plan.TargetDir);
            Directory.CreateDirectory(plan.InDir);
            Directory.CreateDirectory(plan.OutDir);
            Directory.CreateDirectory(plan.ProcessedDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = "Не удалось создать папки в «" + plan.TargetDir + "»: " + ex.Message;
            return Build(plan, counts, warnings, error);
        }

        // config/state/relay/error-queue/logs: the source stays intact, the target copy
        // is the one we then reconfigure below.
        DataDirectory.CopyTo(sourceRoot, plan.TargetDir, out var copyError);
        if (copyError is not null)
        {
            error = "Не удалось скопировать данные Bridge: " + copyError;
            return Build(plan, counts, warnings, error);
        }

        var inSource = SourceDir(currentConfig?.InDir, Path.Combine(sourceRoot, "In"));
        var outSource = SourceDir(currentConfig?.OutDir, Path.Combine(sourceRoot, "Out"));
        var processedSource = SourceDir(currentConfig?.ProcessedDir, Path.Combine(sourceRoot, "Processed"));

        var inOneC = LooksLikeOneCBase(inSource);
        var outOneC = LooksLikeOneCBase(outSource);
        var processedOneC = LooksLikeOneCBase(processedSource);
        WarnOneC("In", inSource, inOneC);
        WarnOneC("Out", outSource, outOneC);
        WarnOneC("Processed", processedSource, processedOneC);

        var inCounts = MigrateFolder(inSource, plan.InDir, plan.TargetDir, FolderKind.In,
            moveFiles && !inOneC, warnings);
        var outCounts = MigrateFolder(outSource, plan.OutDir, plan.TargetDir, FolderKind.Out,
            moveFiles && !outOneC, warnings);
        var processedCounts = MigrateFolder(processedSource, plan.ProcessedDir, plan.TargetDir,
            FolderKind.Processed, moveFiles && !processedOneC, warnings);

        counts.InCopied = inCounts.Copied;
        counts.InMoved = inCounts.Moved;
        counts.OutCopied = outCounts.Copied;
        counts.OutMoved = outCounts.Moved;
        counts.ProcessedCopied = processedCounts.Copied;
        counts.ProcessedMoved = processedCounts.Moved;

        // Only now, with the data in place, point the target config at the new folders.
        try
        {
            var store = new ConfigStore(
                Path.Combine(plan.TargetDir, DataDirectory.ConfigFileName),
                plan.TargetDir);
            store.Load();
            store.Update(c =>
            {
                c.InDir = plan.InDir;
                c.OutDir = plan.OutDir;
                c.ProcessedDir = plan.ProcessedDir;
            });
            warnings.AddRange(store.Warnings);

            // ConfigStore.Update swallows a failed save into Warnings, so read the file
            // back: a restart must not silently land on the old folders.
            var saved = File.Exists(store.ConfigPath)
                ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(store.ConfigPath), JsonDefaults.Config)
                : null;
            if (saved is null ||
                !SameDir(saved.InDir, plan.InDir) ||
                !SameDir(saved.OutDir, plan.OutDir) ||
                !SameDir(saved.ProcessedDir, plan.ProcessedDir))
            {
                error = "Не удалось записать новые папки In/Out/Processed в config.json: " + store.ConfigPath;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                      or InvalidOperationException or ArgumentException)
        {
            error = "Не удалось обновить config.json в целевой папке: " + ex.Message;
        }

        return Build(plan, counts, warnings, error);

        void WarnOneC(string label, string dir, bool isOneC)
        {
            if (!isOneC || !Directory.Exists(dir))
                return;
            warnings.Add($"{label}: папка 1С — файлы только скопированы, оригиналы оставлены ({dir}).");
        }
    }

    private enum FolderKind
    {
        In,
        Out,
        Processed,
    }

    private sealed class Counters
    {
        public int InCopied;
        public int OutCopied;
        public int ProcessedCopied;
        public int InMoved;
        public int OutMoved;
        public int ProcessedMoved;
    }

    private static PortableMigrationResult Build(
        PortableMigrationPlan plan,
        Counters counts,
        List<string> warnings,
        string? error) =>
        new(plan,
            counts.InCopied, counts.OutCopied, counts.ProcessedCopied,
            counts.InMoved, counts.OutMoved, counts.ProcessedMoved,
            warnings.ToArray(), error);

    private static PortableMigrationPlan SafePlan(string? targetDir)
    {
        string target;
        try
        {
            target = NormalizeDir(targetDir);
        }
        catch
        {
            target = (targetDir ?? "").Trim();
        }

        return new PortableMigrationPlan(
            target,
            Path.Combine(target, "In"),
            Path.Combine(target, "Out"),
            Path.Combine(target, "Processed"));
    }

    /// <summary>
    /// Copies (and, when allowed, deletes) matching top-level files. Subfolders are not
    /// touched: Processed gets a warning when it has any. A missing folder is normal.
    /// </summary>
    private static (int Copied, int Moved) MigrateFolder(
        string sourceDir,
        string targetDir,
        string targetRoot,
        FolderKind kind,
        bool moveFiles,
        List<string> warnings)
    {
        var label = Label(kind);
        if (sourceDir.Length == 0 || !Directory.Exists(sourceDir) || SameDir(sourceDir, targetDir))
            return (0, 0);

        string[] files;
        try
        {
            files = Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{label}: не удалось прочитать папку «{sourceDir}» ({ex.Message}).");
            return (0, 0);
        }

        var copied = 0;
        var moved = 0;
        foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            if (!Accept(kind, name))
                continue;

            // Already inside the target (source == target or source is a parent of target).
            if (IsSameOrUnder(file, targetRoot) || IsSameOrUnder(file, targetDir))
                continue;

            long length;
            string destination;
            try
            {
                length = new FileInfo(file).Length;
                destination = FileNames.UniquePath(targetDir, name);
                File.Copy(file, destination, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{label}: не удалось скопировать «{name}» ({ex.Message}).");
                continue;
            }

            if (new FileInfo(destination).Length != length)
            {
                warnings.Add($"{label}: «{name}» скопирован неполностью; оригинал оставлен.");
                continue;
            }

            if (moveFiles)
            {
                try
                {
                    File.Delete(file);
                    moved++;
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"{label}: «{name}» скопирован, но оригинал удалить не удалось " +
                                 $"({ex.Message}); оригинал оставлен.");
                }
            }

            copied++;
        }

        if (kind == FolderKind.Processed)
        {
            try
            {
                var subdirs = Directory.GetDirectories(sourceDir);
                if (subdirs.Length > 0)
                {
                    var names = string.Join(", ", subdirs.Take(3).Select(Path.GetFileName));
                    warnings.Add($"Processed: подпапки не переносились ({subdirs.Length}): {names}" +
                                 (subdirs.Length > 3 ? "…" : "") + ".");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort only.
            }
        }

        return (copied, moved);
    }

    private static string Label(FolderKind kind) => kind switch
    {
        FolderKind.In => "In",
        FolderKind.Out => "Out",
        _ => "Processed",
    };

    /// <summary>In: only documented task prefixes; Out/Processed: .csv/.json, no noise.</summary>
    private static bool Accept(FolderKind kind, string name)
    {
        if (kind == FolderKind.In)
            return FileNames.IsTaskFile(name);

        if (!FileNames.HasAllowedExtension(name) || FileNames.IsTempName(name))
            return false;

        return !name.StartsWith('.') &&
               !string.Equals(name, "thumbs.db", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase);
    }

    private static string SourceDir(string? configured, string fallback)
    {
        var raw = string.IsNullOrWhiteSpace(configured) ? fallback : configured;
        try
        {
            return NormalizeDir(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    private static string NormalizeDir(string? value)
    {
        var path = Environment.ExpandEnvironmentVariables((value ?? "").Trim().Trim('"'));
        if (path.Length == 0)
            throw new ArgumentException("Путь не задан.");
        return Path.GetFullPath(path);
    }

    private static bool SameDir(string left, string right) =>
        string.Equals(TrimSeparators(left), TrimSeparators(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrUnder(string path, string root)
    {
        var item = TrimSeparators(path);
        var parent = TrimSeparators(root);
        if (item.Length == 0 || parent.Length == 0)
            return false;
        if (string.Equals(item, parent, StringComparison.OrdinalIgnoreCase))
            return true;

        return item.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               item.StartsWith(parent + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimSeparators(string value) =>
        value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
