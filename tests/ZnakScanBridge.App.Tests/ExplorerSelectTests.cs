using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class ExplorerSelectTests
{
    [Fact]
    public void BuildArguments_UsesSelectAndQuotesPath()
    {
        Assert.Equal("/select,\"C:\\Out\\result 1.csv\"",
            ExplorerSelect.BuildArguments("C:\\Out\\result 1.csv"));
    }

    [Fact]
    public void ExistingFile_IsSelectedInItsFolder()
    {
        using var temp = new TempFolder();
        var file = temp.File("result.csv");
        File.WriteAllText(file, "ok");

        var target = ExplorerSelect.ResolveTarget(file, temp.Processed);

        Assert.True(target.Select);
        Assert.Equal(Path.GetFullPath(file), target.File);
        Assert.Equal(temp.Path, target.Folder);
    }

    [Fact]
    public void FileMovedToProcessed_IsSelectedThere()
    {
        using var temp = new TempFolder();
        var original = temp.File("task001.csv");
        var processed = Path.Combine(temp.Processed, "task001.csv");
        File.WriteAllText(processed, "done");

        var target = ExplorerSelect.ResolveTarget(original, temp.Processed);

        Assert.True(target.Select);
        Assert.Equal(Path.GetFullPath(processed), target.File);
        Assert.Equal(Path.GetFullPath(temp.Processed), target.Folder);
    }

    [Fact]
    public void RenamedProcessedCopy_IsFound()
    {
        using var temp = new TempFolder();
        var original = temp.File("task001.csv");
        var processed = Path.Combine(temp.Processed, "task001-2.csv");
        File.WriteAllText(processed, "done");

        var target = ExplorerSelect.ResolveTarget(original, temp.Processed);

        Assert.True(target.Select);
        Assert.Equal(Path.GetFullPath(processed), target.File);
    }

    [Fact]
    public void MissingFile_FallsBackToFolderWithoutSelection()
    {
        using var temp = new TempFolder();
        var original = temp.File("deleted.csv");

        var target = ExplorerSelect.ResolveTarget(original, temp.Processed);

        Assert.False(target.Select);
        Assert.Null(target.File);
        Assert.Equal(temp.Path, target.Folder);
    }

    [Fact]
    public void FolderTarget_OpensFolder()
    {
        using var temp = new TempFolder();
        var target = ExplorerSelect.ResolveTarget(temp.Path, temp.Processed);

        Assert.False(target.Select);
        Assert.Null(target.File);
        Assert.Equal(temp.Path, target.Folder);
    }

    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "znakscan-explorer-tests", Guid.NewGuid().ToString("N")[..10]);
            Processed = System.IO.Path.Combine(Path, "Processed");
            Directory.CreateDirectory(Path);
            Directory.CreateDirectory(Processed);
        }

        public string Path { get; }
        public string Processed { get; }

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* test cleanup */ }
        }
    }
}
