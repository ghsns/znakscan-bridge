using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class ProcessedArchiveTests
{
    [Fact]
    public void Cleanup_RemovesOnlyFilesOlderThanCutoff()
    {
        using var temp = new TempDir();
        var oldFile = temp.Combine("old.csv");
        var freshFile = temp.Combine("fresh.csv");
        File.WriteAllText(oldFile, "old");
        File.WriteAllText(freshFile, "fresh");

        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(oldFile, now.AddDays(-40).UtcDateTime);
        File.SetLastWriteTimeUtc(freshFile, now.AddDays(-1).UtcDateTime);

        var removed = ProcessedArchive.Cleanup(temp.Path, now.AddDays(-30));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(freshFile));
        Assert.Equal(1, ProcessedArchive.CountFiles(temp.Path));
    }

    [Fact]
    public void Clear_RemovesEveryArchivedFile()
    {
        using var temp = new TempDir();
        File.WriteAllText(temp.Combine("a.csv"), "a");
        File.WriteAllText(temp.Combine("b.csv"), "b");
        Directory.CreateDirectory(temp.Combine("sub"));

        Assert.Equal(2, ProcessedArchive.CountFiles(temp.Path));
        Assert.Equal(2, ProcessedArchive.Clear(temp.Path));
        Assert.Equal(0, ProcessedArchive.CountFiles(temp.Path));

        // Directories are never deleted by the archive helper.
        Assert.True(Directory.Exists(temp.Combine("sub")));
    }

    [Fact]
    public void MissingOrEmptyDirectory_IsIgnored()
    {
        using var temp = new TempDir();
        var missing = temp.Combine("missing");
        Assert.Equal(0, ProcessedArchive.CountFiles(missing));
        Assert.Equal(0, ProcessedArchive.Cleanup(missing, DateTimeOffset.UtcNow));
        Assert.Equal(0, ProcessedArchive.Clear(missing));
        Assert.Equal(0, ProcessedArchive.CountFiles(""));
    }
}
