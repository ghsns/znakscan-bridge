using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// HTTP-создание задания-сбора (<c>GET /scan/info</c>, <c>POST /scan/task</c>).
/// Тесты намеренно запускают <see cref="TaskStore"/> с обычным <c>StableAge</c>
/// (1,5 с): ответ 201 не должен зависеть от того, успел ли watcher просканировать In.
/// </summary>
public sealed class ScanTaskApiTests : IDisposable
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

    public ScanTaskApiTests()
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
            log: _log);
        _server = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { _baseUrl },
            Version = "1.3.15",
            AdminToken = "admin-test-token",
        });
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

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private Task<HttpResponseMessage> PostTaskAsync(object body) => _client.PostAsJsonAsync("scan/task", body);

    private Task<HttpResponseMessage> PostRawAsync(string raw) =>
        _client.PostAsync("scan/task", new StringContent(raw, Encoding.UTF8, "application/json"));

    private string[] CollectFiles() =>
        Directory.GetFiles(_tasks.InDir, "collect_*.json", SearchOption.TopDirectoryOnly);

    // ---------- GET /scan/info ----------

    [Fact]
    public async Task Info_ReturnsPathsPortVersionAndRelayFlags()
    {
        using var doc = await JsonAsync(await _client.GetAsync("scan/info"));
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("1.3.15", root.GetProperty("version").GetString());
        Assert.Equal(_tasks.InDir, root.GetProperty("in_dir").GetString());
        Assert.Equal(_tasks.OutDir, root.GetProperty("out_dir").GetString());
        Assert.Equal(_tasks.ProcessedDir, root.GetProperty("processed_dir").GetString());
        Assert.Equal(_config.Current.Port, root.GetProperty("port").GetInt32());

        var relay = root.GetProperty("relay");
        Assert.False(relay.GetProperty("enabled").GetBoolean());
        Assert.False(relay.GetProperty("configured").GetBoolean());

        // No secret may leak, even by an unexpected name.
        var text = await (await _client.GetAsync("scan/info")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(_config.Current.ScanApiKey, text);
    }

    [Fact]
    public async Task Info_ReflectsRelayConfigChanges()
    {
        _config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelayBridgeKey = "bridge-key-for-test";
        });

        using var doc = await JsonAsync(await _client.GetAsync("scan/info"));
        var relay = doc.RootElement.GetProperty("relay");
        Assert.True(relay.GetProperty("enabled").GetBoolean());
        Assert.True(relay.GetProperty("configured").GetBoolean());

        var text = await (await _client.GetAsync("scan/info")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("bridge-key-for-test", text);
    }

    [Fact]
    public async Task Info_ConfiguredForV2SessionWithoutLeakingSecrets()
    {
        var pair = RelayCrypto.CreateKeyPair();
        var token = "v2." + new string('c', 32) + ".top-secret-token";
        _config.Update(c =>
        {
            c.RelayBridgeKey = "";
            c.RelaySessions.Add(new RelaySession
            {
                Sid = new string('c', 32),
                Token = token,
                PublicKey = pair.PublicKey,
                PrivateKey = pair.PrivateKey,
            });
        });

        var text = await (await _client.GetAsync("scan/info")).Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        var relay = doc.RootElement.GetProperty("relay");
        Assert.False(relay.GetProperty("enabled").GetBoolean());
        Assert.True(relay.GetProperty("configured").GetBoolean());

        Assert.DoesNotContain(token, text);
        Assert.DoesNotContain(pair.PrivateKey, text);
        Assert.DoesNotContain("privateKey", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Info_AndTask_WithoutKey_Return401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _anon.GetAsync("scan/info")).StatusCode);

        var response = await _anon.PostAsync("scan/task",
            new StringContent("{\"request_id\":\"УПД-1\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(CollectFiles());
    }

    // ---------- GET /scan/settings ----------

    [Fact]
    public async Task Settings_LegacyOneCRequest_WithoutBrowserHeaders_ReturnsTheKey()
    {
        // Existing 1С extension sends GET /scan/settings with Accept: application/json
        // and no Origin/Sec-Fetch-*. It must keep working (known local-process tradeoff).
        using (var request = new HttpRequestMessage(HttpMethod.Get, "scan/settings"))
        {
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal(_config.Current.ScanApiKey, doc.RootElement.GetProperty("scan_key").GetString());
        }

        // A plain loopback request without any browser headers is the same legacy path.
        var bare = await _anon.GetAsync("scan/settings");
        Assert.Equal(HttpStatusCode.OK, bare.StatusCode);
        using var bareDoc = await JsonAsync(bare);
        Assert.Equal(_config.Current.ScanApiKey, bareDoc.RootElement.GetProperty("scan_key").GetString());
    }

    [Fact]
    public async Task Settings_BrowserHeadersWithoutKey_AreForbiddenAndDoNotLeakTheKey()
    {
        var port = new Uri(_baseUrl).Port;
        var cases = new[]
        {
            new KeyValuePair<string, string>("Origin", $"http://127.0.0.1:{port}"),
            new KeyValuePair<string, string>("Sec-Fetch-Site", "same-origin"),
            new KeyValuePair<string, string>("Sec-Fetch-Mode", "navigate"),
            new KeyValuePair<string, string>("Referer", $"http://127.0.0.1:{port}/"),
            new KeyValuePair<string, string>("User-Agent", "Mozilla/5.0 (Windows NT 10.0) Chrome/120.0 Safari/537.36"),
            new KeyValuePair<string, string>("Accept", "text/html,application/xhtml+xml"),
        };

        foreach (var header in cases)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "scan/settings");
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(_config.Current.ScanApiKey, text);
        }

        // Explicitly wrong key is 401 and also never falls back to legacy mode.
        using (var wrong = new HttpRequestMessage(HttpMethod.Get, "scan/settings"))
        {
            wrong.Headers.Add("X-Scan-Key", "wrong-key-1234567890");
            var response = await _anon.SendAsync(wrong);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.DoesNotContain(_config.Current.ScanApiKey, await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Settings_ReturnTheScanKeyAndFoldersOnLoopbackWithKey()
    {
        using var doc = await JsonAsync(await _client.GetAsync("scan/settings"));
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(_config.Current.Port, root.GetProperty("port").GetInt32());
        Assert.Equal(_config.Current.ScanApiKey, root.GetProperty("scan_key").GetString());
        Assert.Equal(_tasks.InDir, root.GetProperty("in_dir").GetString());
        Assert.Equal(_tasks.OutDir, root.GetProperty("out_dir").GetString());
        Assert.Equal(_tasks.ProcessedDir, root.GetProperty("processed_dir").GetString());
    }

    [Fact]
    public async Task Settings_AdminTokenIsAlsoAccepted()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "scan/settings");
        request.Headers.Add("X-Admin-Token", "admin-test-token");
        var response = await _anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal(_config.Current.ScanApiKey, doc.RootElement.GetProperty("scan_key").GetString());
    }

    [Fact]
    public async Task Settings_AreRefusedFromNonLoopback()
    {
        _server.TreatAsNonLoopbackForTests = true;
        try
        {
            var response = await _anon.GetAsync("scan/settings");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain(
                _config.Current.ScanApiKey,
                await response.Content.ReadAsStringAsync());
        }
        finally
        {
            _server.TreatAsNonLoopbackForTests = false;
        }
    }

    [Fact]
    public async Task Settings_RejectsForeignHostOriginAndCrossSiteFetch()
    {
        var port = new Uri(_baseUrl).Port;

        using (var request = new HttpRequestMessage(HttpMethod.Get, "scan/settings"))
        {
            request.Headers.Host = "evil.example";
            request.Headers.Add("X-Scan-Key", _config.Current.ScanApiKey);
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("bad_host", doc.RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain(_config.Current.ScanApiKey, await response.Content.ReadAsStringAsync());
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, "scan/settings"))
        {
            request.Headers.Add("X-Scan-Key", _config.Current.ScanApiKey);
            request.Headers.Add("Origin", "https://evil.example");
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("bad_origin", doc.RootElement.GetProperty("error").GetString());
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, "scan/settings"))
        {
            request.Headers.Add("X-Scan-Key", _config.Current.ScanApiKey);
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("cross_origin", doc.RootElement.GetProperty("error").GetString());
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, "scan/settings"))
        {
            request.Headers.Add("X-Scan-Key", _config.Current.ScanApiKey);
            request.Headers.Add("Origin", $"http://127.0.0.1:{port}");
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task Settings_AllowGetOnly()
    {
        var response = await _anon.PostAsync("scan/settings",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    // ---------- POST /scan/task ----------

    [Fact]
    public async Task Task_CreatesAtomicFileAndCollectPackage()
    {
        var response = await PostTaskAsync(new
        {
            type = "collect",
            request_id = "УПД-123",
            title = "Приёмка 02.12",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = await JsonAsync(response);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("УПД-123", root.GetProperty("request_id").GetString());
        var file = root.GetProperty("file").GetString();
        Assert.NotNull(file);
        Assert.Matches(@"^collect_УПД-123_\d{8}-\d{6}(-\d+)?\.json$", file);
        var packageId = root.GetProperty("package_id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(packageId));
        Assert.True(root.TryGetProperty("created_at", out _));

        // File content is exactly what 1С may write by hand.
        var path = Path.Combine(_tasks.InDir, file!);
        Assert.True(File.Exists(path));
        using var body = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("collect", body.RootElement.GetProperty("type").GetString());
        Assert.Equal("УПД-123", body.RootElement.GetProperty("request_id").GetString());
        Assert.Equal("Приёмка 02.12", body.RootElement.GetProperty("title").GetString());

        // No temp leftovers from the atomic write.
        Assert.Empty(Directory.GetFiles(_tasks.InDir, ".tmp*", SearchOption.TopDirectoryOnly));

        var package = Assert.Single(_tasks.GetTasks());
        Assert.Equal(packageId, package.Id);
        Assert.Equal(file, package.File);
        Assert.Equal(TaskKind.Collect, package.Kind);
        Assert.Equal("УПД-123", package.RequestId);
        Assert.Equal("Приёмка 02.12", package.Title);
        Assert.Equal(PackageStatus.Pending, package.Status);
    }

    [Fact]
    public async Task Task_TypeIsOptional()
    {
        var response = await PostTaskAsync(new { request_id = "без-типа" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        using var doc = await JsonAsync(response);
        var path = Path.Combine(_tasks.InDir, doc.RootElement.GetProperty("file").GetString()!);
        using var body = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("collect", body.RootElement.GetProperty("type").GetString());
        Assert.False(body.RootElement.TryGetProperty("title", out _));
    }

    [Fact]
    public async Task Task_SameRequestWhileActive_Returns409()
    {
        var first = await PostTaskAsync(new { request_id = "УПД-409", title = "Первый" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var firstDoc = await JsonAsync(first);
        var packageId = firstDoc.RootElement.GetProperty("package_id").GetString();

        var second = await PostTaskAsync(new { request_id = "УПД-409", title = "Второй" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        using var secondDoc = await JsonAsync(second);
        Assert.Equal("request_active", secondDoc.RootElement.GetProperty("error").GetString());
        Assert.Equal("УПД-409", secondDoc.RootElement.GetProperty("request_id").GetString());
        Assert.Equal(packageId, secondDoc.RootElement.GetProperty("package_id").GetString());

        // The second request leaves no file behind.
        Assert.Single(CollectFiles());
        Assert.Single(_tasks.GetTasks());

        // Once the package is finished the same request id may be created again.
        Assert.Equal(AckStatus.Ok, _tasks.Ack(packageId!).Status);
        var third = await PostTaskAsync(new { request_id = "УПД-409" });
        Assert.Equal(HttpStatusCode.Created, third.StatusCode);
        using var thirdDoc = await JsonAsync(third);
        Assert.NotEqual(packageId, thirdDoc.RootElement.GetProperty("package_id").GetString());
    }

    [Fact]
    public async Task Task_FileChannelStillSeesTheSamePackage()
    {
        var response = await PostTaskAsync(new { request_id = "УПД-сбор", title = "Сбор" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = await JsonAsync(response);
        var file = doc.RootElement.GetProperty("file").GetString()!;
        var packageId = doc.RootElement.GetProperty("package_id").GetString()!;

        // The watcher's own scan (stable file, stable age) must keep the same id and
        // must not create a second package for the same file.
        await Task.Delay(1700);
        var tasks = _tasks.GetTasks();
        var package = Assert.Single(tasks);
        Assert.Equal(packageId, package.Id);
        Assert.Equal(file, package.File);
        Assert.Equal(TaskKind.Collect, package.Kind);
        Assert.Equal("УПД-сбор", package.RequestId);
    }

    [Fact]
    public async Task Task_TwoDifferentRequestsGetDifferentFiles()
    {
        var a = await PostTaskAsync(new { request_id = "A-1" });
        var b = await PostTaskAsync(new { request_id = "A-1", title = "другой" });
        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, b.StatusCode);

        var c = await PostTaskAsync(new { request_id = "A-2" });
        Assert.Equal(HttpStatusCode.Created, c.StatusCode);

        using var cDoc = await JsonAsync(c);
        var cFile = cDoc.RootElement.GetProperty("file").GetString()!;
        var aFile = (await JsonAsync(a)).RootElement.GetProperty("file").GetString()!;
        Assert.NotEqual(aFile, cFile);
        Assert.Equal(2, CollectFiles().Length);
    }

    [Fact]
    public async Task Task_EmptyAndBrokenBody_Return400()
    {
        var empty = await _client.PostAsync("scan/task", new ByteArrayContent(Array.Empty<byte>()));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        using (var doc = await JsonAsync(empty))
            Assert.Equal("empty_body", doc.RootElement.GetProperty("error").GetString());

        var broken = await PostRawAsync("{not json");
        Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
        using (var doc = await JsonAsync(broken))
            Assert.Equal("bad_json", doc.RootElement.GetProperty("error").GetString());

        var array = await PostRawAsync("[1,2,3]");
        Assert.Equal(HttpStatusCode.BadRequest, array.StatusCode);
        using (var doc = await JsonAsync(array))
            Assert.Equal("bad_json", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Task_UnsupportedType_Returns400()
    {
        var response = await PostTaskAsync(new { type = "other", request_id = "УПД-1" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("unsupported_type", doc.RootElement.GetProperty("error").GetString());
        Assert.Empty(CollectFiles());

        var number = await PostTaskAsync(new { type = 42, request_id = "УПД-1" });
        Assert.Equal(HttpStatusCode.BadRequest, number.StatusCode);
        using var numberDoc = await JsonAsync(number);
        Assert.Equal("unsupported_type", numberDoc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Task_MissingOrBadRequestId_Returns400()
    {
        var missing = await PostTaskAsync(new { title = "без id" });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var doc = await JsonAsync(missing))
            Assert.Equal("request_id_required", doc.RootElement.GetProperty("error").GetString());

        var blank = await PostTaskAsync(new { request_id = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        using (var doc = await JsonAsync(blank))
            Assert.Equal("request_id_required", doc.RootElement.GetProperty("error").GetString());

        foreach (var bad in new[] { "../УПД-1", "УПД/1", @"УПД\1", "УПД..1", "УПД 1", "УПД\u00011" })
        {
            var response = await PostTaskAsync(new { request_id = bad });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("bad_request_id", doc.RootElement.GetProperty("error").GetString());
        }

        var tooLong = await PostTaskAsync(new { request_id = new string('Ж', 65) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        using var longDoc = await JsonAsync(tooLong);
        Assert.Equal("bad_request_id", longDoc.RootElement.GetProperty("error").GetString());

        Assert.Empty(CollectFiles());
    }

    [Fact]
    public async Task Task_TitleIsTrimmedAndControlCharsRemoved()
    {
        var response = await PostTaskAsync(new
        {
            request_id = "УПД-заголовок",
            title = "  Приёмка\u0001\t 02.12  ",
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        using var doc = await JsonAsync(response);
        var package = Assert.Single(_tasks.GetTasks());
        Assert.Equal("Приёмка 02.12", package.Title);

        var path = Path.Combine(_tasks.InDir, doc.RootElement.GetProperty("file").GetString()!);
        using var body = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("Приёмка 02.12", body.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Task_TitleLongerThan128_Returns400()
    {
        var response = await PostTaskAsync(new
        {
            request_id = "УПД-длинный",
            title = new string('Я', 129),
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("title_too_long", doc.RootElement.GetProperty("error").GetString());
        Assert.Empty(CollectFiles());
    }

    [Fact]
    public async Task Task_BodyLargerThan64Kb_Returns413()
    {
        var huge = "{\"request_id\":\"" + new string('x', 65 * 1024) + "\"}";
        var response = await PostRawAsync(huge);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("payload_too_large", doc.RootElement.GetProperty("error").GetString());
        Assert.Empty(CollectFiles());
    }

    [Fact]
    public async Task Task_WrongMethod_Returns405()
    {
        // GET is supported now, but requires request_id.
        var get = await _client.GetAsync("scan/task");
        Assert.Equal(HttpStatusCode.BadRequest, get.StatusCode);

        var response = await _client.PutAsync("scan/task",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);

        var info = await _client.PostAsync("scan/info", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, info.StatusCode);
    }
}
