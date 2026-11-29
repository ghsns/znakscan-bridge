using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class OperationLogTests
{
    [Fact]
    public void Add_StoresDeviceAndRaisesAdded()
    {
        var clock = new TestClock();
        var log = new OperationLog(limit: 10, time: clock);
        OperationEntry? observed = null;
        log.Added += entry => observed = entry;

        log.Add("task.release", "task001.csv", "192.168.1.50", true, "Приёмка Иван");

        var entry = Assert.Single(log.Snapshot(10));
        Assert.Equal("task.release", entry.Kind);
        Assert.Equal("192.168.1.50", entry.Ip);
        Assert.Equal("Приёмка Иван", entry.Device);
        Assert.NotNull(observed);
        Assert.Equal(entry, observed);
    }

    [Fact]
    public void Add_StoresFilePathForClickableNotification()
    {
        var log = new OperationLog();
        var path = System.IO.Path.Combine(Path.GetTempPath(), "Out", "result.csv");

        log.Add("result.save", "result.csv (12 Б)", "192.168.1.50", true, "Pixel", path);

        var entry = Assert.Single(log.Snapshot());
        Assert.Equal(path, entry.Path);
    }

    [Fact]
    public void Snapshot_IsNewestFirstAndLimited()
    {
        var clock = new TestClock();
        var log = new OperationLog(limit: 100, time: clock);

        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            log.Add("result.save", $"result{i}.csv");
        }

        var snapshot = log.Snapshot(3);
        Assert.Equal(3, snapshot.Count);
        Assert.Equal("result4.csv", snapshot[0].Detail);
        Assert.Equal("result2.csv", snapshot[2].Detail);
    }

    [Fact]
    public void AddedSubscriberException_DoesNotBreakLog()
    {
        var log = new OperationLog();
        log.Added += _ => throw new InvalidOperationException("boom");

        log.Add("pair", "Phone");

        Assert.Single(log.Snapshot());
    }
}
