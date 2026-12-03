using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class CliOptionsTests
{
    [Fact]
    public void SendTask_CollectsEverySelectedFile()
    {
        var cli = CliOptions.Parse(new[] { "--send-task", "a.csv", "b.json" });

        Assert.Equal(new[] { "a.csv", "b.json" }, cli.TaskFiles);
        Assert.Null(cli.Error);
    }

    [Fact]
    public void SendTask_AcceptsTheEqualsForm()
    {
        var cli = CliOptions.Parse(new[] { @"--send-task=C:\tasks\a.csv" });

        Assert.Single(cli.TaskFiles);
        Assert.Equal(@"C:\tasks\a.csv", cli.TaskFiles[0]);
        Assert.Null(cli.Error);
    }

    [Fact]
    public void SendTask_RequiresAFile()
    {
        var cli = CliOptions.Parse(new[] { "--send-task" });

        Assert.Empty(cli.TaskFiles);
        Assert.NotNull(cli.Error);
    }

    [Fact]
    public void SendTask_DoesNotSwallowTheNextFlag()
    {
        var cli = CliOptions.Parse(new[] { "--send-task", "a.csv", "--minimized" });

        Assert.Single(cli.TaskFiles);
        Assert.True(cli.Minimized);
    }

    [Fact]
    public void PrintScanSettings_ReadsThePath()
    {
        var cli = CliOptions.Parse(new[] { "--print-scan-settings", @"C:\temp\settings.json" });

        Assert.True(cli.PrintScanSettings);
        Assert.Equal(@"C:\temp\settings.json", cli.PrintScanSettingsPath);
        Assert.Null(cli.Error);
    }

    [Fact]
    public void PrintScanSettings_AcceptsTheEqualsForm()
    {
        var cli = CliOptions.Parse(new[] { @"--print-scan-settings=C:\temp\settings.json" });

        Assert.True(cli.PrintScanSettings);
        Assert.Equal(@"C:\temp\settings.json", cli.PrintScanSettingsPath);
        Assert.Null(cli.Error);
    }

    [Fact]
    public void PrintScanSettings_MissingPathIsNotAGenericParseError()
    {
        // The command reports its own error to stderr (exit 2, no MessageBox).
        var cli = CliOptions.Parse(new[] { "--print-scan-settings" });

        Assert.True(cli.PrintScanSettings);
        Assert.Null(cli.PrintScanSettingsPath);
        Assert.Null(cli.Error);
    }
}
