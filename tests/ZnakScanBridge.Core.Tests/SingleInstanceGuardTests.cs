using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public void Second_instance_in_same_folder_is_refused_and_names_the_owner()
    {
        using var temp = new TempDir();
        using var first = SingleInstanceGuard.Acquire(temp.Path);
        Assert.True(first.IsAcquired);
        Assert.True(SingleInstanceGuard.IsRunning(temp.Path));

        using var second = SingleInstanceGuard.Acquire(temp.Path);

        Assert.False(second.IsAcquired);
        Assert.Equal(first.DataDir, second.DataDir);
        Assert.False(string.IsNullOrWhiteSpace(second.Owner));
        Assert.Contains($"PID {Environment.ProcessId}", second.Owner);
        Assert.Contains(Environment.UserName, second.Owner);
    }

    [Fact]
    public void Different_folders_are_independent()
    {
        using var temp = new TempDir();
        using var first = SingleInstanceGuard.Acquire(temp.Combine("one"));
        using var second = SingleInstanceGuard.Acquire(temp.Combine("two"));

        Assert.True(first.IsAcquired);
        Assert.True(second.IsAcquired);
        Assert.NotEqual(first.DataDir, second.DataDir);
    }

    [Fact]
    public void Dispose_releases_the_folder()
    {
        using var temp = new TempDir();
        var first = SingleInstanceGuard.Acquire(temp.Path);
        Assert.True(first.IsAcquired);
        first.Dispose();

        Assert.False(SingleInstanceGuard.IsRunning(temp.Path));

        using var second = SingleInstanceGuard.Acquire(temp.Path);
        Assert.True(second.IsAcquired);
    }

    [Fact]
    public void Lock_file_is_created_and_owner_line_is_readable()
    {
        using var temp = new TempDir();
        using var first = SingleInstanceGuard.Acquire(temp.Path);

        var lockPath = Path.Combine(temp.Path, SingleInstanceGuard.LockFileName);
        Assert.True(File.Exists(lockPath));

        using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var owner = reader.ReadToEnd();

        Assert.Contains(Environment.UserName, owner);
        Assert.Contains("PID", owner);
    }

    [Fact]
    public void Names_are_stable_for_equivalent_paths()
    {
        using var temp = new TempDir();

        var plain = temp.Path;
        var trailing = temp.Path + Path.DirectorySeparatorChar;
        var upper = temp.Path.ToUpperInvariant();

        Assert.Equal(
            SingleInstanceGuard.MutexName(plain),
            SingleInstanceGuard.MutexName(trailing));
        Assert.Equal(
            SingleInstanceGuard.ShowEventName(plain),
            SingleInstanceGuard.ShowEventName(upper));
    }
}
