using Xunit;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// The managed launcher references System.Diagnostics.Process. In a single-file
/// build that assembly can be unresolvable, and the failure happens while the JIT
/// compiles TryManaged - before its body (and any Type.GetType check inside it)
/// runs. These tests use the injectable seam to reproduce that call-site failure.
/// </summary>
public sealed class SafeProcessLauncherTests
{
    [Fact]
    public void TryStart_ManagedThrowsFileNotFound_FallsBackToShellExecute()
    {
        var exe = CreateReadyFile();
        try
        {
            var shellCalls = 0;

            var started = SafeProcessLauncher.TryStartCore(
                exe, null, null, TimeSpan.FromSeconds(1),
                managedAvailable: () => true,
                managed: Throwing(new FileNotFoundException(
                    "Could not load file or assembly 'System.Diagnostics.Process'",
                    "System.Diagnostics.Process, Version=8.0.0.0")),
                shell: (string _, string? _, string? _, out string? error) =>
                {
                    shellCalls++;
                    error = null;
                    return true;
                },
                out var error);

            Assert.True(started);
            Assert.Equal(1, shellCalls);
            Assert.Null(error);
        }
        finally
        {
            TryDelete(exe);
        }
    }

    [Theory]
    [InlineData(typeof(FileNotFoundException))]
    [InlineData(typeof(FileLoadException))]
    [InlineData(typeof(TypeLoadException))]
    public void TryStart_ManagedThrowsTypeLoadFamily_DoesNotThrow(Type exceptionType)
    {
        var exe = CreateReadyFile();
        try
        {
            var exception = (Exception)Activator.CreateInstance(exceptionType, "boom")!;
            var started = SafeProcessLauncher.TryStartCore(
                exe, null, null, TimeSpan.FromSeconds(1),
                managedAvailable: () => true,
                managed: Throwing(exception),
                shell: (string _, string? _, string? _, out string? error) =>
                {
                    error = null;
                    return true;
                },
                out _);

            Assert.True(started);
        }
        finally
        {
            TryDelete(exe);
        }
    }

    [Fact]
    public void TryStart_ManagedUnavailable_SkipsManagedAndUsesShell()
    {
        var exe = CreateReadyFile();
        try
        {
            var managedCalls = 0;

            var started = SafeProcessLauncher.TryStartCore(
                exe, null, null, TimeSpan.FromSeconds(1),
                managedAvailable: () => false,
                managed: (string _, string? _, string? _, out string? error) =>
                {
                    managedCalls++;
                    error = null;
                    return true;
                },
                shell: (string _, string? _, string? _, out string? error) =>
                {
                    error = null;
                    return true;
                },
                out var error);

            Assert.True(started);
            Assert.Equal(0, managedCalls);
            Assert.Null(error);
        }
        finally
        {
            TryDelete(exe);
        }
    }

    [Fact]
    public void TryStart_ManagedSucceeds_DoesNotCallShell()
    {
        var exe = CreateReadyFile();
        try
        {
            var shellCalls = 0;

            var started = SafeProcessLauncher.TryStartCore(
                exe, null, null, TimeSpan.FromSeconds(1),
                managedAvailable: () => true,
                managed: (string _, string? _, string? _, out string? error) =>
                {
                    error = null;
                    return true;
                },
                shell: (string _, string? _, string? _, out string? error) =>
                {
                    shellCalls++;
                    error = null;
                    return true;
                },
                out var error);

            Assert.True(started);
            Assert.Equal(0, shellCalls);
            Assert.Null(error);
        }
        finally
        {
            TryDelete(exe);
        }
    }

    [Fact]
    public void TryStart_BothAttemptsFail_ReturnsFalseWithShellReason()
    {
        var exe = CreateReadyFile();
        try
        {
            var started = SafeProcessLauncher.TryStartCore(
                exe, null, null, TimeSpan.FromSeconds(1),
                managedAvailable: () => true,
                managed: (string _, string? _, string? _, out string? error) =>
                {
                    error = "managed boom";
                    return false;
                },
                shell: (string _, string? _, string? _, out string? error) =>
                {
                    error = "shell boom";
                    return false;
                },
                out var error);

            Assert.False(started);
            Assert.Equal("shell boom", error);
        }
        finally
        {
            TryDelete(exe);
        }
    }

    [Fact]
    public void TryStart_ShellThrows_ReturnsFalseWithoutThrowing()
    {
        var exe = CreateReadyFile();
        try
        {
            var started = SafeProcessLauncher.TryStartCore(
                exe, null, null, TimeSpan.FromSeconds(1),
                managedAvailable: () => true,
                managed: (string _, string? _, string? _, out string? error) =>
                {
                    error = null;
                    return false;
                },
                shell: (string _, string? _, string? _, out string? _) =>
                    throw new InvalidOperationException("shell blew up"),
                out var error);

            Assert.False(started);
            Assert.Contains("InvalidOperationException", error);
        }
        finally
        {
            TryDelete(exe);
        }
    }

    [Fact]
    public void PublicTryStart_TruncatedFile_ReturnsFalseWithoutThrowing()
    {
        var exe = Path.Combine(Path.GetTempPath(),
            "znakscan-truncated-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            // MZ header, but far below the minimum size: WaitForReady rejects it and
            // no launcher (managed or shell) is touched.
            File.WriteAllBytes(exe, new byte[] { 0x4D, 0x5A, 0x00, 0x00 });

            var started = SafeProcessLauncher.TryStart(
                exe, null, null, TimeSpan.FromMilliseconds(200), out var error);

            Assert.False(started);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            TryDelete(exe);
        }
    }

    [Fact]
    public void PublicTryStart_InvalidPath_ReturnsFalseWithoutThrowing()
    {
        var started = SafeProcessLauncher.TryStart(
            "bad|path\0.exe", null, null, TimeSpan.FromMilliseconds(100), out var error);

        Assert.False(started);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    private static SafeProcessLauncher.StartAttempt Throwing(Exception exception) =>
        (string _, string? _, string? _, out string? error) =>
        {
            error = exception.Message;
            throw exception;
        };

    /// <summary>A file that passes SafeProcessLauncher.WaitForReady (stable MZ file, 2 KB).</summary>
    private static string CreateReadyFile()
    {
        var path = Path.Combine(Path.GetTempPath(),
            "znakscan-ready-" + Guid.NewGuid().ToString("N") + ".exe");
        var data = new byte[2048];
        data[0] = 0x4D;
        data[1] = 0x5A;
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        return path;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
