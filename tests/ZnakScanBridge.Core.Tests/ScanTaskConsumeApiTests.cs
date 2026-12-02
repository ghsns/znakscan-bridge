using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// <c>GET /scan/task?request_id=…</c> and <c>DELETE /scan/task?request_id=…</c>:
/// 1С polls a collect request and removes its result after processing.
/// </summary>
public sealed class ScanTaskConsumeApiTests : IDisposable
{
    private const string ResultCsv =
        "code,gtin,serial,status,scanned_at\n" +
        "4600000000001,1234567890123,SN1,ok,2026-12-02T10:00:00Z\n" +
        "4600000000002,1234567890124,SN2,ok,2026-12-02T10:00:05Z\n";

    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly BridgeServer _server;
    private readonly HttpClient _client;
    private readonly HttpClient _anon;
    private readonly string _baseUrl;

    public ScanTaskConsumeApiTests()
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
            Version = "1.3.16",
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

    private async Task<(string PackageId, string File)> CreateAsync(string requestId, string? title = null)
    {
        var response = await _client.PostAsJsonAsync("scan/task", new { request_id = requestId, title });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = await JsonAsync(response);
        return (doc.RootElement.GetProperty("package_id").GetString()!,
                doc.RootElement.GetProperty("file").GetString()!);
    }

    /// <summary>Phone result + the local ack the relay performs: the package is done.</summary>
    private SavedResult MakeDone(
        string packageId,
        string requestId,
        string device = "relay:sid-1",
        string? deviceName = "Телефон 1")
    {
        var bytes = Encoding.UTF8.GetBytes(ResultCsv);
        var saved = _tasks.SaveResult(packageId, null, bytes, "collect.csv", "text/csv", device, deviceName).Saved;
        Assert.NotNull(saved);
        Assert.Equal(AckStatus.Ok, _tasks.Ack(packageId).Status);
        Assert.Equal(PackageStatus.Done, _tasks.GetTaskView(packageId)!.Status);
        Assert.StartsWith($"result_collect_{requestId}_", saved!.Name);
        return saved;
    }

    private Task<HttpResponseMessage> GetTaskAsync(string requestId) =>
        _client.GetAsync($"scan/task?request_id={Uri.EscapeDataString(requestId)}");

    private Task<HttpResponseMessage> DeleteTaskAsync(string requestId) =>
        _client.DeleteAsync($"scan/task?request_id={Uri.EscapeDataString(requestId)}");

    // ---------- GET /scan/task ----------

    [Fact]
    public async Task Get_UnknownRequest_Returns200Missing()
    {
        using var doc = await JsonAsync(await GetTaskAsync("НЕТ-ТАКОГО"));
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("НЕТ-ТАКОГО", root.GetProperty("request_id").GetString());
        Assert.Equal("missing", root.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("package_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("file").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("result").ValueKind);
    }

    [Fact]
    public async Task Get_Pending_ReturnsPackageAndNoResult()
    {
        var (packageId, file) = await CreateAsync("УПД-100", "Приёмка 02.12");

        using var doc = await JsonAsync(await GetTaskAsync("УПД-100"));
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("УПД-100", root.GetProperty("request_id").GetString());
        Assert.Equal("pending", root.GetProperty("status").GetString());
        Assert.Equal(packageId, root.GetProperty("package_id").GetString());
        Assert.Equal(file, root.GetProperty("file").GetString());
        Assert.Equal("Приёмка 02.12", root.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("claimed").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("result_by").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("result").ValueKind);
    }

    [Fact]
    public async Task Get_Claimed_ByPhone()
    {
        var (packageId, _) = await CreateAsync("УПД-101");
        var claim = _tasks.Claim(packageId, "phone-A", "Pixel 7");
        Assert.Equal(ClaimStatus.Ok, claim.Status);

        using var doc = await JsonAsync(await GetTaskAsync("УПД-101"));
        Assert.Equal("claimed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(packageId, doc.RootElement.GetProperty("package_id").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("result").ValueKind);
    }

    [Fact]
    public async Task Get_Done_ReturnsFileSizeShaAndContent()
    {
        var (packageId, requestFile) = await CreateAsync("УПД-102");
        var saved = MakeDone(packageId, "УПД-102");

        using var doc = await JsonAsync(await GetTaskAsync("УПД-102"));
        var root = doc.RootElement;

        Assert.Equal("done", root.GetProperty("status").GetString());
        Assert.Equal(packageId, root.GetProperty("package_id").GetString());
        Assert.Equal(requestFile, root.GetProperty("file").GetString());

        var result = root.GetProperty("result");
        Assert.Equal(saved.Name, result.GetProperty("file").GetString());
        Assert.Equal(saved.Size, result.GetProperty("size").GetInt64());
        Assert.Equal(saved.Sha256, result.GetProperty("sha256").GetString());
        Assert.False(result.TryGetProperty("truncated", out _));

        var expected = await File.ReadAllTextAsync(saved.FullPath);
        Assert.Equal(expected, result.GetProperty("content").GetString());
        // The result keeps the request/task header written by Bridge.
        Assert.Contains("# task;", result.GetProperty("content").GetString());

        // MakeDone sends the result as the relay phone «Телефон 1».
        Assert.Equal("relay:sid-1", root.GetProperty("result_by").GetProperty("id").GetString());
        Assert.Equal("Телефон 1", root.GetProperty("result_by").GetProperty("name").GetString());
        Assert.NotEqual(JsonValueKind.Null, root.GetProperty("result_by").GetProperty("at").ValueKind);
    }

    [Fact]
    public async Task Get_ClaimedAndResultBy_LocalPhone()
    {
        var (packageId, _) = await CreateAsync("УПД-106");
        Assert.Equal(ClaimStatus.Ok, _tasks.Claim(packageId, "phone-A", "Касса 1").Status);

        using (var claimedDoc = await JsonAsync(await GetTaskAsync("УПД-106")))
        {
            var claimed = claimedDoc.RootElement.GetProperty("claimed");
            Assert.Equal("phone-A", claimed.GetProperty("id").GetString());
            Assert.Equal("Касса 1", claimed.GetProperty("name").GetString());
            Assert.NotEqual(JsonValueKind.Null, claimed.GetProperty("at").ValueKind);
            Assert.Equal(JsonValueKind.Null, claimedDoc.RootElement.GetProperty("result_by").ValueKind);
        }

        var saved = _tasks.SaveResult(
            packageId, null, Encoding.UTF8.GetBytes(ResultCsv),
            "collect.csv", "text/csv", "phone-A", "Касса 1").Saved;
        Assert.NotNull(saved);
        Assert.Equal(AckStatus.Ok, _tasks.Ack(packageId).Status);

        using var doneDoc = await JsonAsync(await GetTaskAsync("УПД-106"));
        var resultBy = doneDoc.RootElement.GetProperty("result_by");
        Assert.Equal("phone-A", resultBy.GetProperty("id").GetString());
        Assert.Equal("Касса 1", resultBy.GetProperty("name").GetString());
        Assert.NotEqual(JsonValueKind.Null, resultBy.GetProperty("at").ValueKind);
        // The claim is history too: 1С sees who took it and who returned it.
        Assert.Equal("phone-A", doneDoc.RootElement.GetProperty("claimed").GetProperty("id").GetString());
    }

    [Fact]
    public async Task Get_ClaimedAndResultBy_RelayPhone()
    {
        var (packageId, _) = await CreateAsync("УПД-107");
        Assert.True(_tasks.TryClaimForRelay(packageId, "relay:sid-1", "Телефон 1 (интернет)"));

        var saved = _tasks.SaveResult(
            packageId, null, Encoding.UTF8.GetBytes(ResultCsv),
            "collect.csv", "text/csv", "relay:sid-1", "Телефон 1").Saved;
        Assert.NotNull(saved);
        Assert.Equal(AckStatus.Ok, _tasks.Ack(packageId).Status);

        using var doc = await JsonAsync(await GetTaskAsync("УПД-107"));
        var claimed = doc.RootElement.GetProperty("claimed");
        Assert.Equal("relay:sid-1", claimed.GetProperty("id").GetString());
        Assert.Equal("Телефон 1 (интернет)", claimed.GetProperty("name").GetString());

        var resultBy = doc.RootElement.GetProperty("result_by");
        Assert.Equal("relay:sid-1", resultBy.GetProperty("id").GetString());
        Assert.Equal("Телефон 1", resultBy.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Get_HugeResult_IsTruncatedWithoutContent()
    {
        var (packageId, _) = await CreateAsync("УПД-108");
        var big = "{\"codes\":[\"" + new string('x', 4 * 1024 * 1024) + "\"]}";
        var saved = _tasks.SaveResult(
            packageId, null, Encoding.UTF8.GetBytes(big), "collect.json", "application/json",
            "relay:sid-1", "Телефон 1").Saved;
        Assert.NotNull(saved);
        Assert.True(saved!.Size > BridgeServer.MaxInlineResultBytes);
        Assert.Equal(AckStatus.Ok, _tasks.Ack(packageId).Status);

        using var doc = await JsonAsync(await GetTaskAsync("УПД-108"));
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal(saved.Size, result.GetProperty("size").GetInt64());
        Assert.Equal(saved.Sha256, result.GetProperty("sha256").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("content").ValueKind);
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Get_Consumed_AfterDelete()
    {
        var (packageId, _) = await CreateAsync("УПД-103");
        MakeDone(packageId, "УПД-103");

        var delete = await DeleteTaskAsync("УПД-103");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        using var doc = await JsonAsync(await GetTaskAsync("УПД-103"));
        var root = doc.RootElement;
        Assert.Equal("consumed", root.GetProperty("status").GetString());
        Assert.Equal(packageId, root.GetProperty("package_id").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("result").ValueKind);
        // Identity history survives consume: 1С still knows which phone brought it.
        Assert.Equal("relay:sid-1", root.GetProperty("result_by").GetProperty("id").GetString());
        Assert.Equal("relay:sid-1", root.GetProperty("claimed").GetProperty("id").GetString());
    }

    [Fact]
    public async Task Get_DonePackageWithoutResultFile_IsConsumed()
    {
        var (packageId, _) = await CreateAsync("УПД-104");
        var saved = MakeDone(packageId, "УПД-104");
        File.Delete(saved.FullPath);

        using var doc = await JsonAsync(await GetTaskAsync("УПД-104"));
        Assert.Equal("consumed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("result").ValueKind);
    }

    [Fact]
    public async Task Get_MissingOrBadRequestId_Returns400()
    {
        var missing = await _client.GetAsync("scan/task");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var doc = await JsonAsync(missing))
            Assert.Equal("request_id_required", doc.RootElement.GetProperty("error").GetString());

        var bad = await GetTaskAsync("../УПД-1");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using (var doc = await JsonAsync(bad))
            Assert.Equal("bad_request_id", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_WithoutKey_Returns401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _anon.GetAsync("scan/task?request_id=УПД-105")).StatusCode);
    }

    // ---------- DELETE /scan/task ----------

    [Fact]
    public async Task Delete_Done_RemovesOnlyTheResultAndMarksConsumed()
    {
        var (packageId, requestFile) = await CreateAsync("УПД-200");
        var other = await CreateAsync("УПД-201");
        var otherSaved = MakeDone(other.PackageId, "УПД-201");
        var saved = MakeDone(packageId, "УПД-200");

        // An unrelated result in Out must survive.
        var unrelated = Path.Combine(_tasks.OutDir, "result_accept_УПД-9_20261202-101500.csv");
        await File.WriteAllTextAsync(unrelated, "code,name\n0104,Демо\n");

        var response = await DeleteTaskAsync("УПД-200");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var doc = await JsonAsync(response))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("УПД-200", root.GetProperty("request_id").GetString());
            Assert.True(root.GetProperty("deleted").GetBoolean());
            Assert.Equal(saved.Name, root.GetProperty("file").GetString());
        }

        Assert.False(File.Exists(saved.FullPath));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(otherSaved.FullPath));

        // The package stays in state.json with ConsumedAt, DoneAt and history.
        var details = _tasks.FindCollect("УПД-200");
        Assert.NotNull(details);
        Assert.Equal(packageId, details!.Task.Id);
        Assert.True(details.Task.Consumed);
        Assert.NotNull(details.Task.ConsumedAt);
        Assert.Equal(PackageStatus.Done, details.Task.Status);
        Assert.Equal(saved.Name, details.Task.ResultName);

        // The request file was not deleted from In: only the result is consumed.
        Assert.True(File.Exists(Path.Combine(_tasks.OutDir, Path.GetFileName(unrelated))));
        Assert.True(Directory.Exists(_tasks.InDir));
    }

    [Fact]
    public async Task Delete_Twice_IsIdempotent()
    {
        var (packageId, _) = await CreateAsync("УПД-202");
        MakeDone(packageId, "УПД-202");

        Assert.Equal(HttpStatusCode.OK, (await DeleteTaskAsync("УПД-202")).StatusCode);

        var second = await DeleteTaskAsync("УПД-202");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var doc = await JsonAsync(second);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.False(root.GetProperty("deleted").GetBoolean());
        Assert.True(root.GetProperty("already").GetBoolean());
    }

    [Fact]
    public async Task Delete_NotReady_Returns409WithStatus()
    {
        var (packageId, _) = await CreateAsync("УПД-203");

        var pending = await DeleteTaskAsync("УПД-203");
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        using (var doc = await JsonAsync(pending))
        {
            Assert.Equal("not_ready", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal("pending", doc.RootElement.GetProperty("status").GetString());
        }

        Assert.Equal(ClaimStatus.Ok, _tasks.Claim(packageId, "phone-A").Status);
        var claimed = await DeleteTaskAsync("УПД-203");
        Assert.Equal(HttpStatusCode.Conflict, claimed.StatusCode);
        using (var doc = await JsonAsync(claimed))
        {
            Assert.Equal("not_ready", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal("claimed", doc.RootElement.GetProperty("status").GetString());
        }

        Assert.Null(_tasks.FindCollect("УПД-203")!.Task.ConsumedAt);
    }

    [Fact]
    public async Task Delete_Unknown_Returns404()
    {
        var response = await DeleteTaskAsync("НЕТ-ТАКОГО");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("not_found", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Delete_OtherRequestIsNotTouched()
    {
        var first = await CreateAsync("УПД-210");
        var second = await CreateAsync("УПД-211");
        var firstSaved = MakeDone(first.PackageId, "УПД-210");
        var secondSaved = MakeDone(second.PackageId, "УПД-211");

        Assert.Equal(HttpStatusCode.OK, (await DeleteTaskAsync("УПД-210")).StatusCode);

        Assert.False(File.Exists(firstSaved.FullPath));
        Assert.True(File.Exists(secondSaved.FullPath));
        Assert.Null(_tasks.FindCollect("УПД-211")!.Task.ConsumedAt);

        using var doc = await JsonAsync(await GetTaskAsync("УПД-211"));
        Assert.Equal("done", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Delete_LockedFile_Returns500DeleteFailed()
    {
        var (packageId, _) = await CreateAsync("УПД-212");
        var saved = MakeDone(packageId, "УПД-212");

        using (new FileStream(saved.FullPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var response = await DeleteTaskAsync("УПД-212");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("delete_failed", doc.RootElement.GetProperty("error").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("detail").GetString()));
        }

        // Nothing was consumed: after the lock is released the delete works.
        Assert.Null(_tasks.FindCollect("УПД-212")!.Task.ConsumedAt);
        Assert.True(File.Exists(saved.FullPath));
        Assert.Equal(HttpStatusCode.OK, (await DeleteTaskAsync("УПД-212")).StatusCode);
        Assert.False(File.Exists(saved.FullPath));
    }

    [Fact]
    public async Task Delete_WithoutKey_Returns401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _anon.DeleteAsync("scan/task?request_id=УПД-213")).StatusCode);
    }

    [Fact]
    public async Task Task_UnsupportedMethod_Returns405()
    {
        var response = await _client.PutAsync("scan/task",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    // ---------- GET /scan/phones ----------

    private void WriteRelayRuntime(params (string Sid, bool Joined, DateTimeOffset? LastTransfer)[] sessions)
    {
        var state = new Dictionary<string, object?>();
        foreach (var (sid, joined, lastTransfer) in sessions)
        {
            state[sid] = new Dictionary<string, object?>
            {
                ["sid"] = sid,
                ["phonePublicKey"] = joined ? "pk-" + sid : null,
                ["lastTransferAt"] = lastTransfer,
            };
        }

        File.WriteAllText(_config.RelayStatePath, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["version"] = 2,
            ["sessions"] = state,
        }, JsonDefaults.Config));
    }

    private static JsonElement FindPhone(JsonElement root, string id) =>
        root.GetProperty("phones").EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == id);

    [Fact]
    public async Task Phones_Empty_ReturnsEmptyList()
    {
        using var doc = await JsonAsync(await _client.GetAsync("scan/phones"));
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("phones").EnumerateArray());
    }

    [Fact]
    public async Task Phones_LocalAndRelay_WithOnlineFlags_NoSecrets()
    {
        var now = DateTimeOffset.UtcNow;
        var sidOnline = new string('a', 32);
        var sidWaiting = new string('c', 32);
        var pairOnline = RelayCrypto.CreateKeyPair();
        var pairWaiting = RelayCrypto.CreateKeyPair();
        _config.Update(c =>
        {
            c.RelayEnabled = true;
            c.PairedDevices.Add(new PairedDevice
            {
                Id = "phone-A",
                Name = "Касса 1",
                LastSeenAt = now,
                TokenHash = "sha256:secret-hash",
            });
            c.PairedDevices.Add(new PairedDevice
            {
                Id = "phone-B",
                Name = "Касса 2",
                LastSeenAt = now.AddHours(-1),
                TokenHash = "sha256:secret-hash-2",
            });
            c.RelaySessions.Add(new RelaySession
            {
                Sid = sidOnline,
                Name = "Телефон 1",
                Token = $"v2.{sidOnline}.secret-token",
                PrivateKey = pairOnline.PrivateKey,
                PublicKey = pairOnline.PublicKey,
                Sas = "secret-sas",
                CreatedAt = now,
                ExpiresAt = now.AddDays(1),
            });
            c.RelaySessions.Add(new RelaySession
            {
                Sid = sidWaiting,
                Name = "Телефон 2",
                Token = $"v2.{sidWaiting}.secret-token-2",
                PrivateKey = pairWaiting.PrivateKey,
                PublicKey = pairWaiting.PublicKey,
                CreatedAt = now,
                ExpiresAt = now.AddDays(1),
            });
        });
        WriteRelayRuntime(
            (sidOnline, true, now.AddMinutes(-1)),
            (sidWaiting, false, null));

        var response = await _client.GetAsync("scan/phones");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();

        // No token, key, SAS or hash may leak, even under an unexpected name.
        Assert.DoesNotContain("secret-token", text);
        Assert.DoesNotContain("secret-sas", text);
        Assert.DoesNotContain("secret-hash", text);
        Assert.DoesNotContain(pairOnline.PrivateKey, text);
        Assert.DoesNotContain(pairOnline.PublicKey, text);

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(4, root.GetProperty("phones").GetArrayLength());

        var localOnline = FindPhone(root, "phone-A");
        Assert.Equal("Касса 1", localOnline.GetProperty("name").GetString());
        Assert.Equal("local", localOnline.GetProperty("source").GetString());
        Assert.True(localOnline.GetProperty("online").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, localOnline.GetProperty("last_seen").ValueKind);

        var localOffline = FindPhone(root, "phone-B");
        Assert.Equal("local", localOffline.GetProperty("source").GetString());
        Assert.False(localOffline.GetProperty("online").GetBoolean());

        var relayOnline = FindPhone(root, "relay:" + sidOnline);
        Assert.Equal("Телефон 1", relayOnline.GetProperty("name").GetString());
        Assert.Equal("relay", relayOnline.GetProperty("source").GetString());
        Assert.True(relayOnline.GetProperty("online").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, relayOnline.GetProperty("last_seen").ValueKind);

        var relayWaiting = FindPhone(root, "relay:" + sidWaiting);
        Assert.Equal("relay", relayWaiting.GetProperty("source").GetString());
        Assert.False(relayWaiting.GetProperty("online").GetBoolean());
    }

    [Fact]
    public async Task Phones_IncludeHistoricalClaimants_AfterSessionRemoved()
    {
        var (packageId, _) = await CreateAsync("УПД-300");
        Assert.True(_tasks.TryClaimForRelay(packageId, "relay:gone", "Старый телефон (интернет)"));

        var other = await CreateAsync("УПД-301");
        Assert.Equal(ClaimStatus.Ok, _tasks.Claim(other.PackageId, "phone-old", "Старая касса").Status);

        using var doc = await JsonAsync(await _client.GetAsync("scan/phones"));
        var root = doc.RootElement;

        var relayGone = FindPhone(root, "relay:gone");
        Assert.Equal("Старый телефон (интернет)", relayGone.GetProperty("name").GetString());
        Assert.Equal("relay", relayGone.GetProperty("source").GetString());
        Assert.False(relayGone.GetProperty("online").GetBoolean());

        var localGone = FindPhone(root, "phone-old");
        Assert.Equal("Старая касса", localGone.GetProperty("name").GetString());
        Assert.Equal("local", localGone.GetProperty("source").GetString());
        Assert.False(localGone.GetProperty("online").GetBoolean());
    }

    [Fact]
    public async Task Phones_WithoutKey_Returns401_AndPost405()
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _anon.GetAsync("scan/phones")).StatusCode);

        var post = await _client.PostAsync("scan/phones",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }
}
