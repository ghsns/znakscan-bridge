using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class ScanApiTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly BridgeServer _server;
    private readonly HttpClient _client;
    private readonly HttpClient _anon;
    private readonly string _baseUrl;
    private readonly string _queuePath;

    public ScanApiTests()
    {
        var port = TestFiles.FreeTcpPort();
        _baseUrl = $"http://127.0.0.1:{port}/";
        _config = new ConfigStore(_temp.Combine("config.json"), _temp.Path);
        _config.Load();
        _log = new BridgeLog(_temp.Combine("logs"));
        _ops = new OperationLog();
        _tasks = new TaskStore(
            _config.Current.InDir,
            _config.Current.OutDir,
            _config.Current.ProcessedDir,
            _config.StatePath,
            new TaskStoreOptions { StableAge = TimeSpan.Zero },
            log: _log);
        _queuePath = _temp.Combine("scan-queue.json");
        _server = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { _baseUrl },
            Version = "test",
        }, scanQueue: new ScanQueueStore(_queuePath, new ScanQueueOptions
        {
            PollStep = TimeSpan.FromMilliseconds(25),
        }));
        Assert.True(_server.Start(), _server.LastError);

        _client = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        _client.DefaultRequestHeaders.Add("X-Scan-Key", _config.Current.ScanApiKey);
        _anon = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(15) };
    }

    public void Dispose()
    {
        _client.Dispose();
        _anon.Dispose();
        _server.Dispose();
        _log.Dispose();
        _temp.Dispose();
    }

    private async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    [Fact]
    public async Task PostScan_WithoutOrWithWrongKey_Returns401()
    {
        using var body = new StringContent("{\"code\":\"0104600000000001\"}", Encoding.UTF8, "application/json");

        var missing = await _anon.PostAsync("scan", new StringContent("{\"code\":\"x\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        var wrong = new HttpRequestMessage(HttpMethod.Post, "scan") { Content = body };
        wrong.Headers.Add("X-Scan-Key", "wrong-key-1234567890");
        var wrongResponse = await _anon.SendAsync(wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
    }

    [Fact]
    public async Task PostScan_AddsCode_AndStateReflectsIt()
    {
        var response = await _client.PostAsJsonAsync("scan", new
        {
            code = "0104600000000001",
            ts = "2026-12-01T10:00:00Z",
            device = "Pixel 7",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());

        using var state = await JsonAsync(await _client.GetAsync("scan/state"));
        Assert.Equal(1, state.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(1, state.RootElement.GetProperty("earliest_id").GetInt64());
        Assert.Equal(1, state.RootElement.GetProperty("latest_id").GetInt64());
        Assert.Equal(2, state.RootElement.GetProperty("next_id").GetInt64());
    }

    [Fact]
    public async Task Next_ReturnsCodesAfterCursor_AndLimit()
    {
        for (var i = 1; i <= 5; i++)
            await _client.PostAsJsonAsync("scan", new { code = "code-" + i });

        using var doc = await JsonAsync(await _client.GetAsync("scan/next?after=1&limit=2&wait=0"));
        var codes = doc.RootElement.GetProperty("codes");
        Assert.Equal(2, codes.GetArrayLength());
        Assert.Equal(2, codes[0].GetProperty("id").GetInt64());
        Assert.Equal(3, codes[1].GetProperty("id").GetInt64());
        Assert.Equal(3, doc.RootElement.GetProperty("next_after").GetInt64());
        Assert.False(doc.RootElement.GetProperty("lost").GetBoolean());
    }

    [Fact]
    public async Task Next_LongPoll_WakesUpOnNewScan()
    {
        var pending = _client.GetAsync("scan/next?after=0&wait=2");
        await Task.Delay(200);
        Assert.False(pending.IsCompleted);

        await _client.PostAsJsonAsync("scan", new { code = "long-poll-code" });
        var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = await JsonAsync(response);
        var code = Assert.Single(doc.RootElement.GetProperty("codes").EnumerateArray());
        Assert.Equal("long-poll-code", code.GetProperty("code").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("next_after").GetInt64());
    }

    [Fact]
    public void Next_WhenCursorIsOlderThanWindow_ReturnsLostAndEarliestCodes()
    {
        // Отдельный store на 3 записи, чтобы не ждать TTL/ротацию в 5000.
        var path = _temp.Combine("small-queue.json");
        var small = new ScanQueueStore(path, new ScanQueueOptions { Capacity = 3 });
        for (var i = 1; i <= 5; i++)
            small.Append("small-" + i);

        Assert.False(small.ReadAfter(0, 100).Lost);
        var batch = small.ReadAfter(1, 100);
        Assert.True(batch.Lost);
        Assert.Equal(3, batch.Codes[0].Id);
    }

    [Fact]
    public async Task Next_InvalidQuery_Returns400()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("scan/next?after=-1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("scan/next?after=abc")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("scan/next?wait=-2")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("scan/next?limit=0")).StatusCode);
    }

    [Fact]
    public void LoopbackPredicate_AcceptsLocalAndMappedAddresses_RejectsLan()
    {
        Assert.True(BridgeServer.IsLoopbackAddress(IPAddress.Loopback));
        Assert.True(BridgeServer.IsLoopbackAddress(IPAddress.IPv6Loopback));
        Assert.True(BridgeServer.IsLoopbackAddress(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.False(BridgeServer.IsLoopbackAddress(IPAddress.Parse("192.168.1.10")));
        Assert.False(BridgeServer.IsLoopbackAddress(null));
    }

    [Fact]
    public async Task Queue_SurvivesServerRestart()
    {
        await _client.PostAsJsonAsync("scan", new { code = "persisted-code", device = "Pixel" });
        _server.Dispose();
        await Task.Delay(100);

        var port = TestFiles.FreeTcpPort();
        var restartedUrl = $"http://127.0.0.1:{port}/";
        var restartedQueue = new ScanQueueStore(_queuePath);
        using var restarted = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { restartedUrl },
            Version = "test",
        }, scanQueue: restartedQueue);
        Assert.True(restarted.Start(), restarted.LastError);

        using var restartedClient = new HttpClient { BaseAddress = new Uri(restartedUrl), Timeout = TimeSpan.FromSeconds(15) };
        restartedClient.DefaultRequestHeaders.Add("X-Scan-Key", _config.Current.ScanApiKey);
        var response = await restartedClient.GetAsync("scan/next?after=0&wait=0");
        using var doc = await JsonAsync(response);
        var code = Assert.Single(doc.RootElement.GetProperty("codes").EnumerateArray());
        Assert.Equal("persisted-code", code.GetProperty("code").GetString());
        Assert.Equal("Pixel", code.GetProperty("device").GetString());
    }
}
