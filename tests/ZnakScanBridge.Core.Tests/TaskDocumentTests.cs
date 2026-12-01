using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class TaskDocumentTests
{
    [Theory]
    [InlineData("task_doc42_20261201-120000.csv", "doc42")]
    [InlineData("task_doc42_20261201_120000.csv", "doc42")]
    [InlineData("task_УТ-00123_20261201-120000.csv", "УТ-00123")]
    [InlineData("task_0001-000123_20261201-120000-2.csv", "0001-000123")]
    public void DocumentIsReadFromFileName(string fileName, string expected)
    {
        Assert.Equal(expected, TaskDocument.FromFileName(fileName));
    }

    [Theory]
    [InlineData("task.csv")]
    [InlineData("task001.csv")]
    [InlineData("task_20261201-120000.csv")]
    [InlineData("other_doc_20261201-120000.csv")]
    public void LegacyNamesHaveNoDocument(string fileName)
    {
        Assert.Null(TaskDocument.FromFileName(fileName));
    }

    [Fact]
    public void DocumentIsReadFromCsvColumn()
    {
        using var temp = new TempDir();
        var path = temp.Combine("task.csv");
        File.WriteAllText(path,
            "\uFEFFdoc;code;name;qty;line;units\n" +
            "УТ-000321;DEMO-SER-001;Демо;1;1;1\n",
            new UTF8Encoding(false));

        Assert.Equal("УТ-000321", TaskDocument.ReadFromTaskFile(path));
    }

    [Fact]
    public void DocumentAliasesAreRecognized()
    {
        Assert.Equal(0, TaskDocument.FindColumn("doc;code;qty"));
        Assert.Equal(1, TaskDocument.FindColumn("code;document;qty"));
        Assert.Equal(2, TaskDocument.FindColumn("code;qty;Номер документа"));
        Assert.Equal(-1, TaskDocument.FindColumn("code;qty;line;units"));
    }

    [Fact]
    public void TaskWithoutDocColumn_HasNoDocument()
    {
        using var temp = new TempDir();
        var path = temp.Combine("task.csv");
        File.WriteAllText(path, "code;name;qty;line;units\n0104;Демо;1;1;1\n", new UTF8Encoding(false));

        Assert.Null(TaskDocument.ReadFromTaskFile(path));
    }

    [Fact]
    public void HeaderGetsTaskNameAndDocument()
    {
        var data = Encoding.UTF8.GetBytes(
            "# task;task.csv\n" +
            "# required;1\n" +
            "code;name;qty\n" +
            "0104;Демо;1\n");

        var result = ResultContract.ApplyHeader(data, "task_doc42_20261201-120000.csv", "doc42", ".csv");
        var text = Encoding.UTF8.GetString(result);

        var lines = text.Split('\n');
        Assert.Equal("# task;task_doc42_20261201-120000.csv", lines[0].TrimEnd('\r'));
        Assert.Equal("# doc;doc42", lines[1].TrimEnd('\r'));
        Assert.Equal("# required;1", lines[2].TrimEnd('\r'));
        Assert.Equal("code;name;qty", lines[3].TrimEnd('\r'));
        Assert.Equal("0104;Демо;1", lines[4].TrimEnd('\r'));
    }

    [Fact]
    public void HeaderKeepsBomAndCrlf()
    {
        var body = "# task;task.csv\r\ncode;name\r\n0104;Демо\r\n";
        var data = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(body)).ToArray();

        var result = ResultContract.ApplyHeader(data, "task_doc7_20261201-090000.csv", "doc7", ".csv");

        Assert.Equal(0xEF, result[0]);
        Assert.Equal(0xBB, result[1]);
        Assert.Equal(0xBF, result[2]);
        var text = Encoding.UTF8.GetString(result[3..]);
        Assert.Contains("# task;task_doc7_20261201-090000.csv\r\n# doc;doc7\r\n", text);
        Assert.EndsWith("0104;Демо\r\n", text);
    }

    [Fact]
    public void HeaderIsNotDuplicated()
    {
        var data = Encoding.UTF8.GetBytes("# task;task_a.csv\n# doc;a\ncode\n1\n");

        var once = ResultContract.ApplyHeader(data, "task_a.csv", "a", ".csv");
        var twice = ResultContract.ApplyHeader(once, "task_a.csv", "a", ".csv");

        Assert.Equal(once, twice);
        Assert.Single(Encoding.UTF8.GetString(twice).Split('\n'), l => l.StartsWith("# doc;"));
    }

    [Fact]
    public void JsonResultIsUntouched()
    {
        var data = Encoding.UTF8.GetBytes("{\"tasks\":[]}");

        Assert.Same(data, ResultContract.ApplyHeader(data, "task_doc1_20261201-120000.json", "doc1", ".json"));
    }

    [Fact]
    public void DocIsReadBackFromResult()
    {
        using var temp = new TempDir();
        var path = temp.Combine("result.csv");
        File.WriteAllText(path, "# task;task.csv\n# doc;УТ-42\ncode;name\n1;2\n", new UTF8Encoding(false));

        Assert.Equal("УТ-42", ResultContract.ReadDocFromResult(path));
    }
}
