using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class FileNamesTests
{
    [Theory]
    [InlineData("task1.csv", true)]
    [InlineData("TASK_2026.JSON", true)]
    [InlineData("task-backup.csv", true)]
    [InlineData("task_УПД-1.csv", true)]
    [InlineData("collect_1.csv", true)]
    [InlineData("collect_2.txt", true)]
    [InlineData("collect_3.json", true)]
    [InlineData("accept_001.csv", true)]
    [InlineData("ACCEPT_1.json", true)]
    [InlineData("приемка_1.csv", true)]
    [InlineData("ПРИЁМКА_2.csv", true)]
    [InlineData("приёмка_3.json", true)]
    [InlineData("ship_01.json", true)]
    [InlineData("отгрузка_5.csv", true)]
    [InlineData("invent_7.csv", true)]
    [InlineData("инвентаризация_8.json", true)]
    [InlineData("returns_2.json", true)]
    [InlineData("возвраты_9.csv", true)]
    [InlineData("pick_10.csv", true)]
    [InlineData("PICK_11.json", true)]
    [InlineData("other.csv", false)]
    [InlineData("УПД-123.csv", false)]
    [InlineData("result.csv", false)]
    [InlineData("random name.csv", false)]
    [InlineData("task1.txt", false)]
    [InlineData("readme.txt", false)]
    [InlineData("~$task1.csv", false)]
    [InlineData("~lock.csv", false)]
    [InlineData(".task1.csv", false)]
    [InlineData(".hidden.csv", false)]
    [InlineData("x.part", false)]
    [InlineData("x.csv.part", false)]
    [InlineData("x.tmp", false)]
    [InlineData("thumbs.db", false)]
    [InlineData("desktop.ini", false)]
    [InlineData("notes", false)]
    [InlineData("sub/task1.csv", false)]
    [InlineData("task", false)]
    public void IsTaskFile(string name, bool expected)
    {
        Assert.Equal(expected, FileNames.IsTaskFile(name));
    }

    [Fact]
    public void SafeStem_KeepsCyrillicAndRemovesUnsafe()
    {
        Assert.Equal("task_001_заказ", FileNames.SafeStem("task 001/заказ"));
        Assert.Equal("task", FileNames.SafeStem("///"));
        Assert.True(FileNames.SafeStem(new string('a', 200)).Length <= 64);
    }

    [Fact]
    public void BuildResultBaseName_HasTimestamp()
    {
        var at = new DateTimeOffset(2026, 11, 28, 15, 4, 5, TimeSpan.FromHours(3));
        var name = FileNames.BuildResultBaseName("task001.csv", at);
        Assert.Matches(@"^result_task001_\d{8}-\d{6}$", name);
    }

    [Theory]
    [InlineData("result_task001_20261128-150405.csv", "task001")]
    [InlineData("result_task-1_20261128-150405-2.json", "task-1")]
    [InlineData("result_заказ_20261128-150405.csv", "заказ")]
    public void TryParseResultName(string fileName, string expected)
    {
        Assert.True(FileNames.TryParseResultName(fileName, out var stem));
        Assert.Equal(expected, stem);
    }

    [Theory]
    [InlineData("result_20261128-150405.csv")]
    [InlineData("other_task001_20261128-150405.csv")]
    [InlineData("result_task001.csv")]
    public void TryParseResultName_RejectsBadNames(string fileName)
    {
        Assert.False(FileNames.TryParseResultName(fileName, out _));
    }

    [Fact]
    public void ExtensionFor_UsesFileNameThenContentType()
    {
        Assert.Equal(".json", FileNames.ExtensionFor("a.json", "text/csv"));
        Assert.Equal(".csv", FileNames.ExtensionFor("a.csv", "application/json"));
        Assert.Equal(".json", FileNames.ExtensionFor("a.txt", "application/json"));
        Assert.Equal(".csv", FileNames.ExtensionFor(null, null));
    }

    [Fact]
    public void UniquePath_AvoidsCollisions()
    {
        using var temp = new TempDir();
        var first = temp.Combine("x.csv");
        File.WriteAllText(first, "1");
        var second = FileNames.UniquePath(temp.Path, "x.csv");
        Assert.Equal(temp.Combine("x-2.csv"), second);
    }

    [Theory]
    [InlineData("../evil.csv", "evil.csv")]
    [InlineData("..\\evil.png", "evil.png")]
    [InlineData("sub/../../photo 1.png", "photo_1.png")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..", "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("a:b*c?.csv", "a_b_c_.csv")]
    [InlineData("заказ-42.pdf", "заказ-42.pdf")]
    public void SanitizeUploadName_RemovesPathsAndUnsafeChars(string raw, string expected)
    {
        Assert.Equal(expected, FileNames.SanitizeUploadName(raw));
    }

    [Fact]
    public void SanitizeUploadName_LimitsLengthAndKeepsExtension()
    {
        var name = new string('a', 200) + ".png";
        var safe = FileNames.SanitizeUploadName(name);

        Assert.True(safe.Length <= 80);
        Assert.EndsWith(".png", safe);
    }

    [Fact]
    public void IsTempName_DetectsOfficeAndPartialFiles()
    {
        Assert.True(FileNames.IsTempName("~$task1.csv"));
        Assert.True(FileNames.IsTempName("task1.csv.tmp"));
        Assert.True(FileNames.IsTempName("download.crdownload"));
        Assert.True(FileNames.IsTempName(".tmp-abc.csv"));
        Assert.False(FileNames.IsTempName("task1.csv"));
    }
}
