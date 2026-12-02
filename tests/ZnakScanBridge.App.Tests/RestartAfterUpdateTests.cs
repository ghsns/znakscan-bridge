using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class RestartAfterUpdateTests
{
    [Fact]
    public void Script_WaitsForPidStartsExeAndDeletesItself()
    {
        var exe = @"C:\ZnakScan\Bridge\ZnakScanBridge.exe";
        var script = SafeProcessLauncher.BuildRestartScript(
            exe, "--config \"C:\\Data\\config.json\"", 4242, TimeSpan.FromSeconds(120));

        Assert.Contains("PID eq %WAIT_PID%", script);
        Assert.Contains("set \"WAIT_PID=4242\"", script);
        Assert.Contains("tasklist", script);
        Assert.Contains("find \"%WAIT_PID%\"", script);
        Assert.Contains("start \"\" \"" + exe + "\" --config \"C:\\Data\\config.json\"", script);
        Assert.Contains("del /f /q \"%~f0\"", script);
        Assert.Contains("if %__waited% GEQ 120 goto launch", script);
        // No console window is created by the script itself.
        Assert.DoesNotContain("start \"\" cmd", script);
    }

    [Fact]
    public void Script_QuotesExePathWithSpaces()
    {
        var exe = @"C:\Program Files\Znak Scan\ZnakScanBridge.exe";
        var script = SafeProcessLauncher.BuildRestartScript(exe, null, 7, TimeSpan.FromSeconds(10));

        Assert.Contains("start \"\" \"" + exe + "\"", script);
        Assert.Contains("set \"WAIT_PID=7\"", script);
    }

    [Fact]
    public void Script_TimeoutIsRoundedUpToSeconds()
    {
        Assert.Contains("GEQ 1 goto launch",
            SafeProcessLauncher.BuildRestartScript("C:\\a\\b.exe", null, 1, TimeSpan.FromMilliseconds(200)));
        Assert.Contains("GEQ 30 goto launch",
            SafeProcessLauncher.BuildRestartScript("C:\\a\\b.exe", null, 1, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Script_ArgumentsWithoutValueSpawnNoTrailingJunk()
    {
        var script = SafeProcessLauncher.BuildRestartScript(@"C:\a\b.exe", "  ", 5, TimeSpan.FromSeconds(5));

        Assert.Contains("start \"\" \"C:\\a\\b.exe\"\r\n", script);
    }

    [Fact]
    public void Script_EscapesPercentSignsForTheBatchParser()
    {
        // cmd.exe expands %VAR% inside quoted batch text; doubling keeps the literal path.
        var script = SafeProcessLauncher.BuildRestartScript(
            @"C:\a\b.exe", "--data-dir \"%USERPROFILE%\\ZnakScan\"", 1, TimeSpan.FromSeconds(5));

        Assert.Contains("%%USERPROFILE%%", script);
        Assert.DoesNotContain("--data-dir \"%USERPROFILE%", script);
    }

    [Fact]
    public void AfterExit_MissingExe_ReturnsFalseWithoutThrowing()
    {
        var missing = Path.Combine(Path.GetTempPath(),
            "znakscan-missing-" + Guid.NewGuid().ToString("N") + ".exe");

        var started = SafeProcessLauncher.TryStartAfterExit(
            missing, null, null, Environment.ProcessId, TimeSpan.FromSeconds(1), out var error);

        Assert.False(started);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void AfterExit_InvalidPid_ReturnsFalse()
    {
        var started = SafeProcessLauncher.TryStartAfterExit(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), null, null, 0,
            TimeSpan.FromSeconds(1), out var error);

        Assert.False(started);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}

public sealed class ErrorDiagnosticsTests
{
    private sealed class SilentException : Exception
    {
        public override string Message => "";
    }

    [Fact]
    public void DescribeError_EmptyMessageShowsTypeAndStack()
    {
        SilentException? caught = null;
        try
        {
            throw new SilentException();
        }
        catch (SilentException ex)
        {
            caught = ex;
        }

        var text = Program.DescribeError(caught);

        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Contains("SilentException", text);
        Assert.Contains("at ", text);
    }

    [Fact]
    public void DescribeError_NonEmptyMessageIsShownAsIs()
    {
        Assert.Equal("Не хватает прав", Program.DescribeError(new UnauthorizedAccessException("Не хватает прав")));
        Assert.Equal("неизвестная ошибка", Program.DescribeError(null));
    }

    [Fact]
    public void CrashRecord_ContainsTimestampPidVersionAndOs()
    {
        var stamp = new DateTimeOffset(2026, 12, 2, 15, 30, 0, TimeSpan.FromHours(3));
        var record = Program.BuildCrashRecord(new InvalidOperationException("boom"), stamp);

        Assert.Contains("time: 2026-12-02T15:30:00", record);
        Assert.Contains("pid: " + Environment.ProcessId, record);
        Assert.Contains("version: " + AppInfo.Version, record);
        Assert.Contains("os: ", record);
        Assert.Contains("System.InvalidOperationException: boom", record);
    }

    [Fact]
    public void LogDirectory_IsUnderAppData()
    {
        Assert.EndsWith(Path.Combine("ZnakScanBridge", "logs"), Program.LogDirectory);
        Assert.StartsWith(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Program.LogDirectory);
    }
}
