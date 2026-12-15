using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class LookupStoreTests
{
    private static LookupStore NewStore(TempDir temp, LookupOptions? options = null, TimeProvider? time = null) =>
        new(temp.Combine("lookup-queue.json"), options, time);

    private static LookupInput Req(string id, string code = "DEMO-QR-1", string format = "QRCode") =>
        new(id, code, format);

    [Fact]
    public void Append_AssignsMonotonicIds_AndPersistsAcrossRestart()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        var first = store.Append(new[] { Req("r1") }, device: "Pixel", owner: "local:1");
        var second = store.Append(new[] { Req("r2") }, device: "Pixel", owner: "local:1");

        Assert.Equal(1, first.Accepted);
        Assert.Equal(1, second.Accepted);

        var reloaded = NewStore(temp);
        var batch = reloaded.ReadPendingAfter(0, 100);
        Assert.Equal(new[] { "r1", "r2" }, batch.Items.Select(i => i.RequestId));
        Assert.Equal(new[] { 1L, 2L }, batch.Items.Select(i => i.Id));
        Assert.Equal("Pixel", batch.Items[0].Device);
        Assert.False(batch.Lost);
    }

    [Fact]
    public void Append_IsIdempotentByRequestId()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);

        var first = store.Append(new[] { Req("same") }, owner: "local:1");
        var second = store.Append(new[] { Req("same", "OTHER") }, owner: "local:1");

        Assert.Equal(1, first.Accepted);
        Assert.Equal(0, second.Accepted);
        Assert.Equal(1, second.Duplicates);
        Assert.Single(store.ReadPendingAfter(0, 100).Items);
        Assert.Equal("DEMO-QR-1", store.Find("same")!.Code);
    }

    [Fact]
    public void PendingRequest_BecomesTimeoutError_AfterTtl_AndLateResultReplacesIt()
    {
        using var temp = new TempDir();
        var clock = new TestClock();
        var options = new LookupOptions();
        var store = NewStore(temp, options, clock);
        store.Append(new[] { Req("late") }, owner: "local:1");

        clock.Advance(options.RequestTtl + TimeSpan.FromSeconds(1));
        var polled = store.Poll(new[] { "late" });
        var timeout = Assert.Single(polled.Results);
        Assert.Equal(LookupStatus.Error, timeout.Status);
        Assert.Equal("timeout", timeout.ErrorCode);
        Assert.Empty(polled.Pending);

        // Поздний ответ 1С обновляет карточку и снимает синтетический таймаут.
        var outcome = store.AcceptResults(new[]
        {
            new LookupResultInput("late", LookupStatus.Ready, true, Title: "Товар"),
        }, clock.UtcNow);
        Assert.Equal(1, outcome.Accepted);
        var entry = store.Find("late")!;
        Assert.False(entry.Synthetic);
        Assert.Equal(LookupStatus.Ready, entry.Status);
        Assert.Equal("Товар", entry.Result!.Title);
    }

    [Fact]
    public void ReadPendingAfter_ReportsLost_WhenCursorFellOutOfWindow()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new LookupOptions { Capacity = 3 });
        for (var i = 1; i <= 5; i++)
            store.Append(new[] { Req("r" + i) }, owner: "local:1");

        var lost = store.ReadPendingAfter(1, 100);
        Assert.True(lost.Lost);
        Assert.Equal(3, lost.EarliestId);
        Assert.Equal(new[] { "r3", "r4", "r5" }, lost.Items.Select(i => i.RequestId));

        var edge = store.ReadPendingAfter(2, 100);
        Assert.False(edge.Lost);
        Assert.Equal("r3", edge.Items[0].RequestId);

        var firstRun = store.ReadPendingAfter(0, 2);
        Assert.False(firstRun.Lost);
        Assert.Equal(new[] { "r3", "r4" }, firstRun.Items.Select(i => i.RequestId));
        Assert.Equal(4, firstRun.NextAfter);
    }

    [Fact]
    public void Capacity_KeepsNewestEntries()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new LookupOptions { Capacity = 10 });
        for (var i = 1; i <= 15; i++)
            store.Append(new[] { Req("r" + i) }, owner: "local:1");

        var state = store.GetState();
        Assert.Equal(10, state.Count);
        Assert.Equal(6, state.EarliestId);
        Assert.Equal(15, state.LatestId);
        Assert.Equal(16, state.NextId);
    }

    [Fact]
    public void AcceptResults_IgnoresDuplicate_AndNormalizesLimits()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        store.Append(new[] { Req("r1") }, owner: "local:1");

        var fields = Enumerable.Range(0, 150)
            .Select(i => new LookupField { Label = "L" + i, Value = new string('x', 3000) })
            .ToList();
        var first = store.AcceptResults(new[]
        {
            new LookupResultInput("r1", LookupStatus.Ready, true,
                Title: "<b>Товар</b>",
                Subtitle: "подзаголовок",
                TtlSeconds: 5,
                Fields: fields),
        });

        Assert.Equal(1, first.Accepted);
        var saved = store.Find("r1")!.Result!;
        Assert.Equal("Товар", saved.Title); // HTML вырезан
        Assert.Equal(LookupValidation.MinTtlSeconds, saved.TtlSeconds); // 5 → 30
        Assert.True(saved.Fields.Count <= LookupValidation.MaxFields);
        Assert.True(saved.Fields.Sum(f => (long)f.Label.Length + f.Value.Length) <= LookupValidation.MaxResultChars);

        var second = store.AcceptResults(new[]
        {
            new LookupResultInput("r1", LookupStatus.Ready, true, Title: "Другое"),
        });
        Assert.Equal(0, second.Accepted); // дубль по request_id не перезаписывает карточку
        Assert.Equal("Товар", store.Find("r1")!.Result!.Title);
        Assert.Empty(second.Unknown);
    }

    [Fact]
    public void AcceptResults_ClampsTtl_AndUnknownIds()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        store.Append(new[] { Req("r1") }, owner: "local:1");

        store.AcceptResults(new[]
        {
            new LookupResultInput("r1", LookupStatus.NotFound, false, TtlSeconds: 9999999),
            new LookupResultInput("missing", LookupStatus.Ready, true),
        });

        Assert.Equal(LookupValidation.MaxTtlSeconds, store.Find("r1")!.Result!.TtlSeconds);

        var again = store.AcceptResults(new[] { new LookupResultInput("missing", LookupStatus.Ready, true) });
        Assert.Equal(0, again.Accepted);
        Assert.Equal(new[] { "missing" }, again.Unknown);
    }

    [Fact]
    public void PerOwnerPendingCap_ProtectsTheQueue()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new LookupOptions { MaxPendingPerOwner = 2 });

        var outcome = store.Append(new[] { Req("a"), Req("b"), Req("c") }, owner: "local:1");
        Assert.Equal(2, outcome.Accepted);
        Assert.True(outcome.QueueFull);
        Assert.Single(outcome.Rejected);
        Assert.Equal(2, store.CountPendingForOwner("local:1"));

        // Другому устройству очередь доступна.
        var other = store.Append(new[] { Req("d") }, owner: "local:2");
        Assert.Equal(1, other.Accepted);
    }

    [Fact]
    public void RelayDelivery_HappensOncePerSession_AndSurvivesRestart()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        store.Append(new[] { Req("r1") }, device: "Телефон 1", owner: "relay:sid1");
        store.AcceptResults(new[]
        {
            new LookupResultInput("r1", LookupStatus.Ready, true, Title: "Товар"),
        });

        var forRelay = store.TakeForRelay("relay:sid1");
        var card = Assert.Single(forRelay);
        Assert.Equal("r1", card.RequestId);
        Assert.Empty(store.TakeForRelay("relay:sid2")); // чужая сессия не получает

        store.MarkRelayed("relay:sid1", new[] { "r1" });
        Assert.Empty(store.TakeForRelay("relay:sid1"));

        var reloaded = NewStore(temp);
        Assert.Empty(reloaded.TakeForRelay("relay:sid1"));
        Assert.Contains("relay:sid1", reloaded.Find("r1")!.RelayedTo);
        Assert.Equal(LookupStatus.Ready, reloaded.Find("r1")!.Status);
    }

    [Fact]
    public void SyntheticTimeout_IsNotSentOverRelay()
    {
        using var temp = new TempDir();
        var clock = new TestClock();
        var store = NewStore(temp, new LookupOptions { RequestTtl = TimeSpan.FromSeconds(30) }, clock);
        store.Append(new[] { Req("r1") }, owner: "relay:sid1");

        clock.Advance(TimeSpan.FromSeconds(31));
        _ = store.Poll(new[] { "r1" });
        Assert.Empty(store.TakeForRelay("relay:sid1"));
    }

    [Fact]
    public async Task WaitForRequests_ReturnsWhenRequestArrives()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new LookupOptions { PollStep = TimeSpan.FromMilliseconds(20) });

        var wait = store.WaitForRequestsAsync(0, 10, TimeSpan.FromSeconds(3));
        await Task.Delay(120);
        Assert.False(wait.IsCompleted);

        store.Append(new[] { Req("late") }, owner: "local:1");
        var batch = await wait;
        Assert.Equal("late", Assert.Single(batch.Items).RequestId);
    }

    [Fact]
    public async Task WaitForResults_ReturnsWhenCardArrives()
    {
        using var temp = new TempDir();
        var store = NewStore(temp, new LookupOptions { PollStep = TimeSpan.FromMilliseconds(20) });
        store.Append(new[] { Req("r1") }, owner: "local:1");

        var wait = store.WaitForResultsAsync(new[] { "r1" }, TimeSpan.FromSeconds(3));
        await Task.Delay(120);
        Assert.False(wait.IsCompleted);

        store.AcceptResults(new[] { new LookupResultInput("r1", LookupStatus.NotFound, false) });
        var outcome = await wait;
        Assert.Equal(LookupStatus.NotFound, Assert.Single(outcome.Results).Status);
    }

    [Fact]
    public void Poll_NumericStringRequestId_MatchesRequestIdNotInternalRowId()
    {
        using var temp = new TempDir();
        var store = NewStore(temp);
        // Entry Id=1 with request_id "1" and entry Id=2 with request_id "2".
        store.Append(new[] { Req("1") }, owner: "local:1");
        store.Append(new[] { Req("2") }, owner: "local:1");
        store.AcceptResults(new[]
        {
            new LookupResultInput("2", LookupStatus.Ready, true, Title: "Second"),
            new LookupResultInput("1", LookupStatus.Ready, true, Title: "First"),
        });

        var first = Assert.Single(store.Poll(new[] { "1" }).Results);
        Assert.Equal("1", first.RequestId);
        Assert.Equal("First", first.Title);
        var second = Assert.Single(store.Poll(new[] { "2" }).Results);
        Assert.Equal("2", second.RequestId);
        Assert.Equal("Second", second.Title);

        // A numeric string must not hit a different row whose internal Id matches.
        var other = NewStore(new TempDir());
        other.Append(new[] { Req("abc") }, owner: "local:1"); // internal Id = 1
        other.AcceptResults(new[] { new LookupResultInput("abc", LookupStatus.Ready, true, Title: "ABC") });
        Assert.Empty(other.Poll(new[] { "1" }).Results);

        // Only an explicit JSON number (separate protocol form) looks up by row Id.
        var explicitNumber = other.PollTargets(Array.Empty<string>(), new[] { 1L });
        Assert.Equal("abc", Assert.Single(explicitNumber.Results).RequestId);
    }

    [Fact]
    public void ExpiredCard_IsRemoved_AndPollStopsReturningIt()
    {
        using var temp = new TempDir();
        var clock = new TestClock();
        var store = NewStore(temp, time: clock);
        store.Append(new[] { Req("r1") }, owner: "local:1");
        store.AcceptResults(new[]
        {
            new LookupResultInput("r1", LookupStatus.Ready, true, Title: "Товар", TtlSeconds: 30),
        }, clock.UtcNow);

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Empty(store.Poll(new[] { "r1" }).Results);
        Assert.Equal(0, store.GetState().Count);
    }

    [Fact]
    public void CorruptedFile_IsBackedUpAndQueueStartsEmpty()
    {
        using var temp = new TempDir();
        var path = temp.Combine("lookup-queue.json");
        File.WriteAllText(path, "{not json");

        var store = new LookupStore(path);
        Assert.NotNull(store.LoadWarning);
        Assert.Empty(store.ReadPendingAfter(0, 10).Items);
        Assert.Single(Directory.GetFiles(temp.Path, "lookup-queue.bad-*.json"));
    }
}
