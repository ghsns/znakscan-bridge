using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// HTTP tasks for all warehouse modes: <c>POST /scan/task</c> with
/// <c>type=task</c>, scenario/file_name/content/content_type validation,
/// idempotency, and <c>GET/DELETE /scan/task?request_id=…</c> for task packages.
/// </summary>
public sealed class ScanTaskHttpTaskApiTests : IDisposable
{
    private const string ResultCsv =
        "code,gtin,serial,status,scanned_at\n" +
        "4600000000001,1234567890123,SN1,ok,2026-12-02T10:00:00Z\n";

    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly BridgeServer _server;
    private readonly HttpClient _client;
    private readonly HttpClient _anon;
    private readonly string _baseUrl;

    public ScanTaskHttpTaskApiTests()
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
            Version = "1.3.17",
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

    private static Dictionary<string, object?> ValidTask(
        string requestId = "REQ-1",
        string scenario = "receiving",
        string? fileName = null,
        string? content = null,
        string? contentType = null,
        string? title = "Задание") => new()
    {
        ["type"] = "task",
        ["scenario"] = scenario,
        ["request_id"] = requestId,
        ["title"] = title,
        ["file_name"] = fileName ?? "accept_1.csv",
        ["content"] = content ?? "doc;code;qty\nDOC-1;0104;1\n",
        ["content_type"] = contentType ?? "text/csv",
    };

    private string[] InTaskFiles() =>
        Directory.GetFiles(_tasks.InDir, "*", SearchOption.TopDirectoryOnly)
            .Where(f => !Path.GetFileName(f).StartsWith('.'))
            .ToArray();

    private async Task ExpectErrorAsync(Dictionary<string, object?> body,
        HttpStatusCode status, string error, string? detailContains = null)
    {
        var response = await PostTaskAsync(body);
        Assert.Equal(status, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(error, doc.RootElement.GetProperty("error").GetString());
        if (detailContains is not null)
        {
            var detail = doc.RootElement.GetProperty("detail").GetString();
            Assert.Contains(detailContains, detail, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---------- creation ----------

    [Theory]
    [InlineData("receiving", "accept_УПД-1.csv", "doc;code;qty\nDOC-1;0104;1\n", "text/csv")]
    [InlineData("shipping", "ship_2.json", "{\"codes\":[\"0104\"]}", "application/json")]
    [InlineData("inventory", "invent_3.csv", "code;qty\n0104;5\n", "text/csv; charset=utf-8")]
    [InlineData("returns", "returns_4.csv", "code;reason\n0104;брак\n", "text/csv")]
    [InlineData("pick", "pick_5.csv", "line;code;qty\n1;0104;2\n", "text/csv")]
    public async Task Create_AllScenarios_WriteTaskFileAndRegisterTaskPackage(
        string scenario, string fileName, string content, string contentType)
    {
        var requestId = "REQ-" + scenario;
        var body = ValidTask(requestId, scenario, fileName, content, contentType, "Заголовок " + scenario);

        var response = await PostTaskAsync(body);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = await JsonAsync(response);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("task", root.GetProperty("type").GetString());
        Assert.Equal(requestId, root.GetProperty("request_id").GetString());
        Assert.Equal(scenario, root.GetProperty("scenario").GetString());
        Assert.Equal(fileName, root.GetProperty("file").GetString());
        var packageId = root.GetProperty("package_id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(packageId));
        Assert.True(root.TryGetProperty("created_at", out _));

        var path = Path.Combine(_tasks.InDir, fileName);
        Assert.True(File.Exists(path));
        Assert.Equal(content, await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_tasks.InDir, ".tmp*", SearchOption.TopDirectoryOnly));

        var package = Assert.Single(_tasks.GetTasks());
        Assert.Equal(packageId, package.Id);
        Assert.Equal(fileName, package.File);
        Assert.Equal(TaskKind.Task, package.Kind);
        Assert.Equal(requestId, package.RequestId);
        Assert.Equal(scenario, package.Scenario);
        Assert.Equal("Заголовок " + scenario, package.Title);
        Assert.Equal(PackageStatus.Pending, package.Status);
    }

    [Fact]
    public async Task Create_WithoutScenarioPrefix_AddsCanonicalPrefix()
    {
        var response = await PostTaskAsync(ValidTask(
            requestId: "УПД-123",
            scenario: "receiving",
            fileName: "УПД-123.csv",
            content: "doc;code;qty\nУПД-123;0104;1\n"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("accept_УПД-123.csv", doc.RootElement.GetProperty("file").GetString());
        Assert.True(File.Exists(Path.Combine(_tasks.InDir, "accept_УПД-123.csv")));

        var package = Assert.Single(_tasks.GetTasks());
        Assert.Equal("accept_УПД-123.csv", package.File);
        Assert.Equal("receiving", package.Scenario);
        Assert.Equal("УПД-123", package.RequestId);
    }

    [Fact]
    public async Task Create_ScenarioConflictingWithFileNamePrefix_Returns400()
    {
        var body = ValidTask(scenario: "receiving", fileName: "ship_conflict.csv");
        await ExpectErrorAsync(body, HttpStatusCode.BadRequest, "bad_file_name", "сценарию");
        Assert.Empty(InTaskFiles());
    }

    // ---------- validation ----------

    [Fact]
    public async Task Create_MissingScenario_Returns400()
    {
        var body = ValidTask();
        body.Remove("scenario");
        await ExpectErrorAsync(body, HttpStatusCode.BadRequest, "scenario_required");
        Assert.Empty(InTaskFiles());
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("accept")]
    [InlineData("")]
    public async Task Create_BadScenario_Returns400(string scenario)
    {
        var body = ValidTask(scenario: scenario);
        if (scenario.Length == 0)
            await ExpectErrorAsync(body, HttpStatusCode.BadRequest, "scenario_required");
        else
            await ExpectErrorAsync(body, HttpStatusCode.BadRequest, "bad_scenario");
        Assert.Empty(InTaskFiles());
    }

    [Fact]
    public async Task Create_NonStringScenario_Returns400()
    {
        var body = ValidTask();
        body["scenario"] = 42;
        await ExpectErrorAsync(body, HttpStatusCode.BadRequest, "bad_scenario");
    }

    [Fact]
    public async Task Create_RequestIdRequiredAndValidated()
    {
        var missing = ValidTask();
        missing.Remove("request_id");
        await ExpectErrorAsync(missing, HttpStatusCode.BadRequest, "request_id_required");

        var bad = ValidTask(requestId: "../УПД-1");
        await ExpectErrorAsync(bad, HttpStatusCode.BadRequest, "bad_request_id");
        Assert.Empty(InTaskFiles());
    }

    [Fact]
    public async Task Create_MissingOrBadFileName_Returns400()
    {
        var missing = ValidTask();
        missing.Remove("file_name");
        await ExpectErrorAsync(missing, HttpStatusCode.BadRequest, "file_name_required");

        foreach (var bad in new[] { "../accept_1.csv", "sub/accept_1.csv", @"sub\accept_1.csv",
                     "accept_1.txt", "accept_1", "accept_1.csv:evil", "accept_\u00011.csv" })
        {
            var body = ValidTask(fileName: bad);
            await ExpectErrorAsync(body, HttpStatusCode.BadRequest, "bad_file_name");
        }

        var wrongType = ValidTask();
        wrongType["file_name"] = new { name = "accept_1.csv" };
        await ExpectErrorAsync(wrongType, HttpStatusCode.BadRequest, "bad_file_name");
        Assert.Empty(InTaskFiles());
    }

    [Fact]
    public async Task Create_MissingOrUnsupportedContentType_ReturnsError()
    {
        var missing = ValidTask();
        missing.Remove("content_type");
        await ExpectErrorAsync(missing, HttpStatusCode.BadRequest, "content_type_required");

        var wrongType = ValidTask();
        wrongType["content_type"] = 12;
        await ExpectErrorAsync(wrongType, HttpStatusCode.BadRequest, "bad_content_type");

        foreach (var ct in new[] { "application/json", "image/png", "text/plain", "text/csvx" })
        {
            var body = ValidTask(contentType: ct);
            await ExpectErrorAsync(body, HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        }

        // JSON extension requires a JSON content type.
        await ExpectErrorAsync(
            ValidTask(scenario: "shipping", fileName: "ship_1.json",
                content: "{\"codes\":[]}", contentType: "text/csv"),
            HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        Assert.Empty(InTaskFiles());
    }

    [Fact]
    public async Task Create_MissingOrBadContent_Returns400()
    {
        var missing = ValidTask();
        missing.Remove("content");
        await ExpectErrorAsync(missing, HttpStatusCode.BadRequest, "content_required");

        var empty = ValidTask(content: "");
        await ExpectErrorAsync(empty, HttpStatusCode.BadRequest, "content_required");

        var wrongType = ValidTask();
        wrongType["content"] = new[] { "code" };
        await ExpectErrorAsync(wrongType, HttpStatusCode.BadRequest, "bad_content");

        await ExpectErrorAsync(
            ValidTask(scenario: "shipping", fileName: "ship_1.json",
                content: "{broken", contentType: "application/json"),
            HttpStatusCode.BadRequest, "bad_content", "JSON");

        await ExpectErrorAsync(
            ValidTask(scenario: "shipping", fileName: "ship_1.json",
                content: "{\"type\":\"collect\",\"request_id\":\"R-1\"}",
                contentType: "application/json"),
            HttpStatusCode.BadRequest, "bad_content", "type=collect");

        await ExpectErrorAsync(
            ValidTask(fileName: "accept_1.csv", content: "# request;R-1\n# title;Сбор\n"),
            HttpStatusCode.BadRequest, "bad_content", "type=collect");
        Assert.Empty(InTaskFiles());
    }

    [Fact]
    public async Task Create_BodyTooLargeForLimit_Returns413()
    {
        var port = TestFiles.FreeTcpPort();
        var url = $"http://127.0.0.1:{port}/";
        using var server = new BridgeServer(_config, _tasks, _log, _ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { url },
            MaxUploadBytes = 1024,
        });
        Assert.True(server.Start(), server.LastError);
        using var client = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Add("X-Scan-Key", _config.Current.ScanApiKey);

        var body = ValidTask(content: new string('x', 2048));
        var response = await client.PostAsJsonAsync("scan/task", body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("payload_too_large", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal(1024, doc.RootElement.GetProperty("limit_bytes").GetInt64());
        Assert.Empty(InTaskFiles());
    }

    // ---------- idempotency / file channel ----------

    [Fact]
    public async Task Create_SameRequestIdWhileActive_Returns409AndKeepsOriginal()
    {
        var first = await PostTaskAsync(ValidTask(
            requestId: "REQ-DUP", scenario: "receiving", fileName: "accept_dup.csv",
            title: "Первый"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        string packageId;
        using (var firstDoc = await JsonAsync(first))
            packageId = firstDoc.RootElement.GetProperty("package_id").GetString()!;

        var second = await PostTaskAsync(ValidTask(
            requestId: "REQ-DUP", scenario: "shipping", fileName: "ship_dup.csv",
            content: "code;qty\n9999;1\n", title: "Второй"));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        using (var secondDoc = await JsonAsync(second))
        {
            Assert.Equal("request_active", secondDoc.RootElement.GetProperty("error").GetString());
            Assert.Equal("REQ-DUP", secondDoc.RootElement.GetProperty("request_id").GetString());
            Assert.Equal(packageId, secondDoc.RootElement.GetProperty("package_id").GetString());
        }

        var only = Assert.Single(InTaskFiles());
        Assert.Equal("accept_dup.csv", Path.GetFileName(only));
        var package = Assert.Single(_tasks.GetTasks());
        Assert.Equal(packageId, package.Id);
        Assert.Equal("accept_dup.csv", package.File);
        Assert.Equal("receiving", package.Scenario);
        Assert.Equal("Первый", package.Title);

        using var get = await JsonAsync(await _client.GetAsync("scan/task?request_id=REQ-DUP"));
        Assert.Equal("accept_dup.csv", get.RootElement.GetProperty("file").GetString());
        Assert.Equal("Первый", get.RootElement.GetProperty("title").GetString());
        Assert.Equal("receiving", get.RootElement.GetProperty("scenario").GetString());

        // Once the package is finished the request id may be reused, like collect.
        Assert.Equal(AckStatus.Ok, _tasks.Ack(packageId).Status);
        var third = await PostTaskAsync(ValidTask(
            requestId: "REQ-DUP", scenario: "shipping", fileName: "ship_dup.csv", title: "Третий"));
        Assert.Equal(HttpStatusCode.Created, third.StatusCode);
        using var thirdDoc = await JsonAsync(third);
        Assert.NotEqual(packageId, thirdDoc.RootElement.GetProperty("package_id").GetString());
    }

    [Fact]
    public async Task Create_FileChannelWatcher_KeepsTheSamePackageAndHttpMetadata()
    {
        var response = await PostTaskAsync(ValidTask(
            requestId: "REQ-WATCH", scenario: "inventory", fileName: "invent_watch.csv",
            title: "Инвентаризация"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        string packageId, file;
        using (var doc = await JsonAsync(response))
        {
            packageId = doc.RootElement.GetProperty("package_id").GetString()!;
            file = doc.RootElement.GetProperty("file").GetString()!;
        }

        await Task.Delay(1700);

        var package = Assert.Single(_tasks.GetTasks());
        Assert.Equal(packageId, package.Id);
        Assert.Equal(file, package.File);
        Assert.Equal(TaskKind.Task, package.Kind);
        Assert.Equal("REQ-WATCH", package.RequestId);
        Assert.Equal("inventory", package.Scenario);
        Assert.Equal("Инвентаризация", package.Title);
    }

    [Fact]
    public async Task Create_WithoutKey_Returns401AndWritesNothing()
    {
        var response = await _anon.PostAsJsonAsync("scan/task", ValidTask());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(InTaskFiles());
    }

    // ---------- GET / DELETE for type=task ----------

    [Fact]
    public async Task GetAndDelete_WorkForHttpTask_ResultAndConsume()
    {
        var response = await PostTaskAsync(ValidTask(
            requestId: "REQ-GET", scenario: "receiving", fileName: "accept_get.csv",
            title: "Приёмка по накладной",
            content: "doc;code;qty\nDOC-GET;0104;1\n"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        string packageId, requestFile;
        using (var doc = await JsonAsync(response))
        {
            packageId = doc.RootElement.GetProperty("package_id").GetString()!;
            requestFile = doc.RootElement.GetProperty("file").GetString()!;
        }

        using (var pending = await JsonAsync(await _client.GetAsync("scan/task?request_id=REQ-GET")))
        {
            var root = pending.RootElement;
            Assert.Equal("pending", root.GetProperty("status").GetString());
            Assert.Equal(packageId, root.GetProperty("package_id").GetString());
            Assert.Equal(requestFile, root.GetProperty("file").GetString());
            Assert.Equal("Приёмка по накладной", root.GetProperty("title").GetString());
            Assert.Equal("task", root.GetProperty("kind").GetString());
            Assert.Equal("receiving", root.GetProperty("scenario").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("result").ValueKind);
        }

        var saved = _tasks.SaveResult(
            packageId, null, Encoding.UTF8.GetBytes(ResultCsv),
            "accept_get_result.csv", "text/csv", "relay:sid-1", "Телефон 1").Saved;
        Assert.NotNull(saved);
        Assert.StartsWith("result_accept_get_", saved!.Name);
        Assert.Equal(AckStatus.Ok, _tasks.Ack(packageId).Status);

        string resultName;
        using (var done = await JsonAsync(await _client.GetAsync("scan/task?request_id=REQ-GET")))
        {
            var root = done.RootElement;
            Assert.Equal("done", root.GetProperty("status").GetString());
            Assert.Equal("task", root.GetProperty("kind").GetString());
            var result = root.GetProperty("result");
            resultName = result.GetProperty("file").GetString()!;
            Assert.Equal(saved.Name, resultName);
            var content = result.GetProperty("content").GetString()!;
            Assert.Contains("# task;accept_get.csv", content);
            Assert.Contains("# doc;DOC-GET", content);
            Assert.Equal("relay:sid-1", root.GetProperty("result_by").GetProperty("id").GetString());
        }

        var delete = await _client.DeleteAsync("scan/task?request_id=REQ-GET");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        using (var deleteDoc = await JsonAsync(delete))
        {
            var root = deleteDoc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("deleted").GetBoolean());
            Assert.Equal(resultName, root.GetProperty("file").GetString());
        }

        Assert.False(File.Exists(saved.FullPath));
        using (var consumed = await JsonAsync(await _client.GetAsync("scan/task?request_id=REQ-GET")))
        {
            var root = consumed.RootElement;
            Assert.Equal("consumed", root.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("result").ValueKind);
        }

        var secondDelete = await _client.DeleteAsync("scan/task?request_id=REQ-GET");
        Assert.Equal(HttpStatusCode.OK, secondDelete.StatusCode);
        using var secondDoc = await JsonAsync(secondDelete);
        Assert.True(secondDoc.RootElement.GetProperty("already").GetBoolean());
    }

    [Fact]
    public async Task Delete_PendingHttpTask_Returns409NotReady()
    {
        var response = await PostTaskAsync(ValidTask(requestId: "REQ-NOTREADY", fileName: "accept_nr.csv"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var delete = await _client.DeleteAsync("scan/task?request_id=REQ-NOTREADY");
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        using var doc = await JsonAsync(delete);
        Assert.Equal("not_ready", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal("pending", doc.RootElement.GetProperty("status").GetString());
    }
}
