using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class DataAndRestartTests
{
    [Fact]
    public void CliOptions_ParseDataDirAndHealth()
    {
        var options = CliOptions.Parse(new[] { "--data-dir", @"C:\ZnakScanData", "--health", "--portable" });

        Assert.Null(options.Error);
        Assert.Equal(@"C:\ZnakScanData", options.DataDir);
        Assert.True(options.Health);
        Assert.True(options.Portable);
    }

    [Fact]
    public void AutostartCommand_IncludesPinnedDataFolder()
    {
        var command = Autostart.BuildCommand(new[] { "--data-dir", @"C:\Data Folder" });

        Assert.Contains("--minimized", command);
        Assert.Contains("--data-dir \"C:\\Data Folder\"", command);
    }

    [Fact]
    public void SafeLauncher_MissingExe_ReturnsFalseWithoutThrowing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "znakscan-missing-" + Guid.NewGuid().ToString("N") + ".exe");

        var started = SafeProcessLauncher.TryStart(
            missing, null, null, TimeSpan.FromMilliseconds(300), out var error);

        Assert.False(started);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void SafeLauncher_LockedExe_WaitsAndReturnsFalse()
    {
        var path = Path.Combine(Path.GetTempPath(), "znakscan-locked-" + Guid.NewGuid().ToString("N") + ".exe");
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var data = new byte[2048];
            data[0] = 0x4D;
            data[1] = 0x5A;
            stream.Write(data, 0, data.Length);
            stream.Flush();

            var started = SafeProcessLauncher.TryStart(
                path, null, null, TimeSpan.FromMilliseconds(400), out var error);
            Assert.False(started);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        try { File.Delete(path); } catch { /* best effort */ }
    }

    [Fact]
    public void SafeLauncher_StartsARealProcess()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (!File.Exists(cmd))
            return;

        var started = SafeProcessLauncher.TryStart(
            cmd, "/c exit 0", Path.GetDirectoryName(cmd), TimeSpan.FromSeconds(5), out var error);

        Assert.True(started, error);
    }
}
