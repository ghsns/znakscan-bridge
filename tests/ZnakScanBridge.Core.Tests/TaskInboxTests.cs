using ZnakScanBridge.Core;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class TaskInboxTests
{
    private static string WriteSource(TempDir temp, string name, string text)
    {
        var path = temp.Combine(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void AddsTaskPrefixAndKeepsExtension()
    {
        using var temp = new TempDir();
        var src = WriteSource(temp, "orders 2026.csv", "code;name\n0104600000000015;Тест\n");
        var inbox = temp.Combine("In");

        var result = TaskInbox.Send(src, inbox);

        Assert.Equal(TaskInboxStatus.Added, result.Status);
        Assert.NotNull(result.Path);
        Assert.Equal("task_orders_2026.csv", System.IO.Path.GetFileName(result.Path));
        Assert.True(File.Exists(result.Path));
        Assert.Equal(File.ReadAllText(src), File.ReadAllText(result.Path!));
    }

    [Fact]
    public void AcceptsJson()
    {
        using var temp = new TempDir();
        var src = WriteSource(temp, "orders list.json", "[{\"code\":\"0104600000000015\"}]");
        var inbox = temp.Combine("In");

        var result = TaskInbox.Send(src, inbox);

        Assert.Equal(TaskInboxStatus.Added, result.Status);
        Assert.Equal("task_orders_list.json", System.IO.Path.GetFileName(result.Path));
    }

    [Fact]
    public void RejectsUnsupportedExtension()
    {
        using var temp = new TempDir();
        var src = WriteSource(temp, "photo.png", "not a task");

        var result = TaskInbox.Send(src, temp.Combine("In"));

        Assert.Equal(TaskInboxStatus.Rejected, result.Status);
        Assert.Contains(".csv", result.Message);
    }

    [Fact]
    public void RejectsMissingFile()
    {
        using var temp = new TempDir();

        var result = TaskInbox.Send(temp.Combine("nope.csv"), temp.Combine("In"));

        Assert.Equal(TaskInboxStatus.Rejected, result.Status);
        Assert.Contains("не найден", result.Message);
    }

    [Fact]
    public void SameFileTwiceIsNotDuplicated()
    {
        using var temp = new TempDir();
        var src = WriteSource(temp, "a.csv", "code;name\n1;x\n");
        var inbox = temp.Combine("In");

        var first = TaskInbox.Send(src, inbox);
        var second = TaskInbox.Send(src, inbox);

        Assert.Equal(TaskInboxStatus.Added, first.Status);
        Assert.Equal(TaskInboxStatus.AlreadyQueued, second.Status);
        Assert.Single(Directory.GetFiles(inbox, "task_*"));
    }

    [Fact]
    public void DifferentContentGetsAUniqueName()
    {
        using var temp = new TempDir();
        var inbox = temp.Combine("In");

        var first = TaskInbox.Send(WriteSource(temp, "a.csv", "code;name\n1;x\n"), inbox);
        var second = TaskInbox.Send(WriteSource(temp, "a.csv", "code;name\n2;y\n"), inbox);

        Assert.Equal(TaskInboxStatus.Added, first.Status);
        Assert.Equal(TaskInboxStatus.Added, second.Status);
        Assert.Equal("task_a.csv", System.IO.Path.GetFileName(first.Path));
        Assert.Equal("task_a-2.csv", System.IO.Path.GetFileName(second.Path));
    }

    [Fact]
    public void KeepsScenarioPrefixName()
    {
        using var temp = new TempDir();
        var src = WriteSource(temp, "accept_2026.csv", "code;name\n1;x\n");

        var result = TaskInbox.Send(src, temp.Combine("In"));

        Assert.Equal(TaskInboxStatus.Added, result.Status);
        Assert.Equal("accept_2026.csv", System.IO.Path.GetFileName(result.Path));
    }

    [Fact]
    public void KeepsAnExistingTaskName()
    {
        using var temp = new TempDir();
        var src = WriteSource(temp, "task_20261130_001.csv", "code;name\n1;x\n");

        var result = TaskInbox.Send(src, temp.Combine("In"));

        Assert.Equal(TaskInboxStatus.Added, result.Status);
        Assert.Equal("task_20261130_001.csv", System.IO.Path.GetFileName(result.Path));
    }

    [Fact]
    public void KeepsExistingTaskWhenTheNewFileIsDifferent()
    {
        using var temp = new TempDir();
        var inbox = temp.Combine("In");
        Directory.CreateDirectory(inbox);
        File.WriteAllText(System.IO.Path.Combine(inbox, "task_a.csv"), "old");

        var result = TaskInbox.Send(WriteSource(temp, "a.csv", "new"), inbox);

        Assert.Equal(TaskInboxStatus.Added, result.Status);
        Assert.Equal("old", File.ReadAllText(System.IO.Path.Combine(inbox, "task_a.csv")));
        Assert.Equal("new", File.ReadAllText(result.Path!));
    }

    [Fact]
    public void LeavesNoPartFileBehind()
    {
        using var temp = new TempDir();
        var src = WriteSource(temp, "a.csv", "code;name\n1;x\n");
        var inbox = temp.Combine("In");

        TaskInbox.Send(src, inbox);

        Assert.Empty(Directory.GetFiles(inbox, "*.part"));
    }
}
