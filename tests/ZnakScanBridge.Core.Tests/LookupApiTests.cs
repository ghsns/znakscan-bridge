using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// HTTP-контракт «Информация о товаре»: loopback+X-Scan-Key для 1С,
/// paired device для телефона, валидация и лимиты.
/// </summary>
public sealed class LookupApiTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly BridgeServer _server;
    private readonly HttpClient _scan;
    private readonly HttpClient _anon;
    private readonly string _baseUrl;

    public LookupApiTests()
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
        _server = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { _baseUrl },
            Version = "test",
        }, lookup: new LookupStore(_temp.Combine("lookup-queue.json"), new LookupOptions
        {
            PollStep = TimeSpan.FromMilliseconds(25),
            MaxPendingPerOwner = 5,
        }));
        Assert.True(_server.Start(), _server.LastError);

        _scan = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        _scan.DefaultRequestHeaders.Add("X-Scan-Key", _config.Current.ScanApiKey);
        _anon = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(15) };
    }

    public void Dispose()
    {
        _scan.Dispose();
        _anon.Dispose();
        _server.Dispose();
        _log.Dispose();
        _temp.Dispose();
    }

    private async Task<(string Token, string DeviceId)> PairAsync(string deviceId = "phone-A")
    {
        var body = JsonSerializer.Serialize(new
        {
            ticket = _server.Ticket.Current,
            device = "Тест 1",
            platform = "android",
        });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "pair") { Content = content };
        request.Headers.Add("X-Device-Id", deviceId);
        var response = await _anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("token").GetString()!, deviceId);
    }

    private HttpClient Phone(string token, string deviceId)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Device-Id", deviceId);
        return client;
    }

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private static object Request(string id, string code = "DEMO-QR-1", string format = "QRCode") =>
        new { request_id = id, code, format, ts = "2026-12-08T10:00:00Z" };

    [Fact]
    public async Task ScanLookupEndpoints_RequireLoopbackAndScanKey()
    {
        var (token, deviceId) = await PairAsync();
        using var phone = Phone(token, deviceId);

        // Телефонский токен не даёт доступа к очереди для 1С.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await phone.GetAsync("scan/lookup/next?after=0&wait=0")).StatusCode);

        using var wrong = new HttpRequestMessage(HttpMethod.Get, "scan/lookup/next?after=0&wait=0");
        wrong.Headers.Add("X-Scan-Key", "wrong-key-1234567890");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _anon.SendAsync(wrong)).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await _scan.GetAsync("scan/lookup/next?after=0&wait=0")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _scan.GetAsync("scan/lookup/state")).StatusCode);

        _server.TreatAsNonLoopbackForTests = true;
        try
        {
            var lan = await _scan.GetAsync("scan/lookup/state");
            Assert.Equal(HttpStatusCode.Forbidden, lan.StatusCode);
            using var doc = await JsonAsync(lan);
            Assert.Equal("loopback_only", doc.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            _server.TreatAsNonLoopbackForTests = false;
        }
    }

    [Fact]
    public async Task PhoneEndpoints_RequirePairedDevice()
    {
        // Только X-Scan-Key — не телефонный токен.
        var withScanKey = await _scan.PostAsJsonAsync("lookup", new { requests = new[] { Request("r1") } });
        Assert.Equal(HttpStatusCode.Unauthorized, withScanKey.StatusCode);

        var noToken = await _anon.PostAsJsonAsync("lookup", new { requests = new[] { Request("r1") } });
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _anon.PostAsJsonAsync("lookup/poll", new { ids = new[] { "r1" }, wait = 0 })).StatusCode);
    }

    [Fact]
    public async Task LookupPost_ValidatesFormatCodeAndRequestId()
    {
        var (token, deviceId) = await PairAsync();
        using var phone = Phone(token, deviceId);

        var badFormat = await phone.PostAsJsonAsync("lookup", new
        {
            requests = new[] { Request("r1", format: "PDF417") },
        });
        Assert.Equal(HttpStatusCode.BadRequest, badFormat.StatusCode);
        using (var doc = await JsonAsync(badFormat))
            Assert.Equal("bad_format", doc.RootElement.GetProperty("error").GetString());

        var badCode = await phone.PostAsJsonAsync("lookup", new
        {
            requests = new[] { Request("r1", code: "   ") },
        });
        Assert.Equal(HttpStatusCode.BadRequest, badCode.StatusCode);

        var noId = await phone.PostAsJsonAsync("lookup", new
        {
            requests = new[] { new { code = "X", format = "QRCode" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, noId.StatusCode);

        var longCode = await phone.PostAsJsonAsync("lookup", new
        {
            requests = new[] { Request("r1", code: new string('x', 4097)) },
        });
        Assert.Equal(HttpStatusCode.BadRequest, longCode.StatusCode);
        using (var doc = await JsonAsync(longCode))
            Assert.Equal("code_too_long", doc.RootElement.GetProperty("error").GetString());

        var longId = await phone.PostAsJsonAsync("lookup", new
        {
            requests = new[] { Request(new string('i', 129)) },
        });
        Assert.Equal(HttpStatusCode.BadRequest, longId.StatusCode);

        var tooMany = await phone.PostAsJsonAsync("lookup", new
        {
            requests = Enumerable.Range(0, 21).Select(i => Request("r" + i)).ToArray(),
        });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        using (var doc = await JsonAsync(tooMany))
            Assert.Equal("too_many_requests", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task LookupFlow_Lan_PhoneRequest_OneCArchive_PhonePoll()
    {
        var (token, deviceId) = await PairAsync();
        using var phone = Phone(token, deviceId);

        var posted = await phone.PostAsJsonAsync("lookup", new { requests = new[] { Request("req-1") } });
        Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode);
        using (var doc = await JsonAsync(posted))
            Assert.Equal(1, doc.RootElement.GetProperty("accepted").GetInt32());

        // 1С забирает запрос.
        using var next = await JsonAsync(await _scan.GetAsync("scan/lookup/next?after=0&wait=0&limit=50"));
        var items = next.RootElement.GetProperty("items");
        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("req-1", item.GetProperty("request_id").GetString());
        Assert.Equal("DEMO-QR-1", item.GetProperty("code").GetString());
        Assert.Equal("QRCode", item.GetProperty("format").GetString());
        Assert.Equal("Тест 1", item.GetProperty("device").GetString());
        Assert.Equal(1, next.RootElement.GetProperty("next_after").GetInt64());
        Assert.False(next.RootElement.GetProperty("lost").GetBoolean());

        // 1С отвечает карточкой; HTML и слишком большой TTL нормализуются.
        var results = await _scan.PostAsJsonAsync("scan/lookup/results", new
        {
            results = new object[]
            {
                new
                {
                    request_id = "req-1",
                    status = "ready",
                    found = true,
                    title = "<b>Демо-товар</b>",
                    subtitle = "Демонстрационная карточка",
                    updated_at = "2026-12-08T10:00:05Z",
                    ttl_seconds = 86400,
                    fields = new[]
                    {
                        new { label = "Артикул", value = "A-DEMO-001", group = "Основное" },
                        new { label = "GTIN", value = "DEMO-GTIN-1", group = "Основное" },
                    },
                },
                new { request_id = "unknown-1", status = "not_found", found = false },
            },
        });
        Assert.Equal(HttpStatusCode.OK, results.StatusCode);
        using (var doc = await JsonAsync(results))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("accepted").GetInt32());
            Assert.Equal("unknown-1", Assert.Single(doc.RootElement.GetProperty("unknown").EnumerateArray()).GetString());
        }

        // Повторный результат того же request_id игнорируется.
        var duplicate = await _scan.PostAsJsonAsync("scan/lookup/results", new
        {
            results = new[] { new { request_id = "req-1", status = "ready", found = true, title = "Другое" } },
        });
        using (var doc = await JsonAsync(duplicate))
            Assert.Equal(0, doc.RootElement.GetProperty("accepted").GetInt32());

        var polled = await phone.PostAsJsonAsync("lookup/poll", new { ids = new[] { "req-1" }, wait = 0 });
        Assert.Equal(HttpStatusCode.OK, polled.StatusCode);
        using (var doc = await JsonAsync(polled))
        {
            var card = Assert.Single(doc.RootElement.GetProperty("results").EnumerateArray());
            Assert.Equal("req-1", card.GetProperty("request_id").GetString());
            Assert.Equal("ready", card.GetProperty("status").GetString());
            Assert.True(card.GetProperty("found").GetBoolean());
            Assert.Equal("Демо-товар", card.GetProperty("title").GetString());
            Assert.Equal(2, card.GetProperty("fields").GetArrayLength());
            Assert.Equal("A-DEMO-001", card.GetProperty("fields")[0].GetProperty("value").GetString());
            Assert.Equal(86400, card.GetProperty("ttl_seconds").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("pending").GetArrayLength());
        }

        using var state = await JsonAsync(await _scan.GetAsync("scan/lookup/state"));
        Assert.Equal(1, state.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(1, state.RootElement.GetProperty("ready").GetInt32());
        Assert.Equal(0, state.RootElement.GetProperty("pending").GetInt32());
    }

    [Fact]
    public async Task Poll_LongWaitsForCard()
    {
        var (token, deviceId) = await PairAsync();
        using var phone = Phone(token, deviceId);
        await phone.PostAsJsonAsync("lookup", new { requests = new[] { Request("wait-1") } });

        var pending = phone.PostAsJsonAsync("lookup/poll", new { ids = new[] { "wait-1" }, wait = 2 });
        await Task.Delay(200);
        Assert.False(pending.IsCompleted);

        await _scan.PostAsJsonAsync("scan/lookup/results", new
        {
            results = new[] { new { request_id = "wait-1", status = "not_found", found = false } },
        });

        var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);
        var card = Assert.Single(doc.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal("not_found", card.GetProperty("status").GetString());
        Assert.False(card.GetProperty("found").GetBoolean());
    }

    [Fact]
    public async Task Results_RejectsOversizedBody_With413()
    {
        var big = new string('x', 600 * 1024);
        var response = await _scan.PostAsJsonAsync("scan/lookup/results", new
        {
            results = new[] { new { request_id = "r1", status = "ready", found = true, title = big } },
        });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("payload_too_large", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Results_InvalidStatus_GoesToUnknown_WithoutCreatingCard()
    {
        var (token, deviceId) = await PairAsync();
        using var phone = Phone(token, deviceId);
        await phone.PostAsJsonAsync("lookup", new { requests = new[] { Request("r1") } });

        var response = await _scan.PostAsJsonAsync("scan/lookup/results", new
        {
            results = new[] { new { request_id = "r1", status = "pending", found = false } },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var doc = await JsonAsync(response))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("accepted").GetInt32());
            Assert.Equal("r1", Assert.Single(doc.RootElement.GetProperty("unknown").EnumerateArray()).GetString());
        }

        // Запрос всё ещё pending и будет выдан 1С повторно.
        using var state = await JsonAsync(await _scan.GetAsync("scan/lookup/state"));
        Assert.Equal(1, state.RootElement.GetProperty("pending").GetInt32());
    }

    [Fact]
    public async Task DeviceQueueCap_Returns429()
    {
        var (token, deviceId) = await PairAsync();
        using var phone = Phone(token, deviceId);

        var first = await phone.PostAsJsonAsync("lookup", new
        {
            requests = Enumerable.Range(0, 5).Select(i => Request("cap-" + i)).ToArray(),
        });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);

        var overflow = await phone.PostAsJsonAsync("lookup", new { requests = new[] { Request("cap-x") } });
        Assert.Equal(HttpStatusCode.TooManyRequests, overflow.StatusCode);
        using var doc = await JsonAsync(overflow);
        Assert.Equal("queue_full", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Poll_InvalidBody_Returns400()
    {
        var (token, deviceId) = await PairAsync();
        using var phone = Phone(token, deviceId);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await phone.PostAsync("lookup/poll", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await phone.PostAsync("lookup/poll", new StringContent("{\"ids\":[]}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await phone.PostAsync("lookup/poll", new StringContent("{\"ids\":[\"r1\"],\"wait\":-1}", Encoding.UTF8, "application/json"))).StatusCode);
    }
}
