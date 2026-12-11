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

    [Fact]
    public void ServiceFlags_AreNotUnknownArguments()
    {
        var service = CliOptions.Parse(new[] { "--service", "--config", @"C:\ProgramData\ZnakScanBridge\config.json" });

        Assert.True(service.Service);
        Assert.Equal(@"C:\ProgramData\ZnakScanBridge\config.json", service.ConfigPath);
        Assert.Null(service.Error);

        var install = CliOptions.Parse(new[] { "--install-service", "--config", @"C:\ProgramData\ZnakScanBridge\config.json" });
        Assert.True(install.InstallService);
        Assert.Null(install.Error);

        var uninstall = CliOptions.Parse(new[] { "--uninstall-service" });
        Assert.True(uninstall.UninstallService);
        Assert.Null(uninstall.Error);
    }

    [Fact]
    public void ServiceCommandLine_IsDetectedBeforeCliParsing()
    {
        Assert.True(ServiceCommandLine.IsServiceRequested(new[] { "--service" }));
        Assert.True(ServiceCommandLine.IsServiceRequested(new[] { "--SERVICE", "--config", "x" }));
        Assert.False(ServiceCommandLine.IsServiceRequested(new[] { "--headless" }));
    }

    [Fact]
    public void ServiceCommandLine_ReadsConfigPath_AndDefaultsToProgramData()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ZnakScanBridge", "config.json");

        Assert.True(ServiceCommandLine.TryParse(new[] { "--service" }, out var fallback, out var error), error);
        Assert.Equal(expected, fallback);

        Assert.True(ServiceCommandLine.TryParse(
            new[] { "--service", "--config", @"C:\ProgramData\ZnakScanBridge\config.json" },
            out var explicitPath, out error), error);
        Assert.Equal(Path.GetFullPath(@"C:\ProgramData\ZnakScanBridge\config.json"), explicitPath);

        Assert.True(ServiceCommandLine.TryParse(
            new[] { "--service", @"--config=C:\Temp\svc\config.json" },
            out var equalsForm, out error), error);
        Assert.Equal(Path.GetFullPath(@"C:\Temp\svc\config.json"), equalsForm);
    }

    [Fact]
    public void ServiceCommandLine_RequiresServiceAndConfigValue()
    {
        Assert.False(ServiceCommandLine.TryParse(new[] { "--config", "x" }, out _, out var noService));
        Assert.False(string.IsNullOrWhiteSpace(noService));

        Assert.False(ServiceCommandLine.TryParse(new[] { "--service", "--config" }, out _, out var noValue));
        Assert.False(string.IsNullOrWhiteSpace(noValue));
    }

    [Fact]
    public void ElevationRefusal_ExplainsWhyAndWhatToDo()
    {
        var text = ServiceInstaller.BuildElevationRequiredMessage("--install-service");

        Assert.Contains("--install-service", text);
        Assert.Contains("администратора", text);
        Assert.Contains("UAC", text);
        Assert.Contains("Ничего не изменено", text);
    }
}
