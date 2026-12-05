using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// One Bridge, several phones: each pairing gets its own bearer token, only its
/// SHA-256 is stored, a token is bound to its device id and can be revoked without
/// touching the other phones. The old shared token keeps working.
/// </summary>
public sealed class DeviceTokenTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly BridgeServer _server;
    private readonly HttpClient _anon;
    private readonly string _baseUrl;

    public DeviceTokenTests()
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
        });
        Assert.True(_server.Start(), _server.LastError);
        _anon = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(10) };
    }

    public void Dispose()
    {
        _anon.Dispose();
        _server.Dispose();
        _log.Dispose();
        _temp.Dispose();
    }

    private static string PairBody(string token, string device) =>
        JsonSerializer.Serialize(new { token, device, platform = "android" });

    private async Task<(string Token, string DeviceId)> PairAsync(string deviceId, string name)
    {
        // A fresh one-time ticket per pairing — the same path the phone uses after
        // scanning the QR (the master token is no longer accepted by default).
        var body = JsonSerializer.Serialize(new
        {
            ticket = _server.Ticket.Current,
            device = name,
            platform = "android",
        });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "pair") { Content = content };
        request.Headers.Add("X-Device-Id", deviceId);

        var response = await _anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return (token!, deviceId);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string token, string? deviceId = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (deviceId is not null)
            request.Headers.Add("X-Device-Id", deviceId);
        return request;
    }

    [Fact]
    public async Task TwoPairings_GetDifferentTokensAndHashes()
    {
        var phoneA = await PairAsync("id-phone-a", "Phone A");
        var phoneB = await PairAsync("id-phone-b", "Phone B");

        Assert.NotEqual(phoneA.Token, phoneB.Token);
        var devices = _config.Current.PairedDevices;
        Assert.Equal(2, devices.Count);
        Assert.Equal(2, devices.Select(d => d.TokenHash).Distinct().Count());
        Assert.All(devices, d => Assert.StartsWith(DeviceTokens.HashPrefix, d.TokenHash));
        Assert.DoesNotContain(phoneA.Token, string.Join("", devices.Select(d => d.TokenHash)));
        Assert.DoesNotContain(phoneB.Token, string.Join("", devices.Select(d => d.TokenHash)));

        // Both tokens authenticate independently.
        Assert.Equal(HttpStatusCode.OK, (await _anon.SendAsync(Request(HttpMethod.Get, "status", phoneA.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _anon.SendAsync(Request(HttpMethod.Get, "status", phoneB.Token))).StatusCode);
    }

    [Fact]
    public async Task RevokingOne_KeepsTheOtherWorking()
    {
        var phoneA = await PairAsync("id-phone-a", "Phone A");
        var phoneB = await PairAsync("id-phone-b", "Phone B");

        using var revoke = await _anon.SendAsync(
            Request(HttpMethod.Post, "devices/id-phone-a/revoke", phoneB.Token));
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phoneA.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phoneB.Token))).StatusCode);
        Assert.Single(_config.Current.PairedDevices);
        Assert.Equal("id-phone-b", _config.Current.PairedDevices[0].Id);
    }

    [Fact]
    public async Task TokenIsBoundToItsDeviceId()
    {
        var phone = await PairAsync("id-phone-a", "Phone A");

        Assert.Equal(HttpStatusCode.OK,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phone.Token, "id-phone-a"))).StatusCode);

        // Same token, another phone: rejected.
        var stolen = await _anon.SendAsync(Request(HttpMethod.Get, "status", phone.Token, "id-phone-b"));
        Assert.Equal(HttpStatusCode.Forbidden, stolen.StatusCode);
        using var doc = JsonDocument.Parse(await stolen.Content.ReadAsStringAsync());
        Assert.Equal("device_mismatch", doc.RootElement.GetProperty("error").GetString());

        // A request without the header (old client) still works.
        Assert.Equal(HttpStatusCode.OK,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phone.Token))).StatusCode);
    }

    [Fact]
    public async Task LegacySharedToken_StillWorks_AndOldDevicesAreMarkedLegacy()
    {
        _config.Update(c => c.PairedDevices.Add(new PairedDevice
        {
            Name = "OldPhone",
            Ip = "10.0.0.9",
            PairedAt = DateTimeOffset.UtcNow.AddDays(-3),
        }));

        var shared = _config.Current.Token;
        var response = await _anon.SendAsync(Request(HttpMethod.Get, "status", shared));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var devices = doc.RootElement.GetProperty("paired_devices").EnumerateArray().ToArray();
        var legacy = Assert.Single(devices);
        Assert.True(legacy.GetProperty("legacy").GetBoolean());
        Assert.Equal("OldPhone", legacy.GetProperty("name").GetString());
    }

    [Fact]
    public async Task RePairWithOwnToken_DoesNotRotate()
    {
        var phone = await PairAsync("id-phone-a", "Phone A");
        var hashBefore = _config.Current.PairedDevices.Single().TokenHash;

        using var content = new StringContent(PairBody(phone.Token, "Phone A"), Encoding.UTF8,
            "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "pair") { Content = content };
        request.Headers.Add("X-Device-Id", "id-phone-a");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phone.Token);

        var response = await _anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("paired").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("token_unchanged").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("token", out _));
        Assert.Equal(hashBefore, _config.Current.PairedDevices.Single().TokenHash);
    }

    [Fact]
    public async Task RePairWithNewTicket_RotatesAndPreviousTokenStillWorks()
    {
        var phone = await PairAsync("id-phone-a", "Phone A");
        var (rotated, _) = await PairAsync("id-phone-a", "Phone A");

        Assert.NotEqual(phone.Token, rotated);
        Assert.Equal(HttpStatusCode.OK,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", rotated))).StatusCode);
        // The previous hash is honoured for a day (racing client).
        Assert.Equal(HttpStatusCode.OK,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phone.Token))).StatusCode);
    }

    [Fact]
    public async Task CodeRotation_DoesNotBreakPairedPhones()
    {
        var phone = await PairAsync("id-phone-a", "Phone A");
        _server.PairCode.Rotate();

        Assert.Equal(HttpStatusCode.OK,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phone.Token))).StatusCode);
        Assert.Single(_config.Current.PairedDevices);
    }

    [Fact]
    public async Task DevicesEndpoint_ListsShortIds()
    {
        var phone = await PairAsync("id-phone-a-very-long-identifier", "Phone A");

        using var request = Request(HttpMethod.Get, "devices", phone.Token);
        var response = await _anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var device = doc.RootElement.GetProperty("devices").EnumerateArray().Single();
        Assert.Equal("id-phone-a-v", device.GetProperty("id_short").GetString());
        Assert.Equal("device", device.GetProperty("token_kind").GetString());
        Assert.False(device.GetProperty("legacy").GetBoolean());
    }

    [Fact]
    public async Task RevokeAll_CutsOffEveryPhone()
    {
        var phoneA = await PairAsync("id-phone-a", "Phone A");
        var phoneB = await PairAsync("id-phone-b", "Phone B");

        using var response = await _anon.SendAsync(Request(HttpMethod.Post, "devices/revoke-all", phoneA.Token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Empty(_config.Current.PairedDevices);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phoneA.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phoneB.Token))).StatusCode);
    }

    [Fact]
    public async Task LegacyRecord_IsUpgradedInPlace_NotDuplicated()
    {
        _config.Update(c => c.PairedDevices.Add(new PairedDevice
        {
            Name = "OldPhone",
            Ip = "127.0.0.1",
            PairedAt = DateTimeOffset.UtcNow.AddDays(-3),
        }));

        var phone = await PairAsync("id-old-phone", "OldPhone");

        var device = Assert.Single(_config.Current.PairedDevices);
        Assert.Equal("id-old-phone", device.Id);
        Assert.False(device.Legacy);
        Assert.True(DeviceTokens.Verify(device.TokenHash, phone.Token));
    }

    [Fact]
    public async Task TokensNeverReachTheLog_OnlyShortDeviceId()
    {
        var phone = await PairAsync("id-phone-a-very-long-identifier", "Phone A");
        await _anon.SendAsync(Request(HttpMethod.Get, "status", phone.Token, "id-phone-a-very-long-identifier"));

        var log = string.Join("\n", _log.Tail(400));
        Assert.DoesNotContain(phone.Token, log);
        Assert.DoesNotContain(_config.Current.Token, log);
        Assert.Contains("id-phone-a-v", log);
    }

    [Fact]
    public async Task RevokeAll_FromLanPhone_IsForbidden()
    {
        var phone = await PairAsync("id-phone-a", "Phone A");
        var pairedBefore = _config.Current.PairedDevices.Count;

        try
        {
            _server.TreatAsNonLoopbackForTests = true;
            using var response = await _anon.SendAsync(
                Request(HttpMethod.Post, "devices/revoke-all", phone.Token));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("loopback_only", doc.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            _server.TreatAsNonLoopbackForTests = false;
        }

        Assert.Equal(pairedBefore, _config.Current.PairedDevices.Count);

        // The PC itself (loopback/UI) may still do it.
        using var local = await _anon.SendAsync(Request(HttpMethod.Post, "devices/revoke-all", phone.Token));
        Assert.Equal(HttpStatusCode.OK, local.StatusCode);
    }

    [Fact]
    public async Task Ack_UsesTokenBoundDevice_AndRefusesAnotherPhone()
    {
        var phoneA = await PairAsync("id-phone-a", "Phone A");
        var phoneB = await PairAsync("id-phone-b", "Phone B");

        var path = Path.Combine(_config.Current.InDir, "taskTokenOwner.csv");
        File.WriteAllText(path, "code,value\r\n1,ok\r\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-2));
        var id = Assert.Single(_tasks.GetTasks()).Id;

        // No X-Device-Id header: the bound token itself identifies the owner.
        using (var claim = Request(HttpMethod.Post, $"tasks/{id}/claim", phoneA.Token))
        {
            var response = await _anon.SendAsync(claim);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("id-phone-a", doc.RootElement.GetProperty("claimed_by").GetString());
        }

        using (var foreign = Request(HttpMethod.Post, $"tasks/{id}/ack", phoneB.Token))
        {
            var response = await _anon.SendAsync(foreign);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        Assert.True(File.Exists(path));

        using (var owner = Request(HttpMethod.Post, $"tasks/{id}/ack", phoneA.Token))
        {
            var response = await _anon.SendAsync(owner);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task PairingAnotherPhone_DoesNotChangeExistingToken()
    {
        var phoneA = await PairAsync("id-phone-a", "Phone A");
        var hashA = _config.Current.PairedDevices.Single(d => d.Id == "id-phone-a").TokenHash;

        await PairAsync("id-phone-b", "Phone B");

        Assert.Equal(hashA, _config.Current.PairedDevices.Single(d => d.Id == "id-phone-a").TokenHash);
        Assert.Equal(HttpStatusCode.OK,
            (await _anon.SendAsync(Request(HttpMethod.Get, "status", phoneA.Token))).StatusCode);
    }
}

public sealed class DeviceTokensTests
{
    [Fact]
    public void HashIsStableAndDoesNotContainTheToken()
    {
        var token = DeviceTokens.Create();
        var hash = DeviceTokens.Hash(token);

        Assert.StartsWith(DeviceTokens.HashPrefix, hash);
        Assert.Equal(hash, DeviceTokens.Hash(token));
        Assert.DoesNotContain(token, hash);
        Assert.True(DeviceTokens.Verify(hash, token));
        Assert.False(DeviceTokens.Verify(hash, token + "x"));
    }

    [Fact]
    public void DifferentTokensHaveDifferentHashes()
    {
        var a = DeviceTokens.Create();
        var b = DeviceTokens.Create();

        Assert.NotEqual(a, b);
        Assert.NotEqual(DeviceTokens.Hash(a), DeviceTokens.Hash(b));
    }

    [Fact]
    public void CreatedTokenMatchesTheClientTokenShape()
    {
        var token = DeviceTokens.Create();

        Assert.Equal(43, token.Length);
        Assert.All(token, c => Assert.True(char.IsLetterOrDigit(c) || c is '-' or '_'));
    }

    [Fact]
    public void PreviousTokenExpires()
    {
        var token = DeviceTokens.Create();
        var device = new PairedDevice
        {
            TokenHash = DeviceTokens.Hash(DeviceTokens.Create()),
            PreviousTokenHash = DeviceTokens.Hash(token),
            PreviousTokenUntil = DateTimeOffset.UtcNow.AddMinutes(5),
        };

        Assert.True(DeviceTokens.VerifyPrevious(device, token, DateTimeOffset.UtcNow));
        Assert.False(DeviceTokens.VerifyPrevious(device, token, DateTimeOffset.UtcNow.AddHours(1)));
    }

    [Fact]
    public void ShortIdIsTwelveCharacters()
    {
        Assert.Equal("abc", DeviceTokens.ShortId("abc"));
        Assert.Equal("123456789012", DeviceTokens.ShortId("12345678901234567890"));
        Assert.Equal("", DeviceTokens.ShortId(null));
    }
}
