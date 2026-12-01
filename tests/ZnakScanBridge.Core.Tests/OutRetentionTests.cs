using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class OutRetentionTests
{
    private static string Write(string dir, string name, DateTimeOffset modified)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "old");
        File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
        return path;
    }

    [Fact]
    public void OldFilesAreDeleted_FreshFilesAreKept()
    {
        using var temp = new TempDir();
        var now = DateTimeOffset.UtcNow;
        var old = Write(temp.Path, "result_task_20260101-120000.csv", now.AddDays(-40));
        var fresh = Write(temp.Path, "result_task_20261201-120000.csv", now.AddHours(-2));

        var removed = OutRetention.Cleanup(temp.Path, 30, now);

        Assert.Equal(1, removed);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void ZeroRetentionKeepsEverything()
    {
        using var temp = new TempDir();
        var now = DateTimeOffset.UtcNow;
        var old = Write(temp.Path, "result_old.csv", now.AddDays(-400));

        Assert.Equal(0, OutRetention.Cleanup(temp.Path, 0, now));
        Assert.True(File.Exists(old));
    }

    [Fact]
    public void ResultCsvAndReport_YoungerThanADay_AreProtected()
    {
        using var temp = new TempDir();
        var now = DateTimeOffset.UtcNow;
        // Retention window is a day, but these names are 1С-facing: keep them while fresh.
        var result = Write(temp.Path, "result.csv", now.AddHours(-23));
        var report = Write(temp.Path, "report.txt", now.AddMinutes(-10));
        var stale = Write(temp.Path, "upload_old.csv", now.AddHours(-25));

        var removed = OutRetention.Cleanup(temp.Path, 1, now);

        Assert.Equal(1, removed);
        Assert.True(File.Exists(result));
        Assert.True(File.Exists(report));
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void AbandonedTempFilesAreRemoved()
    {
        using var temp = new TempDir();
        var now = DateTimeOffset.UtcNow;
        var temp1 = Write(temp.Path, ".tmp-abc.csv", now.AddDays(-2));
        var temp2 = Write(temp.Path, "task.csv.part", now.AddDays(-2));
        var freshTemp = Write(temp.Path, ".tmp-fresh.csv", now.AddMinutes(-5));

        var removed = OutRetention.Cleanup(temp.Path, 30, now);

        Assert.Equal(2, removed);
        Assert.False(File.Exists(temp1));
        Assert.False(File.Exists(temp2));
        Assert.True(File.Exists(freshTemp));
    }

    [Fact]
    public void MissingFolderIsIgnored()
    {
        Assert.Equal(0, OutRetention.Cleanup(Path.Combine(Path.GetTempPath(), "znakscan-missing-" + Guid.NewGuid()), 30,
            DateTimeOffset.UtcNow));
    }
}
