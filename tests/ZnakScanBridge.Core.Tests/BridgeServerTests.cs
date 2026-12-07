using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class BridgeServerTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly BridgeServer _server;
    private readonly HttpClient _client;
    private readonly HttpClient _anon;
    private readonly int _port;
    private readonly string _baseUrl;
    private readonly string _inDir;
    private readonly string _testToken;

    public BridgeServerTests()
    {
        _port = TestFiles.FreeTcpPort();
        _baseUrl = $"http://127.0.0.1:{_port}/";
        _config = new ConfigStore(_temp.Combine("config.json"), _temp.Path);
        _config.Load();
        _inDir = _config.Current.InDir;

        // The API is protected by per-device tokens only; the test acts as one phone.
        var phone = _config.PairDevice("test-phone", "TestPhone", "127.0.0.1", "test-agent", "test");
        _testToken = phone.Token;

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
        });

        Assert.True(_server.Start(), _server.LastError);

        _client = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(20) };
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _testToken);
        _anon = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(20) };
    }

    private string WriteTask(string name = "task001.csv", string content = "code,value\r\n123,ok\r\n")
    {
        var path = Path.Combine(_inDir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-2));
        return path;
    }

    private string AddPhone(string deviceId, string name) =>
        _config.PairDevice(deviceId, name, "127.0.0.1", "test-agent", "test").Token;

    private static HttpRequestMessage AuthRequest(HttpMethod method, string path, string token, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text);
    }

    [Fact]
    public async Task Health_WorksWithoutToken()
    {
        var response = await _anon.GetAsync("health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = await JsonAsync(response);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("test", doc.RootElement.GetProperty("version").GetString());
        // API compatibility: the /health name field is not the user-facing name.
        Assert.Equal(BridgeInfo.ProductName, doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task RootPage_ShowsHumanProductName_NotInternalOne()
    {
        var html = await _anon.GetStringAsync("");
        Assert.Contains(BridgeInfo.UiProductName, html);
        Assert.DoesNotContain(BridgeInfo.ProductName, html);
    }

    [Fact]
    public async Task Api_WithoutToken_Returns401()
    {
        foreach (var path in new[] { "status", "tasks", "task", "result" })
        {
            var response = path == "result"
                ? await _anon.PostAsync("result", new StringContent(""))
                : await _anon.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var bad = new HttpRequestMessage(HttpMethod.Get, "status");
        bad.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token-1234567890");
        var badResponse = await _client.SendAsync(bad);
        Assert.Equal(HttpStatusCode.Unauthorized, badResponse.StatusCode);
    }

    [Fact]
    public async Task Pair_WithTicket_IssuesDeviceToken_AndNeverEchoesAnotherToken()
    {
        var ticket = _server.Ticket.Current;
        var body = JsonSerializer.Serialize(new { ticket, device = "Pixel 7", platform = "android" });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        var response = await _anon.PostAsync("pair", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ticket, text);
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("Pixel 7", doc.RootElement.GetProperty("device").GetProperty("name").GetString());
        Assert.False(doc.RootElement.GetProperty("device").TryGetProperty("token_kind", out _));

        var deviceToken = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(deviceToken));
        Assert.NotEqual(_testToken, deviceToken);

        var pair = _config.Current.PairedDevices.Single(d => d.Name == "Pixel 7");
        Assert.Equal("Pixel 7", pair.Name);
        Assert.StartsWith(DeviceTokens.HashPrefix, pair.TokenHash);
        Assert.DoesNotContain(deviceToken!, pair.TokenHash);

        // The QR rotates right after a successful pairing: the used ticket dies.
        Assert.NotEqual(ticket, _server.Ticket.Current);
    }

    [Fact]
    public async Task Pair_WithSameTicketTwice_Is410AndIssuesNoSecondToken()
    {
        var ticket = _server.Ticket.Current;
        using var first = new StringContent(
            JsonSerializer.Serialize(new { ticket, device = "Pixel 7" }), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _anon.PostAsync("pair", first)).StatusCode);

        using var second = new StringContent(
            JsonSerializer.Serialize(new { ticket, device = "Copycat" }), Encoding.UTF8, "application/json");
        var response = await _anon.PostAsync("pair", second);

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("pair_ticket_used", doc.RootElement.GetProperty("error").GetString());
        Assert.Contains("обновите QR", doc.RootElement.GetProperty("detail").GetString());
        // Only the phone that scanned first is registered.
        Assert.Single(_config.Current.PairedDevices, d => d.Name == "Pixel 7");
        Assert.DoesNotContain(_config.Current.PairedDevices, d => d.Name == "Copycat");
    }

    [Fact]
    public async Task Pair_WithExpiredTicket_Is410()
    {
        var port = TestFiles.FreeTcpPort();
        var prefix = $"http://127.0.0.1:{port}/";
        var clock = new TestClock();
        using var ticket = new PairingTicket(TimeSpan.FromMinutes(5), clock, autoRotate: false);
        using var server = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { prefix },
            Version = "test",
        }, pairingTicket: ticket);
        Assert.True(server.Start(), server.LastError);

        var old = ticket.Current;
        clock.Advance(TimeSpan.FromMinutes(6));

        using var client = new HttpClient { BaseAddress = new Uri(prefix), Timeout = TimeSpan.FromSeconds(10) };
        using var content = new StringContent(
            JsonSerializer.Serialize(new { ticket = old, device = "LatePhone" }),
            Encoding.UTF8, "application/json");
        var response = await client.PostAsync("pair", content);

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("pair_ticket_expired", doc.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain(_config.Current.PairedDevices, d => d.Name == "LatePhone");
    }

    [Fact]
    public async Task Pair_WithUnknownTicket_Is403()
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new { ticket = "pt1_not-a-ticket-from-this-bridge" }),
            Encoding.UTF8, "application/json");
        var response = await _anon.PostAsync("pair", content);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("invalid_ticket", doc.RootElement.GetProperty("error").GetString());
        Assert.Single(_config.Current.PairedDevices);
    }

    [Fact]
    public async Task Pair_WithoutTicketOrCode_IsRejected()
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new { device = "OldPhone" }), Encoding.UTF8, "application/json");

        var response = await _anon.PostAsync("pair", content);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("invalid_token", doc.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain(_config.Current.PairedDevices, d => d.Name == "OldPhone");
    }

    [Fact]
    public async Task Pair_WithUnknownToken_IsRejected()
    {
        using var content = new StringContent("{\"token\":\"wrong-token-12345678901234567890\"}",
            Encoding.UTF8, "application/json");
        var response = await _anon.PostAsync("pair", content);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("invalid_token", doc.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain(_config.Current.PairedDevices, d => d.Name == "OldPhone");
    }

    [Fact]
    public async Task Pair_GetJson_ReturnsDevice()
    {
        var url = $"pair?c={Uri.EscapeDataString(_server.Ticket.Current)}&format=json&device=JsonPhone";
        var response = await _anon.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = await JsonAsync(response);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("JsonPhone", doc.RootElement.GetProperty("device").GetProperty("name").GetString());
        Assert.Single(_config.Current.PairedDevices, d => d.Name == "JsonPhone");
    }

    [Fact]
    public async Task Pair_GetBrowserPage_DoesNotSpendTheTicket()
    {
        var ticket = _server.Ticket.Current;
        var page = await _anon.GetAsync($"pair?c={Uri.EscapeDataString(ticket)}&format=html");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("одноразов", await page.Content.ReadAsStringAsync());
        Assert.Single(_config.Current.PairedDevices);

        // The same ticket still pairs the phone afterwards.
        using var content = new StringContent(
            JsonSerializer.Serialize(new { ticket, device = "ScannerPhone" }),
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _anon.PostAsync("pair", content)).StatusCode);
        Assert.Contains(_config.Current.PairedDevices, d => d.Name == "ScannerPhone");
    }

    [Fact]
    public async Task ReissuedCode_InvalidatesOldQrAndToken()
    {
        var oldTicket = _server.Ticket.Current;
        var oldPair = await _anon.GetAsync(
            $"pair?c={Uri.EscapeDataString(oldTicket)}&format=json&device=OldPhone");
        Assert.Equal(HttpStatusCode.OK, oldPair.StatusCode);
        Assert.Contains(_config.Current.PairedDevices, d => d.Name == "OldPhone");

        // The ticket burned on success: a photo of the QR is useless now.
        var oldQr = await _anon.GetAsync($"pair?c={Uri.EscapeDataString(oldTicket)}&format=json");
        Assert.Equal(HttpStatusCode.Gone, oldQr.StatusCode);

        _config.ResetPairing();

        // _client still carries the old bearer token.
        var oldApi = await _client.GetAsync("status");
        Assert.Equal(HttpStatusCode.Unauthorized, oldApi.StatusCode);

        var newPair = await _anon.GetAsync(
            $"pair?c={Uri.EscapeDataString(_server.Ticket.Current)}&format=json&device=NewPhone");
        Assert.Equal(HttpStatusCode.OK, newPair.StatusCode);
        Assert.Contains(_config.Current.PairedDevices, d => d.Name == "NewPhone");
        Assert.DoesNotContain(_config.Current.PairedDevices, d => d.Name == "OldPhone");
    }

    [Fact]
    public async Task PairByCode_ReturnsDeviceTokenAndRegistersDevice()
    {
        var code = _server.PairCode.Current;
        using var content = new StringContent(
            JsonSerializer.Serialize(new { code, device = "CodePhone", platform = "android" }),
            Encoding.UTF8, "application/json");

        var response = await _anon.PostAsync("pair", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = await JsonAsync(response);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        var pair = _config.Current.PairedDevices.Single(d => d.Name == "CodePhone");
        Assert.Equal("CodePhone", pair.Name);
        Assert.True(DeviceTokens.Verify(pair.TokenHash, token));

        var statusRequest = new HttpRequestMessage(HttpMethod.Get, "status");
        statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var status = await _anon.SendAsync(statusRequest);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
    }

    [Fact]
    public async Task PairByCode_WrongCode_IsRejected()
    {
        var wrong = _server.PairCode.Current == "000000" ? "111111" : "000000";
        using var content = new StringContent(
            JsonSerializer.Serialize(new { code = wrong, device = "WrongPhone" }),
            Encoding.UTF8, "application/json");

        var response = await _anon.PostAsync("pair", content);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("invalid_code", doc.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain(_config.Current.PairedDevices, d => d.Name == "WrongPhone");
    }

    [Fact]
    public async Task PairByCode_IsRateLimitedAfterFiveFailures()
    {
        var wrong = _server.PairCode.Current == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++)
        {
            using var content = new StringContent(
                JsonSerializer.Serialize(new { code = wrong }),
                Encoding.UTF8, "application/json");
            var response = await _anon.PostAsync("pair", content);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        using var blockedContent = new StringContent(
            JsonSerializer.Serialize(new { code = _server.PairCode.Current }),
            Encoding.UTF8, "application/json");
        var blocked = await _anon.PostAsync("pair", blockedContent);
        Assert.Equal((HttpStatusCode)429, blocked.StatusCode);
    }

    [Fact]
    public async Task PairByCode_RotationInvalidatesOldCode()
    {
        var oldCode = _server.PairCode.Current;
        using var first = new StringContent(
            JsonSerializer.Serialize(new { code = oldCode, device = "OldCodePhone" }),
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _anon.PostAsync("pair", first)).StatusCode);

        var newCode = _server.PairCode.Rotate();
        Assert.NotEqual(oldCode, newCode);

        using var oldContent = new StringContent(
            JsonSerializer.Serialize(new { code = oldCode, device = "OldCodePhone2" }),
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Forbidden, (await _anon.PostAsync("pair", oldContent)).StatusCode);

        using var newContent = new StringContent(
            JsonSerializer.Serialize(new { code = newCode, device = "NewCodePhone" }),
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _anon.PostAsync("pair", newContent)).StatusCode);
        Assert.Contains(_config.Current.PairedDevices, d => d.Name == "NewCodePhone");
    }

    [Fact]
    public async Task Revoke_ReleasesTasksClaimedByThatPhone()
    {
        WriteTask("taskRevoke.csv");
        var id = Assert.Single(_tasks.GetTasks()).Id;

        // Pair the phone so «Отозвать» has a record and its operator name is known.
        string phoneToken;
        using (var pairBody = new StringContent(
                   JsonSerializer.Serialize(new
                   {
                       ticket = _server.Ticket.Current,
                       device = "Приёмка Иван",
                       platform = "android",
                   }),
                   Encoding.UTF8,
                   "application/json"))
        using (var pairRequest = new HttpRequestMessage(HttpMethod.Post, "pair") { Content = pairBody })
        {
            pairRequest.Headers.Add("X-Device-Id", "phone-revoke");
            var pairResponse = await _anon.SendAsync(pairRequest);
            Assert.Equal(HttpStatusCode.OK, pairResponse.StatusCode);
            using var pairDoc = await JsonAsync(pairResponse);
            phoneToken = pairDoc.RootElement.GetProperty("token").GetString()!;
        }

        using var claimRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/claim");
        claimRequest.Headers.Add("X-Device-Id", "phone-revoke");
        claimRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneToken);
        claimRequest.Content = new StringContent(
            JsonSerializer.Serialize(new { device = "Приёмка Иван" }),
            Encoding.UTF8,
            "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _anon.SendAsync(claimRequest)).StatusCode);

        using var revoke = await _client.PostAsync("devices/phone-revoke/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        using var revokeDoc = await JsonAsync(revoke);
        Assert.Equal(1, revokeDoc.RootElement.GetProperty("released_tasks").GetInt32());

        // The queue must not hang for the claim TTL: the package is free again.
        using var listDoc = JsonDocument.Parse(await _client.GetStringAsync("tasks"));
        var listed = Assert.Single(listDoc.RootElement.GetProperty("tasks").EnumerateArray());
        Assert.Equal("pending", listed.GetProperty("status").GetString());
    }

    [Fact]
    public async Task FullQueueFlow_ClaimResultAck_AndNoReprocessing()
    {
        var content = "code,value\r\n111,ok\r\n";
        var taskPath = WriteTask("task001.csv", content);
        var phoneA = AddPhone("phone-A", "Phone A");
        var phoneB = AddPhone("phone-B", "Phone B");

        // List
        var listResponse = await _client.GetAsync("tasks");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listDoc = await JsonAsync(listResponse);
        var tasks = listDoc.RootElement.GetProperty("tasks");
        Assert.Equal(1, tasks.GetArrayLength());
        var task = tasks[0];
        var id = task.GetProperty("id").GetString()!;
        Assert.Equal("task001.csv", task.GetProperty("file").GetString());
        Assert.Equal(TestFiles.Sha256Hex(content), task.GetProperty("sha256").GetString());
        Assert.Equal("pending", task.GetProperty("status").GetString());

        // Claim by phone A
        using var claimRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/claim");
        claimRequest.Headers.Add("X-Device-Id", "phone-A");
        claimRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
        var claimResponse = await _anon.SendAsync(claimRequest);
        Assert.Equal(HttpStatusCode.OK, claimResponse.StatusCode);
        using var claimDoc = await JsonAsync(claimResponse);
        Assert.Equal("claimed", claimDoc.RootElement.GetProperty("status").GetString());
        Assert.True(claimDoc.RootElement.GetProperty("ttl_seconds").GetInt32() >= 600);

        // Phone B cannot take it
        using var claimBRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/claim");
        claimBRequest.Headers.Add("X-Device-Id", "phone-B");
        claimBRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneB);
        var claimBResponse = await _anon.SendAsync(claimBRequest);
        Assert.Equal(HttpStatusCode.Conflict, claimBResponse.StatusCode);
        using var claimBDoc = await JsonAsync(claimBResponse);
        Assert.Equal("already_claimed", claimBDoc.RootElement.GetProperty("error").GetString());

        // Result bound to task id
        var resultBytes = Encoding.UTF8.GetBytes("code,result\r\n123,ok\r\n");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(id), "task_id");
        var filePart = new ByteArrayContent(resultBytes);
        filePart.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(filePart, "file", "result.csv");

        var resultResponse = await _client.PostAsync($"result?task_id={id}", form);
        Assert.Equal(HttpStatusCode.OK, resultResponse.StatusCode);
        using var resultDoc = await JsonAsync(resultResponse);
        Assert.True(resultDoc.RootElement.GetProperty("saved").GetBoolean());
        Assert.Equal(id, resultDoc.RootElement.GetProperty("task_id").GetString());
        var savedPath = resultDoc.RootElement.GetProperty("path").GetString()!;
        Assert.True(File.Exists(savedPath));
        // The result contract adds `# task;` (and `# doc;` when the task has one);
        // the phone's data rows are kept as they are.
        var savedText = await File.ReadAllTextAsync(savedPath);
        Assert.StartsWith("# task;task001.csv", savedText);
        Assert.Contains("code,result\r\n123,ok\r\n", savedText);

        // Status includes result
        var statusResponse = await _client.GetAsync($"tasks/{id}/status");
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        using var statusDoc = await JsonAsync(statusResponse);
        Assert.NotEqual(JsonValueKind.Null, statusDoc.RootElement.GetProperty("result_received_at").ValueKind);
        Assert.Equal("claimed", statusDoc.RootElement.GetProperty("task").GetProperty("status").GetString());

        // Ack moves to Processed (same phone that claimed it)
        using (var ackRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/ack"))
        {
            ackRequest.Headers.Add("X-Device-Id", "phone-A");
            ackRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
            var ackResponse = await _anon.SendAsync(ackRequest);
            Assert.Equal(HttpStatusCode.OK, ackResponse.StatusCode);
            using var ackDoc = await JsonAsync(ackResponse);
            Assert.Equal("done", ackDoc.RootElement.GetProperty("status").GetString());
            var processedPath = ackDoc.RootElement.GetProperty("processed_path").GetString()!;
            Assert.True(File.Exists(processedPath));
            Assert.False(File.Exists(taskPath));
        }

        // Not offered again
        var listAfter = await _client.GetAsync("tasks");
        using var listAfterDoc = await JsonAsync(listAfter);
        Assert.Equal(0, listAfterDoc.RootElement.GetProperty("count").GetInt32());

        var statusAfter = await _client.GetAsync($"tasks/{id}/status");
        using var statusAfterDoc = await JsonAsync(statusAfter);
        Assert.Equal("done", statusAfterDoc.RootElement.GetProperty("task").GetProperty("status").GetString());

        // Idempotent ack
        using (var ackAgainRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/ack"))
        {
            ackAgainRequest.Headers.Add("X-Device-Id", "phone-A");
            ackAgainRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
            var ackAgain = await _anon.SendAsync(ackAgainRequest);
            Assert.Equal(HttpStatusCode.OK, ackAgain.StatusCode);
            using var ackAgainDoc = await JsonAsync(ackAgain);
            Assert.True(ackAgainDoc.RootElement.GetProperty("already_done").GetBoolean());
        }

        // No token leaked in status
        var fullStatus = await _client.GetStringAsync("status");
        Assert.DoesNotContain(_testToken, fullStatus);
    }

    [Fact]
    public async Task Claim_StoresDeviceName_AndReleaseFreesPackage()
    {
        WriteTask("taskName.csv", "a,b\r\n");
        var id = Assert.Single(_tasks.GetTasks()).Id;
        var phoneA = AddPhone("phone-A", "Phone A");

        const string encodedName = "%D0%9F%D1%80%D0%B8%D1%91%D0%BC%D0%BA%D0%B0+%D0%98%D0%B2%D0%B0%D0%BD";
        using var claimRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/claim");
        claimRequest.Headers.Add("X-Device-Id", "phone-A");
        claimRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
        claimRequest.Headers.TryAddWithoutValidation("X-Device-Name", encodedName);

        var claimResponse = await _anon.SendAsync(claimRequest);
        Assert.Equal(HttpStatusCode.OK, claimResponse.StatusCode);
        using var claimDoc = await JsonAsync(claimResponse);
        Assert.Equal("Приёмка Иван", claimDoc.RootElement.GetProperty("claimed_by_name").GetString());
        Assert.Equal("Приёмка Иван",
            claimDoc.RootElement.GetProperty("task").GetProperty("claimed_by_name").GetString());
        Assert.NotEqual(JsonValueKind.Null, claimDoc.RootElement.GetProperty("claimed_at").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, claimDoc.RootElement.GetProperty("claim_expires_at").ValueKind);

        var listResponse = await _client.GetAsync("tasks");
        using var listDoc = await JsonAsync(listResponse);
        var listed = Assert.Single(listDoc.RootElement.GetProperty("tasks").EnumerateArray());
        Assert.Equal("Приёмка Иван", listed.GetProperty("claimed_by_name").GetString());
        Assert.Equal("phone-A", listed.GetProperty("claimed_by").GetString());

        using (var releaseRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/release"))
        {
            releaseRequest.Headers.Add("X-Device-Id", "phone-A");
            releaseRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
            var releaseResponse = await _anon.SendAsync(releaseRequest);
            Assert.Equal(HttpStatusCode.OK, releaseResponse.StatusCode);
            using var releaseDoc = await JsonAsync(releaseResponse);
            Assert.False(releaseDoc.RootElement.GetProperty("already").GetBoolean());
            Assert.Equal("pending", releaseDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Приёмка Иван / phone-A", releaseDoc.RootElement.GetProperty("released_from").GetString());
            Assert.Equal("pending", releaseDoc.RootElement.GetProperty("task").GetProperty("status").GetString());
            Assert.False(releaseDoc.RootElement.GetProperty("task").TryGetProperty("claimed_by", out var releasedBy) &&
                         releasedBy.ValueKind != JsonValueKind.Null);
        }

        using (var releaseAgainRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/release"))
        {
            releaseAgainRequest.Headers.Add("X-Device-Id", "phone-A");
            releaseAgainRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
            var releaseAgain = await _anon.SendAsync(releaseAgainRequest);
            Assert.Equal(HttpStatusCode.OK, releaseAgain.StatusCode);
            using var releaseAgainDoc = await JsonAsync(releaseAgain);
            Assert.True(releaseAgainDoc.RootElement.GetProperty("already").GetBoolean());
        }

        using var claimBRequest = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/claim");
        claimBRequest.Headers.Add("X-Device-Id", "phone-B");
        claimBRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AddPhone("phone-B", "Phone B"));
        var claimBResponse = await _anon.SendAsync(claimBRequest);
        Assert.Equal(HttpStatusCode.OK, claimBResponse.StatusCode);
    }

    [Fact]
    public async Task Release_AfterResult_Returns409()
    {
        WriteTask("taskReleaseResult.csv");
        var id = Assert.Single(_tasks.GetTasks()).Id;
        var phoneA = AddPhone("phone-A", "Phone A");
        _tasks.Claim(id, "phone-A", "Приёмка Иван");
        _tasks.SaveResult(id, null, Encoding.UTF8.GetBytes("a,b\r\n"), "r.csv", "text/csv", "phone-A");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/release");
        request.Headers.Add("X-Device-Id", "phone-A");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
        var response = await _anon.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("result_received", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Ack_ByAnotherPhone_IsForbiddenAndDoesNotMoveFile()
    {
        var taskPath = WriteTask("taskAckOwner.csv");
        var id = Assert.Single(_tasks.GetTasks()).Id;
        var phoneA = AddPhone("phone-A", "Phone A");
        var phoneB = AddPhone("phone-B", "Phone B");
        _tasks.Claim(id, "phone-A", "Приёмка Иван");

        using (var foreign = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/ack"))
        {
            foreign.Headers.Add("X-Device-Id", "phone-B");
            foreign.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneB);
            foreign.Content = new StringContent("{\"delete\":true}", Encoding.UTF8, "application/json");
            var response = await _anon.SendAsync(foreign);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("not_owner", doc.RootElement.GetProperty("error").GetString());
        }

        Assert.True(File.Exists(taskPath), "a foreign ack must not move or delete the task file");
        var view = _tasks.GetTaskView(id)!;
        Assert.Equal("claimed", view.Status);
        Assert.Equal("phone-A", view.ClaimedBy);
        if (Directory.Exists(_config.Current.ProcessedDir))
            Assert.Empty(Directory.GetFiles(_config.Current.ProcessedDir));

        using var owner = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/ack");
        owner.Headers.Add("X-Device-Id", "phone-A");
        owner.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneA);
        Assert.Equal(HttpStatusCode.OK, (await _anon.SendAsync(owner)).StatusCode);
        Assert.False(File.Exists(taskPath));
    }

    [Fact]
    public async Task Release_ByAnotherPhone_IsForbiddenAndKeepsClaim()
    {
        WriteTask("taskReleaseOwner.csv");
        var id = Assert.Single(_tasks.GetTasks()).Id;
        var phoneB = AddPhone("phone-B", "Phone B");
        _tasks.Claim(id, "phone-A", "Приёмка Иван");

        using var foreign = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/release");
        foreign.Headers.Add("X-Device-Id", "phone-B");
        foreign.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneB);
        var response = await _anon.SendAsync(foreign);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("not_owner", doc.RootElement.GetProperty("error").GetString());
        var view = _tasks.GetTaskView(id)!;
        Assert.Equal("claimed", view.Status);
        Assert.Equal("phone-A", view.ClaimedBy);
    }

    [Fact]
    public async Task Ack_UnclaimedTask_IsRejectedWithoutMovingFile()
    {
        var taskPath = WriteTask("taskAckUnclaimed.csv");
        var id = Assert.Single(_tasks.GetTasks()).Id;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"tasks/{id}/ack");
        request.Content = new StringContent("{\"delete\":true}", Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("not_claimed", doc.RootElement.GetProperty("error").GetString());
        Assert.True(File.Exists(taskPath));
        Assert.Equal("pending", _tasks.GetTaskView(id)!.Status);
    }

    [Fact]
    public async Task LongPoll_ReturnsWhenNewTaskAppears()
    {
        var longPoll = _client.GetAsync("tasks?wait=5");
        await Task.Delay(300);

        WriteTask("taskLP.csv");
        _tasks.Refresh();

        var response = await longPoll.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);
        var files = doc.RootElement.GetProperty("tasks").EnumerateArray()
            .Select(t => t.GetProperty("file").GetString()).ToArray();
        Assert.Contains("taskLP.csv", files);
    }

    [Fact]
    public async Task Upload_RawFile_SanitizesNameAndWritesToOut()
    {
        var bytes = Encoding.UTF8.GetBytes("PNG-ish bytes");
        using var request = new HttpRequestMessage(HttpMethod.Post,
            "upload?name=" + Uri.EscapeDataString("../../passport 1.png"));
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var savedName = doc.RootElement.GetProperty("saved").GetString()!;
        var savedPath = doc.RootElement.GetProperty("path").GetString()!;

        Assert.StartsWith("upload_", savedName);
        Assert.Contains("passport_1.png", savedName);
        Assert.DoesNotContain("..", savedName);
        Assert.Equal(_config.Current.OutDir, Path.GetDirectoryName(savedPath));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(savedPath));
    }

    [Fact]
    public async Task Upload_Multipart_UsesFileAndNameField()
    {
        var bytes = Encoding.UTF8.GetBytes("a,b\r\n1,2\r\n");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("session.csv"), "name");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "phone-session.csv");

        var response = await _client.PostAsync("upload", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);
        var savedName = doc.RootElement.GetProperty("saved").GetString()!;
        Assert.Contains("session.csv", savedName);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(doc.RootElement.GetProperty("path").GetString()!));
    }

    [Fact]
    public async Task Upload_RequiresNameAndToken()
    {
        var bytes = Encoding.UTF8.GetBytes("x");
        using var noName = new HttpRequestMessage(HttpMethod.Post, "upload");
        noName.Content = new ByteArrayContent(bytes);
        var noNameResponse = await _client.SendAsync(noName);
        Assert.Equal(HttpStatusCode.BadRequest, noNameResponse.StatusCode);

        using var noToken = new HttpRequestMessage(HttpMethod.Post, "upload?name=x.bin");
        noToken.Content = new ByteArrayContent(bytes);
        var noTokenResponse = await _anon.SendAsync(noToken);
        Assert.Equal(HttpStatusCode.Unauthorized, noTokenResponse.StatusCode);
    }

    [Fact]
    public async Task Upload_Over20Mb_Returns413()
    {
        var bytes = new byte[20 * 1024 * 1024 + 1];
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        var response = await _client.PostAsync("upload?name=big.bin", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task TaskFile_CanBeDownloadedByNameAndId()
    {
        var content = "a,b\r\n1,2\r\n";
        WriteTask("taskDL.csv", content);
        var view = Assert.Single(_tasks.GetTasks());

        var byName = await _client.GetAsync("task/file?name=taskDL.csv");
        Assert.Equal(HttpStatusCode.OK, byName.StatusCode);
        Assert.Equal(content, await byName.Content.ReadAsStringAsync());

        var byId = await _client.GetAsync($"task/file?id={view.Id}");
        Assert.Equal(HttpStatusCode.OK, byId.StatusCode);
        Assert.Equal(content, await byId.Content.ReadAsStringAsync());

        var traversal = await _client.GetAsync("task/file?name=" + Uri.EscapeDataString("..\\secret.csv"));
        Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);
    }

    [Fact]
    public async Task LegacyTaskEndpoint_ReturnsPendingMetadata()
    {
        var content = "x,y\r\n1,2\r\n";
        WriteTask("taskLegacy.csv", content);

        var response = await _client.GetAsync("task");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("taskLegacy.csv", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal(TestFiles.Sha256Hex(content), doc.RootElement.GetProperty("sha256").GetString());
        Assert.Equal("pending", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Result_RequiresTaskReference()
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("a,b\r\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "r.csv");

        var response = await _client.PostAsync("result", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Result_RejectsUnsupportedExtension()
    {
        WriteTask("taskExt.csv");
        var id = _tasks.GetTasks().Single().Id;

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(id), "task_id");
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("data"));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "result.txt");

        var response = await _client.PostAsync($"result?task_id={id}", form);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Status_ListsInOutAndRecent()
    {
        WriteTask("taskStatus.csv");
        _tasks.GetTasks();

        var response = await _client.GetAsync("status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await JsonAsync(response);

        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.TryGetProperty("in_dir", out _));
        Assert.True(doc.RootElement.TryGetProperty("out_dir", out _));
        Assert.True(doc.RootElement.TryGetProperty("processed_dir", out _));
        Assert.True(doc.RootElement.TryGetProperty("recent", out _));
        Assert.True(doc.RootElement.GetProperty("in_files").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task OversizedMultipart_Returns413()
    {
        var port = TestFiles.FreeTcpPort();
        var prefix = $"http://127.0.0.1:{port}/";
        using var server = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { prefix },
            Version = "test",
            MaxUploadBytes = 512,
        });
        Assert.True(server.Start(), server.LastError);

        using var client = new HttpClient { BaseAddress = new Uri(prefix) };
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _testToken);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("pkg_x"), "task_id");
        var file = new ByteArrayContent(new byte[4096]);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "big.csv");

        var response = await client.PostAsync("result?task_id=pkg_x", form);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    public void Dispose()
    {
        _client.Dispose();
        _anon.Dispose();
        _server.Dispose();
        _log.Dispose();
        _temp.Dispose();
    }
}
