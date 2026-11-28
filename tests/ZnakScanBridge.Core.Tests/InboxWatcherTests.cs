using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class InboxWatcherTests
{
    [Fact]
    public async Task WatchingDirectory_RaisesDebouncedEvent()
    {
        using var temp = new TempDir();
        using var watcher = new InboxWatcher(temp.Path, TimeSpan.FromMilliseconds(120));
        using var signal = new ManualResetEventSlim(false);
        var count = 0;

        watcher.Changed += () =>
        {
            Interlocked.Increment(ref count);
            signal.Set();
        };

        watcher.Start();
        await Task.Delay(300);

        File.WriteAllText(temp.Combine("task001.csv"), "a,b\r\n1,2\r\n");

        Assert.True(signal.Wait(TimeSpan.FromSeconds(6)), "watcher did not raise Changed");
        await Task.Delay(250);
        Assert.True(count >= 1);
    }

    [Fact]
    public async Task RapidWrites_AreCoalesced()
    {
        using var temp = new TempDir();
        using var watcher = new InboxWatcher(temp.Path, TimeSpan.FromMilliseconds(200));
        using var signal = new ManualResetEventSlim(false);
        var count = 0;

        watcher.Changed += () =>
        {
            Interlocked.Increment(ref count);
            signal.Set();
        };

        watcher.Start();
        await Task.Delay(300);

        for (var i = 0; i < 4; i++)
            File.WriteAllText(temp.Combine($"task{i}.csv"), i.ToString());

        Assert.True(signal.Wait(TimeSpan.FromSeconds(6)));
        await Task.Delay(400);
        Assert.InRange(count, 1, 3);
    }

    [Fact]
    public async Task SetDirectory_SwitchesWatching()
    {
        using var temp = new TempDir();
        var second = temp.Combine("second");
        Directory.CreateDirectory(second);

        using var watcher = new InboxWatcher(temp.Path, TimeSpan.FromMilliseconds(100));
        using var firstSignal = new ManualResetEventSlim(false);
        using var secondSignal = new ManualResetEventSlim(false);
        var inSecond = false;

        watcher.Changed += () =>
        {
            if (Volatile.Read(ref inSecond))
                secondSignal.Set();
            else
                firstSignal.Set();
        };

        watcher.Start();
        await Task.Delay(300);
        File.WriteAllText(temp.Combine("task1.csv"), "x");
        Assert.True(firstSignal.Wait(TimeSpan.FromSeconds(6)));

        watcher.SetDirectory(second);
        Volatile.Write(ref inSecond, true);
        await Task.Delay(400);
        File.WriteAllText(Path.Combine(second, "task2.csv"), "y");
        Assert.True(secondSignal.Wait(TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void StopAndDispose_AreSafe()
    {
        using var temp = new TempDir();
        var watcher = new InboxWatcher(temp.Path);
        watcher.Start();
        watcher.Stop();
        watcher.Stop();
        watcher.Dispose();
        watcher.Dispose();
    }
}
