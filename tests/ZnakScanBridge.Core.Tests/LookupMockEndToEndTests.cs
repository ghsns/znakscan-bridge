using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// Сквозной сценарий с mock 1С (HTTP) и mock-телефоном: запрос → очередь →
/// карточка → long-poll, затем рестарт Bridge и повторная выдача без дубля.
/// Реальные коды и данные 1С не используются.
/// </summary>
public sealed class LookupMockEndToEndTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly string _lookupPath;
    private BridgeServer _server;
    private HttpClient _scan;
    private HttpClient _anon;
    private string _baseUrl;

    public LookupMockEndToEndTests()
    {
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
        _lookupPath = _temp.Combine("lookup-queue.json");
        (_server, _scan, _anon, _baseUrl) = StartServer();
    }

    public void Dispose()
    {
        _scan.Dispose();
        _anon.Dispose();
        _server.Dispose();
        _log.Dispose();
        _temp.Dispose();
    }

    private (BridgeServer Server, HttpClient Scan, HttpClient Anon, string BaseUrl) StartServer()
    {
        var port = TestFiles.FreeTcpPort();
        var baseUrl = $"http://127.0.0.1:{port}/";
        var server = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { baseUrl },
            Version = "test",
        }, lookup: new LookupStore(_lookupPath, new LookupOptions
        {
            PollStep = TimeSpan.FromMilliseconds(25),
        }));
        Assert.True(server.Start(), server.LastError);

        var scan = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        scan.DefaultRequestHeaders.Add("X-Scan-Key", _config.Current.ScanApiKey);
        var anon = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        return (server, scan, anon, baseUrl);
    }

    private async Task<(string Token, string DeviceId)> PairAsync()
    {
        var body = JsonSerializer.Serialize(new
        {
            ticket = _server.Ticket.Current,
            device = "Тест E2E",
            platform = "android",
        });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "pair") { Content = content };
        request.Headers.Add("X-Device-Id", "e2e-phone");
        var response = await _anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("token").GetString()!, "e2e-phone");
    }

    private HttpClient Phone(string token, string deviceId)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Device-Id", deviceId);
        return client;
    }

    [Fact]
    public async Task PhoneRequest_OneCGetsIt_ResultArrives_AndSurvivesBridgeRestart()
    {
        var (token, deviceId) = await PairAsync();
        using (var phone = Phone(token, deviceId))
        {
            var posted = await phone.PostAsJsonAsync("lookup", new
            {
                requests = new[]
                {
                    new { request_id = "e2e-1", code = "DEMO-QR-E2E", format = "QRCode", ts = "2026-12-08T10:00:00Z" },
                },
            });
            Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode);
        }

        // Mock 1С: long-poll, поиск, ответ пачкой.
        using (var doc = JsonDocument.Parse(await _scan.GetStringAsync("scan/lookup/next?after=0&wait=1&limit=50")))
        {
            var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal("e2e-1", item.GetProperty("request_id").GetString());
            Assert.Equal("DEMO-QR-E2E", item.GetProperty("code").GetString());
        }

        var results = await _scan.PostAsJsonAsync("scan/lookup/results", new
        {
            results = new object[]
            {
                new
                {
                    request_id = "e2e-1",
                    status = "ready",
                    found = true,
                    title = "Демо-товар E2E",
                    updated_at = "2026-12-08T10:00:05Z",
                    ttl_seconds = 86400,
                    fields = new[]
                    {
                        new { label = "Артикул", value = "A-E2E-1", group = "Основное" },
                    },
                },
            },
        });
        using (var doc = JsonDocument.Parse(await results.Content.ReadAsStringAsync()))
            Assert.Equal(1, doc.RootElement.GetProperty("accepted").GetInt32());

        using (var phone = Phone(token, deviceId))
        {
            var polled = await phone.PostAsJsonAsync("lookup/poll", new { ids = new[] { "e2e-1" }, wait = 20 });
            using var doc = JsonDocument.Parse(await polled.Content.ReadAsStringAsync());
            var card = Assert.Single(doc.RootElement.GetProperty("results").EnumerateArray());
            Assert.Equal("Демо-товар E2E", card.GetProperty("title").GetString());
            Assert.Equal("A-E2E-1", card.GetProperty("fields")[0].GetProperty("value").GetString());
        }

        // Рестарт Bridge: запрос и карточка восстанавливаются из lookup-queue.json.
        _scan.Dispose();
        _anon.Dispose();
        _server.Dispose();
        await Task.Delay(100);
        (_server, _scan, _anon, _baseUrl) = StartServer();

        using (var phone = Phone(token, deviceId))
        {
            var polled = await phone.PostAsJsonAsync("lookup/poll", new { ids = new[] { "e2e-1" }, wait = 0 });
            using var doc = JsonDocument.Parse(await polled.Content.ReadAsStringAsync());
            var card = Assert.Single(doc.RootElement.GetProperty("results").EnumerateArray());
            Assert.Equal("Демо-товар E2E", card.GetProperty("title").GetString());

            // Повторная отправка результата не создаёт второй карточки.
            var duplicate = await _scan.PostAsJsonAsync("scan/lookup/results", new
            {
                results = new[] { new { request_id = "e2e-1", status = "ready", found = true, title = "Дубль" } },
            });
            using var dup = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync());
            Assert.Equal(0, dup.RootElement.GetProperty("accepted").GetInt32());

            var again = await phone.PostAsJsonAsync("lookup/poll", new { ids = new[] { "e2e-1" }, wait = 0 });
            using var againDoc = JsonDocument.Parse(await again.Content.ReadAsStringAsync());
            Assert.Single(againDoc.RootElement.GetProperty("results").EnumerateArray());
        }

        // 1С больше не получает закрытый запрос.
        using (var doc = JsonDocument.Parse(await _scan.GetStringAsync("scan/lookup/next?after=0&wait=0&limit=50")))
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());

        // Код и содержимое карточки не попадают в журнал.
        var journal = string.Join("\n", _log.Tail(400));
        Assert.DoesNotContain("DEMO-QR-E2E", journal);
        Assert.DoesNotContain("Демо-товар E2E", journal);
        Assert.DoesNotContain("A-E2E-1", journal);
    }
}
