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
    public void AfterExit_InvalidPid_ReturnsFalseAndCreatesNoHelperScript()
    {
        var pattern = SafeProcessLauncher.RestartScriptPrefix + "*.cmd";
        var before = Directory.GetFiles(Path.GetTempPath(), pattern).Length;

        var started = SafeProcessLauncher.TryStartAfterExit(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), null, null, 0,
            TimeSpan.FromSeconds(1), out var error);

        Assert.False(started);
        Assert.False(string.IsNullOrWhiteSpace(error));
        // The helper is only written once the PID/arguments are valid.
        Assert.Equal(before, Directory.GetFiles(Path.GetTempPath(), pattern).Length);

        var fallback = SafeProcessLauncher.TryStartAfterExitFallback(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), null, null, 0,
            TimeSpan.FromSeconds(1), out var fallbackError);

        Assert.False(fallback);
        Assert.False(string.IsNullOrWhiteSpace(fallbackError));
        Assert.Equal(before, Directory.GetFiles(Path.GetTempPath(), pattern).Length);
    }

    [Fact]
    public void Schedule_BothHelpersFail_DoesNotStartExeAndExplainsManualStart()
    {
        var exe = @"C:\ZnakScan\Bridge\ZnakScanBridge.exe";
        var calls = new List<int>();

        var result = UpdateRestart.Schedule(
            exe, "--data-dir \"C:\\Data\"", @"C:\ZnakScan\Bridge", 4242,
            TimeSpan.FromSeconds(120), afterUpdate: true,
            primary: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                calls.Add(pid);
                error = "ComSpec не найден";
                return false;
            },
            fallback: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                calls.Add(pid);
                error = "ShellExecuteW(open .cmd): 5";
                return false;
            });

        // No launcher was called with "start now": every attempt waits for our PID.
        Assert.Equal(new[] { 4242, 4242 }, calls);
        Assert.False(result.Started);
        Assert.False(result.UsedFallback);
        Assert.Contains("ComSpec", result.Error);
        Assert.Contains("ShellExecuteW(open .cmd): 5", result.Error);

        Assert.StartsWith("Обновление установлено, закройте это окно и запустите вручную:",
            result.UserMessage);
        Assert.Contains(exe, result.UserMessage);
        Assert.DoesNotContain("запущена новая версия", result.UserMessage);
    }

    [Fact]
    public void Schedule_PrimaryFails_UsesFallbackAndNeverStartsImmediately()
    {
        var exe = @"C:\ZnakScan\Bridge\ZnakScanBridge.exe";
        var primaryPids = new List<int>();
        var fallbackPids = new List<int>();

        var result = UpdateRestart.Schedule(
            exe, null, @"C:\ZnakScan\Bridge", 777, TimeSpan.FromSeconds(120), afterUpdate: true,
            primary: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                primaryPids.Add(pid);
                error = "не удалось создать .cmd";
                return false;
            },
            fallback: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                fallbackPids.Add(pid);
                error = null;
                return true;
            });

        Assert.True(result.Started);
        Assert.True(result.UsedFallback);
        Assert.Equal(new[] { 777 }, primaryPids);
        Assert.Equal(new[] { 777 }, fallbackPids);
        Assert.Contains("не удалось создать .cmd", result.PrimaryError);
        Assert.Null(result.Error);
        Assert.Null(result.UserMessage);
    }

    [Fact]
    public void Schedule_PrimaryWorks_DoesNotCallFallback()
    {
        var fallbackCalls = 0;

        var result = UpdateRestart.Schedule(
            @"C:\a\b.exe", null, null, 5, TimeSpan.FromSeconds(10), afterUpdate: false,
            primary: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                error = null;
                return true;
            },
            fallback: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                fallbackCalls++;
                error = null;
                return true;
            });

        Assert.True(result.Started);
        Assert.False(result.UsedFallback);
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public void Schedule_UnknownExe_DoesNotCallAnyLauncher()
    {
        var calls = 0;

        var result = UpdateRestart.Schedule(
            null, null, null, 5, TimeSpan.FromSeconds(10), afterUpdate: true,
            primary: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                calls++;
                error = null;
                return true;
            },
            fallback: (string exePath, string? args, string? dir, int pid, TimeSpan timeout,
                out string? error) =>
            {
                calls++;
                error = null;
                return true;
            });

        Assert.False(result.Started);
        Assert.Equal(0, calls);
        Assert.Contains("вручную", result.UserMessage);
        Assert.Contains("неизвестен путь к exe", result.Error);
    }

    [Fact]
    public void Schedule_LaunchersThrow_ReturnsFailureAndManualStartWithoutThrowing()
    {
        var exe = @"C:\ZnakScan\Bridge\ZnakScanBridge.exe";

        var result = UpdateRestart.Schedule(
            exe, null, null, 4242, TimeSpan.FromSeconds(120), afterUpdate: true,
            primary: (string _, string? _, string? _, int _, TimeSpan _, out string? _) =>
                throw new FileNotFoundException("Process assembly missing", "System.Diagnostics.Process"),
            fallback: (string _, string? _, string? _, int _, TimeSpan _, out string? _) =>
                throw new TypeLoadException("fallback type load failed"));

        Assert.False(result.Started);
        Assert.Contains("FileNotFoundException", result.Error);
        Assert.Contains("TypeLoadException", result.Error);
        Assert.Contains("запустите вручную", result.UserMessage);
        Assert.Contains(exe, result.UserMessage);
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
