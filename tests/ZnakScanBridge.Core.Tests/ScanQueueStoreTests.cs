using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class ScanQueueStoreTests
{
    private static ScanQueueStore NewStore(TempDir temp, ScanQueueOptions? options = null, TimeProvider? time = null) =>
        new(temp.Combine("scan-queue.json"), options, time);

    [Fact]
    public void Append_AssignsMonotonicIds_AndPersistsAcrossRestart()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        var first = store.Append("0104600000000001", device: "Pixel");
        var second = store.Append("0104600000000002");

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal("Pixel", first.Device);

        var reloaded = NewStore(temp);
        var batch = reloaded.ReadAfter(0, 100);
        Assert.Equal(2, batch.Codes.Count);
        Assert.Equal(new[] { 1L, 2L }, batch.Codes.Select(c => c.Id));
        Assert.Equal("0104600000000001", batch.Codes[0].Code);
        Assert.Equal(2, batch.NextAfter);
        Assert.False(batch.Lost);
    }

    [Fact]
    public void ReadAfter_ReturnsOnlyNewerCodes()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        for (var i = 1; i <= 5; i++)
            store.Append("code-" + i);

        var batch = store.ReadAfter(2, 2);
        Assert.Equal(new[] { 3L, 4L }, batch.Codes.Select(c => c.Id));
        Assert.Equal(4, batch.NextAfter);
        Assert.False(batch.Lost);

        var rest = store.ReadAfter(batch.NextAfter, 100);
        Assert.Single(rest.Codes);
        Assert.Equal(5, rest.Codes[0].Id);
        Assert.Equal(5, rest.NextAfter);
    }

    [Fact]
    public void Lost_IsReportedWhenCursorFellOutOfWindow_AndReadsFromEarliest()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new ScanQueueOptions { Capacity = 3 });
        for (var i = 1; i <= 5; i++)
            store.Append("code-" + i);

        var lost = store.ReadAfter(1, 100);
        Assert.True(lost.Lost);
        Assert.Equal(3, lost.EarliestId);
        Assert.Equal(new[] { 3L, 4L, 5L }, lost.Codes.Select(c => c.Id));

        // Ровно граница окна — потери нет.
        var edge = store.ReadAfter(2, 100);
        Assert.False(edge.Lost);
        Assert.Equal(3, edge.Codes[0].Id);

        // Первый запуск after=0 не считается потерей: 1С забирает всё доступное.
        var firstRun = store.ReadAfter(0, 2);
        Assert.False(firstRun.Lost);
        Assert.Equal(new[] { 3L, 4L }, firstRun.Codes.Select(c => c.Id));
    }

    [Fact]
    public void Limit_IsClamped()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        for (var i = 0; i < 150; i++)
            store.Append("code-" + i);

        Assert.Equal(100, store.ReadAfter(0, 1000).Codes.Count);
        Assert.Equal(2, store.ReadAfter(0, 2).Codes.Count);
        Assert.Single(store.ReadAfter(0, 0).Codes);
    }

    [Fact]
    public void Ttl_RemovesExpiredCodes()
    {
        using var temp = new TempDir();
        var clock = new TestClock();
        var store = NewStore(temp, new ScanQueueOptions { Ttl = TimeSpan.FromHours(24) }, clock);
        store.Append("old", clock.UtcNow.AddHours(-25));
        store.Append("fresh", clock.UtcNow);

        clock.Advance(TimeSpan.FromHours(25));
        var state = store.GetState();
        Assert.Equal(0, state.Count);
        Assert.Equal(0, state.EarliestId);
        Assert.Equal(0, state.LatestId);
        Assert.Equal(3, state.NextId);
    }

    [Fact]
    public async Task WaitForCodes_ReturnsWhenCodeArrives()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new ScanQueueOptions { PollStep = TimeSpan.FromMilliseconds(25) });

        var wait = store.WaitForCodesAsync(0, 10, TimeSpan.FromSeconds(3));
        await Task.Delay(120);
        Assert.False(wait.IsCompleted);
        store.Append("late-code");

        var batch = await wait;
        var code = Assert.Single(batch.Codes);
        Assert.Equal("late-code", code.Code);
    }

    [Fact]
    public async Task WaitForCodes_TimesOutEmpty()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new ScanQueueOptions { PollStep = TimeSpan.FromMilliseconds(20) });

        var started = DateTime.UtcNow;
        var batch = await store.WaitForCodesAsync(0, 10, TimeSpan.FromMilliseconds(150));
        Assert.Empty(batch.Codes);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(120));
    }

    [Fact]
    public void Append_SaveFailure_RollsBackMemoryAndNextId_WithoutTempLeftovers()
    {
        using var temp = new TempDir();
        var path = temp.Combine("scan-queue.json");
        var store = new ScanQueueStore(path, new ScanQueueOptions { Capacity = 2 });
        store.Append("code-1");
        store.Append("code-2");
        var before = store.GetState();

        Exception? failure;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failure = Record.Exception(() => store.Append("code-3"));
        }
        Assert.NotNull(failure);
        Assert.True(failure is IOException or UnauthorizedAccessException, failure!.ToString());
        Assert.Empty(Directory.GetFiles(temp.Path, "scan-queue.json.tmp-*"));

        var after = store.GetState();
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.NextId, after.NextId);
        Assert.Equal(new[] { "code-1", "code-2" },
            store.ReadAfter(0, 10).Codes.Select(c => c.Code));

        // Retry after the failure gets the next id once and does not duplicate.
        var retried = store.Append("code-3");
        Assert.Equal(before.NextId, retried.Id);
        Assert.Equal(new[] { "code-2", "code-3" },
            store.ReadAfter(0, 10).Codes.Select(c => c.Code));
        var reloaded = new ScanQueueStore(path);
        Assert.Equal(new[] { "code-2", "code-3" },
            reloaded.ReadAfter(0, 10).Codes.Select(c => c.Code));
    }

    [Fact]
    public void CorruptedFile_IsBackedUpAndQueueStartsEmpty()
    {
        using var temp = new TempDir();
        var path = temp.Combine("scan-queue.json");
        File.WriteAllText(path, "{not json");

        var store = new ScanQueueStore(path);
        Assert.NotNull(store.LoadWarning);
        Assert.Empty(store.ReadAfter(0, 10).Codes);
        Assert.Single(Directory.GetFiles(temp.Path, "scan-queue.bad-*.json"));
    }
}
