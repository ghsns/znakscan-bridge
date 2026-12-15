using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class PortableMigrationTests
{
    [Fact]
    public void Plan_PutsInOutProcessedInsideTarget()
    {
        using var temp = new TempDir();
        var target = temp.Combine("portable");

        var plan = PortableMigration.Plan(target);

        Assert.Equal(Path.GetFullPath(target), plan.TargetDir);
        Assert.Equal(Path.Combine(Path.GetFullPath(target), "In"), plan.InDir);
        Assert.Equal(Path.Combine(Path.GetFullPath(target), "Out"), plan.OutDir);
        Assert.Equal(Path.Combine(Path.GetFullPath(target), "Processed"), plan.ProcessedDir);
    }

    [Fact]
    public void Apply_In_CopiesOnlyTaskFiles()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        var inDir = temp.Combine("old-in");
        Directory.CreateDirectory(inDir);
        File.WriteAllText(Path.Combine(inDir, "task_a.csv"), "task");
        File.WriteAllText(Path.Combine(inDir, "collect_b.json"), "{}");
        File.WriteAllText(Path.Combine(inDir, "1Cv8.1CD"), "base-bytes");
        File.WriteAllText(Path.Combine(inDir, "result.csv"), "not-a-task");

        var config = new AppConfig
        {
            InDir = inDir,
            OutDir = temp.Combine("missing-out"),
            ProcessedDir = temp.Combine("missing-processed"),
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: false, out var error);

        Assert.Null(error);
        Assert.True(result.Ok);
        var targetIn = Path.Combine(target, "In");
        Assert.True(File.Exists(Path.Combine(targetIn, "task_a.csv")));
        Assert.True(File.Exists(Path.Combine(targetIn, "collect_b.json")));
        Assert.False(File.Exists(Path.Combine(targetIn, "1Cv8.1CD")));
        Assert.False(File.Exists(Path.Combine(targetIn, "result.csv")));

        // Copy mode: everything stays in the old folder, including the 1С file.
        Assert.True(File.Exists(Path.Combine(inDir, "task_a.csv")));
        Assert.True(File.Exists(Path.Combine(inDir, "collect_b.json")));
        Assert.True(File.Exists(Path.Combine(inDir, "1Cv8.1CD")));
        Assert.True(File.Exists(Path.Combine(inDir, "result.csv")));
        Assert.Equal(2, result.InCopied);
        Assert.Equal(0, result.InMoved);
    }

    [Fact]
    public void Apply_OutAndProcessed_CopyOnlyCsvJsonWithoutTemp()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        var outDir = temp.Combine("old-out");
        var processedDir = temp.Combine("old-processed");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(processedDir);

        File.WriteAllText(Path.Combine(outDir, "result.csv"), "r1");
        File.WriteAllText(Path.Combine(outDir, "result.json"), "{}");
        File.WriteAllText(Path.Combine(outDir, "result.tmp"), "tmp");
        File.WriteAllText(Path.Combine(outDir, "readme.txt"), "txt");
        File.WriteAllText(Path.Combine(outDir, "~$result.csv"), "lock");

        File.WriteAllText(Path.Combine(processedDir, "result_1.csv"), "p1");
        File.WriteAllText(Path.Combine(processedDir, "report.json"), "{}");
        File.WriteAllText(Path.Combine(processedDir, "result.part"), "part");

        var config = new AppConfig
        {
            InDir = temp.Combine("missing-in"),
            OutDir = outDir,
            ProcessedDir = processedDir,
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: false, out var error);

        Assert.Null(error);
        var targetOut = Path.Combine(target, "Out");
        Assert.True(File.Exists(Path.Combine(targetOut, "result.csv")));
        Assert.True(File.Exists(Path.Combine(targetOut, "result.json")));
        Assert.False(File.Exists(Path.Combine(targetOut, "result.tmp")));
        Assert.False(File.Exists(Path.Combine(targetOut, "readme.txt")));
        Assert.False(File.Exists(Path.Combine(targetOut, "~$result.csv")));

        var targetProcessed = Path.Combine(target, "Processed");
        Assert.True(File.Exists(Path.Combine(targetProcessed, "result_1.csv")));
        Assert.True(File.Exists(Path.Combine(targetProcessed, "report.json")));
        Assert.False(File.Exists(Path.Combine(targetProcessed, "result.part")));

        Assert.Equal(2, result.OutCopied);
        Assert.Equal(2, result.ProcessedCopied);
    }

    [Fact]
    public void Apply_MoveFiles_RemovesOriginalFromOrdinaryFolder()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        var inDir = temp.Combine("old-in");
        Directory.CreateDirectory(inDir);
        var original = Path.Combine(inDir, "task_move.csv");
        File.WriteAllText(original, "task");

        var config = new AppConfig
        {
            InDir = inDir,
            OutDir = temp.Combine("missing-out"),
            ProcessedDir = temp.Combine("missing-processed"),
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: true, out var error);

        Assert.Null(error);
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(Path.Combine(target, "In", "task_move.csv")));
        Assert.Equal(0, result.InCopied);
        Assert.Equal(1, result.InMoved);
    }

    [Fact]
    public void Apply_MoveFiles_InsideOneCBase_KeepsOriginals()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        var baseDir = temp.Combine("1c_UT11");
        var outDir = Path.Combine(baseDir, "Out");
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(baseDir, "1Cv8.1CD"), "base-bytes");
        var original = Path.Combine(outDir, "result.csv");
        File.WriteAllText(original, "r");

        Assert.True(PortableMigration.LooksLikeOneCBase(baseDir));
        Assert.True(PortableMigration.LooksLikeOneCBase(outDir));

        var config = new AppConfig
        {
            InDir = temp.Combine("missing-in"),
            OutDir = outDir,
            ProcessedDir = temp.Combine("missing-processed"),
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: true, out var error);

        Assert.Null(error);
        Assert.True(File.Exists(original));
        Assert.Equal("r", File.ReadAllText(original));
        Assert.True(File.Exists(Path.Combine(target, "Out", "result.csv")));
        Assert.Equal(0, result.OutMoved);
        Assert.Equal(1, result.OutCopied);
        Assert.Contains(result.Warnings, w => w.Contains("1С", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_RewritesTargetConfig_AndLeavesSourceConfigUntouched()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        Directory.CreateDirectory(source);
        var oldIn = temp.Combine("old-in");
        var oldOut = temp.Combine("old-out");
        var oldProcessed = temp.Combine("old-processed");
        Directory.CreateDirectory(oldIn);
        Directory.CreateDirectory(oldOut);
        Directory.CreateDirectory(oldProcessed);

        var store = new ConfigStore(Path.Combine(source, "config.json"), source);
        store.Load();
        store.Update(c =>
        {
            c.InDir = oldIn;
            c.OutDir = oldOut;
            c.ProcessedDir = oldProcessed;
        });
        var sourceConfigBefore = File.ReadAllText(store.ConfigPath);
        var keyBefore = store.Current.ScanApiKey;

        var target = temp.Combine("portable");
        var result = PortableMigration.Apply(source, target, store.Current, moveFiles: false, out var error);

        Assert.Null(error);
        Assert.True(result.Ok);
        var plan = PortableMigration.Plan(target);

        var reloaded = new ConfigStore(Path.Combine(target, "config.json"), target).Load();
        Assert.Equal(plan.InDir, reloaded.InDir);
        Assert.Equal(plan.OutDir, reloaded.OutDir);
        Assert.Equal(plan.ProcessedDir, reloaded.ProcessedDir);
        Assert.True(Directory.Exists(reloaded.InDir));
        Assert.True(Directory.Exists(reloaded.OutDir));
        Assert.True(Directory.Exists(reloaded.ProcessedDir));

        // DPAPI secrets survive the copy (same Windows user).
        Assert.Equal(keyBefore, reloaded.ScanApiKey);

        // The old config is only read, never written.
        Assert.Equal(sourceConfigBefore, File.ReadAllText(store.ConfigPath));
    }

    [Fact]
    public void Apply_NameCollision_CreatesSuffixAndKeepsExistingFile()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        var inDir = temp.Combine("old-in");
        Directory.CreateDirectory(inDir);
        File.WriteAllText(Path.Combine(inDir, "task_a.csv"), "new");

        var targetIn = Path.Combine(target, "In");
        Directory.CreateDirectory(targetIn);
        File.WriteAllText(Path.Combine(targetIn, "task_a.csv"), "old");

        var config = new AppConfig
        {
            InDir = inDir,
            OutDir = temp.Combine("missing-out"),
            ProcessedDir = temp.Combine("missing-processed"),
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: false, out var error,
            overwriteExistingTarget: true);

        Assert.Null(error);
        Assert.Equal("old", File.ReadAllText(Path.Combine(targetIn, "task_a.csv")));
        Assert.True(File.Exists(Path.Combine(targetIn, "task_a-2.csv")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(targetIn, "task_a-2.csv")));
        Assert.Equal(1, result.InCopied);
    }

    [Fact]
    public void Apply_NonEmptyTarget_IsRefusedWithoutConfirmation()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var existingConfig = Path.Combine(target, "config.json");
        var existingLog = Path.Combine(target, "logs", "bridge.log");
        Directory.CreateDirectory(Path.Combine(target, "logs"));
        File.WriteAllText(existingConfig, "{\"keep\":true}");
        File.WriteAllText(existingLog, "old-log");
        File.WriteAllText(Path.Combine(target, "unrelated.txt"), "keep-me");

        var config = new AppConfig
        {
            InDir = temp.Combine("old-in"),
            OutDir = temp.Combine("old-out"),
            ProcessedDir = temp.Combine("old-processed"),
        };
        var result = PortableMigration.Apply(source, target, config, moveFiles: false, out var error);

        Assert.NotNull(error);
        Assert.Contains("не пуста", error);
        Assert.False(result.Ok);
        Assert.Equal("{\"keep\":true}", File.ReadAllText(existingConfig));
        Assert.Equal("old-log", File.ReadAllText(existingLog));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(target, "unrelated.txt")));
        Assert.Empty(Directory.GetDirectories(temp.Path, "*.stage-*"));
    }

    [Fact]
    public void Apply_NonEmptyTarget_WithConfirmation_BacksUpAndReplacesData()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        Directory.CreateDirectory(source);
        var sourceStore = new ConfigStore(Path.Combine(source, "config.json"), source);
        sourceStore.Load();
        sourceStore.Save();

        var target = temp.Combine("portable");
        Directory.CreateDirectory(Path.Combine(target, "logs"));
        var oldConfig = "{\"old\":\"config\"}";
        var oldState = "{\"old\":\"state\"}";
        File.WriteAllText(Path.Combine(target, "config.json"), oldConfig);
        File.WriteAllText(Path.Combine(target, "state.json"), oldState);
        File.WriteAllText(Path.Combine(target, "logs", "bridge.log"), "old-log");

        var config = new AppConfig
        {
            InDir = Path.Combine(source, "In"),
            OutDir = Path.Combine(source, "Out"),
            ProcessedDir = Path.Combine(source, "Processed"),
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: false,
            out var error, overwriteExistingTarget: true);

        Assert.Null(error);
        Assert.True(result.Ok);
        var backups = Directory.GetDirectories(target, "_backup-*");
        var backup = Assert.Single(backups);
        Assert.Equal(oldConfig, File.ReadAllText(Path.Combine(backup, "config.json")));
        Assert.Equal(oldState, File.ReadAllText(Path.Combine(backup, "state.json")));
        Assert.Equal("old-log", File.ReadAllText(Path.Combine(backup, "logs", "bridge.log")));

        var reloaded = new ConfigStore(Path.Combine(target, "config.json"), target).Load();
        Assert.Equal(Path.Combine(target, "In"), reloaded.InDir);
        Assert.Equal(Path.Combine(target, "Out"), reloaded.OutDir);
        Assert.Equal(Path.Combine(target, "Processed"), reloaded.ProcessedDir);
        Assert.Empty(Directory.GetDirectories(temp.Path, "*.stage-*"));
    }

    [Fact]
    public void Apply_NonEmptyTarget_ValidationFailure_DoesNotOverwriteExistingFiles()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var oldConfig = "{\"keep\":true}";
        File.WriteAllText(Path.Combine(target, "config.json"), oldConfig);

        var config = new AppConfig
        {
            InDir = temp.Combine("old-in"),
            OutDir = temp.Combine("old-out"),
            ProcessedDir = temp.Combine("old-processed"),
        };
        var result = PortableMigration.ApplyCore(source, target, config, moveFiles: false,
            (_, _) => "validation failed", out var error, overwriteExistingTarget: true);

        Assert.Equal("validation failed", error);
        Assert.Equal(oldConfig, File.ReadAllText(Path.Combine(target, "config.json")));
        Assert.Empty(Directory.GetDirectories(target, "_backup-*"));
        Assert.Empty(Directory.GetDirectories(temp.Path, "*.stage-*"));
    }

    [Fact]
    public void Apply_SourceEqualsTarget_ReturnsError()
    {
        using var temp = new TempDir();
        var dir = temp.Combine("data");
        Directory.CreateDirectory(dir);

        var config = new AppConfig
        {
            InDir = Path.Combine(dir, "In"),
            OutDir = Path.Combine(dir, "Out"),
            ProcessedDir = Path.Combine(dir, "Processed"),
        };

        var result = PortableMigration.Apply(dir, dir, config, moveFiles: false, out var error);

        Assert.NotNull(error);
        Assert.False(result.Ok);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Apply_MissingAndEmptyFolders_DoNotThrow()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        var config = new AppConfig
        {
            InDir = temp.Combine("does-not-exist-in"),
            OutDir = temp.Combine("does-not-exist-out"),
            ProcessedDir = temp.Combine("does-not-exist-processed"),
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: true, out var error);

        Assert.Null(error);
        Assert.Equal(0, result.Total);
        Assert.True(Directory.Exists(Path.Combine(target, "In")));
        Assert.True(Directory.Exists(Path.Combine(target, "Out")));
        Assert.True(Directory.Exists(Path.Combine(target, "Processed")));
    }

    [Fact]
    public void Apply_ProcessedSubfolders_AreNotCopiedButWarn()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("portable");
        var processedDir = temp.Combine("old-processed");
        var nested = Path.Combine(processedDir, "2025-11");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "old.csv"), "old");

        var config = new AppConfig
        {
            InDir = temp.Combine("missing-in"),
            OutDir = temp.Combine("missing-out"),
            ProcessedDir = processedDir,
        };

        var result = PortableMigration.Apply(source, target, config, moveFiles: false, out var error);

        Assert.Null(error);
        Assert.False(Directory.Exists(Path.Combine(target, "Processed", "2025-11")));
        Assert.Contains(result.Warnings, w => w.Contains("подпапки", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Apply_ConfigWriteFailure_LeavesSourceFoldersAndConfigUntouched()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        Directory.CreateDirectory(source);
        var inDir = temp.Combine("old-in");
        var outDir = temp.Combine("old-out");
        var processedDir = temp.Combine("old-processed");
        Directory.CreateDirectory(inDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(processedDir);
        File.WriteAllText(Path.Combine(inDir, "task_a.csv"), "task");
        File.WriteAllText(Path.Combine(outDir, "result.csv"), "result");
        File.WriteAllText(Path.Combine(processedDir, "result_1.csv"), "old");

        var store = new ConfigStore(Path.Combine(source, "config.json"), source);
        store.Load();
        store.Update(c =>
        {
            c.InDir = inDir;
            c.OutDir = outDir;
            c.ProcessedDir = processedDir;
        });
        var sourceConfigBefore = File.ReadAllText(store.ConfigPath);

        var target = temp.Combine("portable");
        var result = PortableMigration.ApplyCore(
            source, target, store.Current, moveFiles: true,
            (_, _) => "тестовый сбой записи config.json", out var error);

        Assert.NotNull(error);
        Assert.Contains("тестовый сбой записи config.json", error);
        Assert.False(result.Ok);
        Assert.Equal(0, result.Total);

        // The config write runs first, so nothing was moved out of the old folders.
        Assert.Equal("task", File.ReadAllText(Path.Combine(inDir, "task_a.csv")));
        Assert.Equal("result", File.ReadAllText(Path.Combine(outDir, "result.csv")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(processedDir, "result_1.csv")));

        Assert.Empty(Directory.GetFiles(Path.Combine(target, "In")));
        Assert.Empty(Directory.GetFiles(Path.Combine(target, "Out")));
        Assert.Empty(Directory.GetFiles(Path.Combine(target, "Processed")));

        // The source config still points at the old folders, byte for byte.
        Assert.Equal(sourceConfigBefore, File.ReadAllText(store.ConfigPath));
        var reloaded = new ConfigStore(store.ConfigPath, source).Load();
        Assert.Equal(inDir, reloaded.InDir);
        Assert.Equal(outDir, reloaded.OutDir);
        Assert.Equal(processedDir, reloaded.ProcessedDir);
    }

    [Fact]
    public void WriteTargetConfig_UnwritableConfig_ReturnsErrorInsteadOfAssumingSuccess()
    {
        using var temp = new TempDir();
        var target = temp.Combine("portable");
        var plan = PortableMigration.Plan(target);
        Directory.CreateDirectory(plan.InDir);
        Directory.CreateDirectory(plan.OutDir);
        Directory.CreateDirectory(plan.ProcessedDir);

        var oldIn = temp.Combine("old-in");
        var oldOut = temp.Combine("old-out");
        var oldProcessed = temp.Combine("old-processed");
        Directory.CreateDirectory(oldIn);
        Directory.CreateDirectory(oldOut);
        Directory.CreateDirectory(oldProcessed);

        var store = new ConfigStore(Path.Combine(plan.TargetDir, "config.json"), plan.TargetDir);
        store.Load();
        store.Update(c =>
        {
            c.InDir = oldIn;
            c.OutDir = oldOut;
            c.ProcessedDir = oldProcessed;
        });

        File.SetAttributes(store.ConfigPath, FileAttributes.ReadOnly);
        try
        {
            var error = PortableMigration.WriteTargetConfig(plan, new List<string>());

            Assert.NotNull(error);
            Assert.Contains("config.json", error);
            // The old values are what the file still contains: the check must not pass.
            var saved = new ConfigStore(store.ConfigPath, plan.TargetDir).Load();
            Assert.Equal(oldIn, saved.InDir);
        }
        finally
        {
            File.SetAttributes(store.ConfigPath, FileAttributes.Normal);
        }
    }
}
