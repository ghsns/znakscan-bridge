using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>Loopback-only <c>/admin/relay/*</c>: add, list, delete and reissue phones.</summary>
public sealed class AdminRelayApiTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly RelayService _relay;
    private readonly BridgeServer _server;
    private readonly HttpClient _anon;
    private readonly string _baseUrl;
    private readonly FakeRelayClient _fake = new();

    public AdminRelayApiTests()
    {
        var port = TestFiles.FreeTcpPort();
        var baseUrl = $"http://127.0.0.1:{port}/";
        _baseUrl = baseUrl;
        _config = new ConfigStore(_temp.Combine("config.json"), _temp.Path);
        _config.Load();
        _config.Update(c => c.RelayUrl = "https://relay.test");
        var cfg = _config.Current;
        _log = new BridgeLog(_temp.Combine("logs"));
        _ops = new OperationLog();
        _tasks = new TaskStore(
            cfg.InDir, cfg.OutDir, cfg.ProcessedDir, _config.StatePath,
            new TaskStoreOptions { StableAge = TimeSpan.Zero }, log: _log);
        _relay = new RelayService(
            _config, _tasks, _log, _ops, _temp.Combine("relay-state.json"), _ => _fake);
        _server = new BridgeServer(
            _config, _tasks, _log, _ops,
            new BridgeServerOptions
            {
                ListenerPrefixes = new[] { baseUrl },
                Version = "test",
                PairingPageToken = "pairing-test-token",
                AdminToken = "admin-test-token",
            },
            relay: _relay);
        Assert.True(_server.Start(), _server.LastError);
        _anon = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(20) };
        _anon.DefaultRequestHeaders.Add("X-Admin-Token", "admin-test-token");
    }

    public void Dispose()
    {
        _anon.Dispose();
        _server.Dispose();
        _relay.Dispose();
        _log.Dispose();
        _temp.Dispose();
    }

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private async Task<JsonDocument> AddAsync(string? name = null)
    {
        var body = name is null ? "{}" : JsonSerializer.Serialize(new { name });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _anon.PostAsync("admin/relay/phones", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonAsync(response);
    }

    private async Task JoinAsync(string sid)
    {
        var phone = RelayCrypto.CreateKeyPair();
        _fake.For(sid).PeerPublicKey = phone.PublicKey;
        Assert.True(await _relay.PollOnceAsync(sid, CancellationToken.None));
    }

    [Fact]
    public async Task Loopback_IsAllowed_OtherAddressesGet403()
    {
        var response = await _anon.GetAsync("admin/relay/phones");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        try
        {
            _server.TreatAsNonLoopbackForTests = true;
            var forbidden = await _anon.GetAsync("admin/relay/phones");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var doc = await JsonAsync(forbidden);
            Assert.Equal("loopback_only", doc.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            _server.TreatAsNonLoopbackForTests = false;
        }

        Assert.Equal(HttpStatusCode.OK, (await _anon.GetAsync("admin/relay/phones")).StatusCode);
    }

    [Fact]
    public async Task List_IsEmptyInitially()
    {
        using var doc = await JsonAsync(await _anon.GetAsync("admin/relay/phones"));
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("phones").EnumerateArray());
    }

    [Fact]
    public async Task Add_ReturnsSidCodeAndPngQr()
    {
        using var doc = await AddAsync("Телефон 3");
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var phone = doc.RootElement.GetProperty("phone");

        var sid = phone.GetProperty("sid").GetString()!;
        Assert.Equal(32, sid.Length);
        Assert.All(sid, c => Assert.True(Uri.IsHexDigit(c)));
        Assert.Equal("Телефон 3", phone.GetProperty("name").GetString());
        Assert.Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}$", phone.GetProperty("code").GetString());
        Assert.False(phone.GetProperty("code_used").GetBoolean());
        Assert.Equal("waiting", phone.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, phone.GetProperty("sas").ValueKind);
        Assert.True(DateTimeOffset.TryParse(phone.GetProperty("expires_at").GetString(), out _));

        var png = Convert.FromBase64String(phone.GetProperty("qr_base64").GetString()!);
        Assert.True(png.Length > 8);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
    }

    [Fact]
    public async Task List_ContainsTheFullPhoneContract()
    {
        using (await AddAsync("Телефон 1")) { }

        using var doc = await JsonAsync(await _anon.GetAsync("admin/relay/phones"));
        var phone = Assert.Single(doc.RootElement.GetProperty("phones").EnumerateArray());

        foreach (var field in new[]
                 {
                     "sid", "name", "code", "code_used", "status", "sas",
                     "last_transfer_at", "last_transfer_name", "last_transfer_direction",
                     "queued", "paused", "expires_at", "traffic",
                 })
            Assert.True(phone.TryGetProperty(field, out _), $"missing {field}");

        Assert.Equal(JsonValueKind.Null, phone.GetProperty("last_transfer_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, phone.GetProperty("last_transfer_name").ValueKind);
        Assert.Equal(JsonValueKind.Null, phone.GetProperty("last_transfer_direction").ValueKind);
        Assert.Equal(0, phone.GetProperty("queued").GetInt32());
        Assert.False(phone.GetProperty("paused").GetBoolean());

        var traffic = phone.GetProperty("traffic");
        Assert.Equal(0, traffic.GetProperty("total_requests").GetInt64());
        Assert.Equal(0, traffic.GetProperty("total_bytes").GetInt64());
        Assert.Equal(0, traffic.GetProperty("hour_requests").GetInt64());
        Assert.Equal(0, traffic.GetProperty("hour_bytes").GetInt64());
        Assert.Equal(0, traffic.GetProperty("minute_requests").GetInt64());
        Assert.Equal(0, traffic.GetProperty("minute_bytes").GetInt64());
    }

    [Fact]
    public async Task Delete_RemovesPhone()
    {
        string sid;
        using (var doc = await AddAsync())
            sid = doc.RootElement.GetProperty("phone").GetProperty("sid").GetString()!;

        var response = await _anon.DeleteAsync($"admin/relay/phones/{sid}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc2 = await JsonAsync(response);
        Assert.True(doc2.RootElement.GetProperty("ok").GetBoolean());

        var deleted = Assert.Single(_fake.Deleted);
        Assert.Equal(sid, deleted.Sid);
        Assert.StartsWith($"v2.{sid}.", deleted.Token);

        using var list = await JsonAsync(await _anon.GetAsync("admin/relay/phones"));
        Assert.Empty(list.RootElement.GetProperty("phones").EnumerateArray());

        Assert.Equal(HttpStatusCode.NotFound,
            (await _anon.DeleteAsync($"admin/relay/phones/{sid}")).StatusCode);
        Assert.Single(_fake.Deleted);
    }

    [Fact]
    public async Task Reissue_WaitingPhone_InvalidatesOldSession_AndDisconnectedIsFalse()
    {
        string oldSid;
        using (var doc = await AddAsync("Телефон 1"))
            oldSid = doc.RootElement.GetProperty("phone").GetProperty("sid").GetString()!;

        var response = await _anon.PostAsync($"admin/relay/phones/{oldSid}/reissue", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc2 = await JsonAsync(response);
        var phone = doc2.RootElement.GetProperty("phone");
        var newSid = phone.GetProperty("sid").GetString()!;

        Assert.NotEqual(oldSid, newSid);
        Assert.False(phone.GetProperty("disconnected").GetBoolean());
        Assert.False(phone.GetProperty("code_used").GetBoolean());
        Assert.Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}$", phone.GetProperty("code").GetString());
        Assert.Null(_relay.BuildQrPayload(oldSid));

        // The old relay session is deleted on the server, with its own token.
        var deleted = Assert.Single(_fake.Deleted);
        Assert.Equal(oldSid, deleted.Sid);
        Assert.StartsWith($"v2.{oldSid}.", deleted.Token);

        Assert.Equal(HttpStatusCode.NotFound,
            (await _anon.DeleteAsync($"admin/relay/phones/{oldSid}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _anon.DeleteAsync($"admin/relay/phones/{newSid}")).StatusCode);
    }

    [Fact]
    public async Task Reissue_ConnectedPhone_ReportsDisconnectedAndOldCodeStopsWorking()
    {
        string oldSid;
        using (var doc = await AddAsync("Телефон 1"))
            oldSid = doc.RootElement.GetProperty("phone").GetProperty("sid").GetString()!;
        await JoinAsync(oldSid);

        var response = await _anon.PostAsync($"admin/relay/phones/{oldSid}/reissue", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc2 = await JsonAsync(response);
        var phone = doc2.RootElement.GetProperty("phone");

        Assert.True(phone.GetProperty("disconnected").GetBoolean());
        Assert.False(phone.GetProperty("code_used").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(phone.GetProperty("code").GetString()));
        Assert.NotEqual(oldSid, phone.GetProperty("sid").GetString());
        Assert.Null(_relay.BuildQrPayload(oldSid));
    }

    [Fact]
    public async Task CodeUsed_AfterJoin_CodeIsEmpty()
    {
        string sid;
        using (var doc = await AddAsync("Телефон 1"))
        {
            sid = doc.RootElement.GetProperty("phone").GetProperty("sid").GetString()!;
            Assert.False(doc.RootElement.GetProperty("phone").GetProperty("code_used").GetBoolean());
        }

        await JoinAsync(sid);

        using var list = await JsonAsync(await _anon.GetAsync("admin/relay/phones"));
        var phone = Assert.Single(list.RootElement.GetProperty("phones").EnumerateArray());
        Assert.Equal(sid, phone.GetProperty("sid").GetString());
        Assert.True(phone.GetProperty("code_used").GetBoolean());
        Assert.Equal("", phone.GetProperty("code").GetString());
        Assert.Equal("connected", phone.GetProperty("status").GetString());
        Assert.False(phone.GetProperty("sas").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Delete_UnknownSession_DoesNotTouchRelay()
    {
        var unknown = new string('a', 32);

        var response = await _anon.DeleteAsync($"admin/relay/phones/{unknown}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(_fake.Deleted);
    }

    [Fact]
    public async Task RelayDeleteFailure_DoesNotBlockLocalRemoval()
    {
        string sid;
        using (var doc = await AddAsync("Телефон 1"))
            sid = doc.RootElement.GetProperty("phone").GetProperty("sid").GetString()!;
        _fake.FailDelete = true;

        var response = await _anon.DeleteAsync($"admin/relay/phones/{sid}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var list = await JsonAsync(await _anon.GetAsync("admin/relay/phones"));
        Assert.Empty(list.RootElement.GetProperty("phones").EnumerateArray());
        Assert.Contains("не удалось удалить сессию", string.Join("\n", _log.Tail(400)));
    }

    [Fact]
    public async Task RelayDeleteFailure_DoesNotBlockReissue()
    {
        string oldSid;
        using (var doc = await AddAsync("Телефон 1"))
            oldSid = doc.RootElement.GetProperty("phone").GetProperty("sid").GetString()!;
        _fake.FailDelete = true;

        var response = await _anon.PostAsync($"admin/relay/phones/{oldSid}/reissue", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc2 = await JsonAsync(response);
        var phone = doc2.RootElement.GetProperty("phone");
        var newSid = phone.GetProperty("sid").GetString()!;
        Assert.NotEqual(oldSid, newSid);
        Assert.Null(_relay.BuildQrPayload(oldSid));
        Assert.NotNull(_relay.BuildQrPayload(newSid));
        Assert.Contains("не удалось удалить сессию", string.Join("\n", _log.Tail(400)));
    }

    [Fact]
    public async Task Add_RejectsBadBody()
    {
        using (var content = new StringContent("{ not json", Encoding.UTF8, "application/json"))
        {
            var response = await _anon.PostAsync("admin/relay/phones", content);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("bad_json", doc.RootElement.GetProperty("error").GetString());
        }

        using (var content = new StringContent("{\"name\":42}", Encoding.UTF8, "application/json"))
        {
            var response = await _anon.PostAsync("admin/relay/phones", content);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("bad_body", doc.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Add_AtPhoneLimit_Returns409()
    {
        for (var i = 1; i <= RelayDefaults.MaxPhones; i++)
            await _relay.AddPhoneAsync($"Телефон {i}");

        using var content = new StringContent("{\"name\":\"Лишний\"}", Encoding.UTF8, "application/json");
        var response = await _anon.PostAsync("admin/relay/phones", content);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var doc = await JsonAsync(response);
        Assert.Equal("phone_limit", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task PairingPage_RequiresLoopbackAndToken()
    {
        var denied = await _anon.GetAsync("pairing");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var wrong = await _anon.GetAsync("pairing?t=nope");
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);

        var page = await _anon.GetAsync("pairing?t=pairing-test-token");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Добавить телефон", html);
        Assert.Contains("img-src data:", page.Headers.GetValues("Content-Security-Policy").Single());

        try
        {
            _server.TreatAsNonLoopbackForTests = true;
            var remote = await _anon.GetAsync("pairing?t=pairing-test-token");
            Assert.Equal(HttpStatusCode.Forbidden, remote.StatusCode);
        }
        finally
        {
            _server.TreatAsNonLoopbackForTests = false;
        }
    }

    [Fact]
    public async Task PairingPage_PostWithoutToken_DoesNotAddPhone()
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["action"] = "add",
            ["name"] = "Чужой",
        });
        var response = await _anon.PostAsync("pairing", content);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_relay.Phones);
    }

    [Fact]
    public async Task PairingPage_PostAdd_CreatesPhoneAndShowsQr()
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["t"] = "pairing-test-token",
            ["action"] = "add",
            ["name"] = "Склад",
        });
        var response = await _anon.PostAsync("pairing", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(_relay.Phones);

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Склад", html);
        Assert.Contains("data:image/png;base64,", html);
    }

    [Fact]
    public async Task PairingPage_PostDelete_RemovesPhone()
    {
        var phone = await _relay.AddPhoneAsync("Старый");
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["t"] = "pairing-test-token",
            ["action"] = "delete",
            ["sid"] = phone.Sid,
        });
        var response = await _anon.PostAsync("pairing", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(_relay.Phones);
    }

    [Fact]
    public async Task Admin_StateChangingRequiresToken()
    {
        using var bare = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(20) };

        using var content = new StringContent("{\"name\":\"Чужой\"}", Encoding.UTF8, "application/json");
        var post = await bare.PostAsync("admin/relay/phones", content);
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        using (var doc = await JsonAsync(post))
            Assert.Equal("admin_token_required", doc.RootElement.GetProperty("error").GetString());
        Assert.Empty(_relay.Phones);

        var delete = await bare.DeleteAsync("admin/relay/phones/" + new string('a', 32));
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);

        // Loopback GET remains available (no state change), protected by Host/Origin checks.
        Assert.Equal(HttpStatusCode.OK, (await bare.GetAsync("admin/relay/phones")).StatusCode);
    }

    [Fact]
    public async Task Admin_RejectsCrossSiteOriginAndFetchSite()
    {
        var port = new Uri(_baseUrl).Port;

        using (var content = new StringContent("{\"name\":\"CSRF\"}", Encoding.UTF8, "application/json"))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "admin/relay/phones") { Content = content })
        {
            request.Headers.Add("Origin", "https://evil.example");
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("bad_origin", doc.RootElement.GetProperty("error").GetString());
            Assert.Empty(_relay.Phones);
        }

        using (var content = new StringContent("{\"name\":\"CSRF\"}", Encoding.UTF8, "application/json"))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "admin/relay/phones") { Content = content })
        {
            request.Headers.Add("Sec-Fetch-Site", "same-site");
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("cross_origin", doc.RootElement.GetProperty("error").GetString());
            Assert.Empty(_relay.Phones);
        }

        // Same-origin browser request is allowed.
        using (var content = new StringContent("{\"name\":\"Склад\"}", Encoding.UTF8, "application/json"))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "admin/relay/phones") { Content = content })
        {
            request.Headers.Add("Origin", $"http://127.0.0.1:{port}");
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(_relay.Phones);
        }
    }

    [Fact]
    public async Task Admin_RejectsForeignHostHeader()
    {
        using (var request = new HttpRequestMessage(HttpMethod.Get, "admin/relay/phones"))
        {
            request.Headers.Host = "evil.example";
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = await JsonAsync(response);
            Assert.Equal("bad_host", doc.RootElement.GetProperty("error").GetString());
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, "admin/relay/phones"))
        {
            request.Headers.Host = $"localhost:{new Uri(_baseUrl).Port}";
            var response = await _anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task Admin_PostRejectsNonJsonBody()
    {
        using var content = new StringContent("{\"name\":\"Plain\"}", Encoding.UTF8, "text/plain");
        var response = await _anon.PostAsync("admin/relay/phones", content);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(_relay.Phones);
    }

    private sealed class FakeRelayClient : IRelayClient
    {
        public sealed class SessionClient
        {
            public string? PeerPublicKey { get; set; }
            public List<RelayEnvelope> Posted { get; } = new();
        }

        private readonly Dictionary<string, SessionClient> _bySid = new(StringComparer.Ordinal);

        /// <summary>When true, DELETE /v1/sessions/{sid} behaves as a network error.</summary>
        public bool FailDelete { get; set; }

        public List<(string Sid, string Token)> Deleted { get; } = new();

        public SessionClient For(string sid) => Get(sid);

        private SessionClient Get(string sid)
        {
            if (!_bySid.TryGetValue(sid, out var client))
            {
                client = new SessionClient();
                _bySid[sid] = client;
            }

            return client;
        }

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null)
        {
            var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _bySid[sid] = new SessionClient();
            return Task.FromResult(new RelayCreatedSession(
                sid,
                $"v2.{sid}.{new string('B', 43)}",
                "K7M2Q9XA",
                "",
                RelayCrypto.Fingerprint(bridgePublicKey),
                DateTimeOffset.UtcNow.AddDays(30),
                label));
        }

        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct)
        {
            var fake = Get(sid);
            return Task.FromResult(new RelayPollResult(
                true, after, fake.PeerPublicKey, Array.Empty<RelayMessage>(), false, null));
        }

        public Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct)
        {
            Get(sid).Posted.Add(envelope);
            return Task.CompletedTask;
        }

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct)
        {
            if (FailDelete)
                throw new RelayApiException(500, "server_error", "relay unavailable");
            Deleted.Add((sid, token));
            return Task.CompletedTask;
        }
    }
}
