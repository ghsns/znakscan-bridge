using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class RelayClientTests
{
    [Fact]
    public async Task CreateSession_SendsBridgeKeyAndP256PublicKey()
    {
        HttpRequestMessage? captured = null;
        string? body = null;
        var handler = new StubHandler(async request =>
        {
            captured = request;
            body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return Json(HttpStatusCode.Created, new
            {
                sid = new string('a', 32),
                token = "v2." + new string('a', 32) + "." + new string('B', 43),
                short_code = "K7M2-Q9XA",
                sas = "Q9X",
                fingerprint = new string('C', 26),
                expires_at = "2026-12-29T09:00:00Z",
                label = "ZnakScan Bridge",
            });
        });

        using var http = new HttpClient(handler);
        var client = new RelayClient(http, "https://relay.test/", "secret-key");
        var pair = RelayCrypto.CreateKeyPair();
        var deviceId = RelayCrypto.DeviceId(RelayCrypto.CreateDeviceSecret());
        var created = await client.CreateSessionAsync(
            pair.PublicKey, "ZnakScan Bridge", CancellationToken.None, deviceId);

        Assert.Equal(new string('a', 32), created.Sid);
        Assert.Contains("K7M2", created.ShortCode);
        Assert.Equal("secret-key", captured!.Headers.GetValues("X-Bridge-Key").Single());
        Assert.Equal("/v1/sessions", captured.RequestUri!.AbsolutePath);
        using var doc = JsonDocument.Parse(body!);
        Assert.Equal("create", doc.RootElement.GetProperty("op").GetString());
        Assert.Equal(pair.PublicKey, doc.RootElement.GetProperty("bridge_pub").GetString());
        Assert.Matches("^hmac:[0-9a-f]{16,128}$", doc.RootElement.GetProperty("device_id").GetString());
        foreach (var pii in new[] { "name", "device_name", "email", "phone", "filename", "file_name" })
            Assert.False(doc.RootElement.TryGetProperty(pii, out _), $"PII field leaked: {pii}");
    }

    [Fact]
    public async Task Poll_Handles_204_And_Parses_Envelopes()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Contains("wait=25", request.RequestUri!.Query);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            var response = new HttpResponseMessage(HttpStatusCode.NoContent);
            response.Headers.TryAddWithoutValidation("X-Peer-Pub", "peer-key");
            response.Headers.TryAddWithoutValidation("X-Peer-Device", "hmac:device-1");
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var client = new RelayClient(http, "https://relay.test");
        var empty = await client.GetMessagesAsync(new string('a', 32), "v2.token", null, 25, CancellationToken.None);
        Assert.True(empty.NoContent);
        Assert.Equal("peer-key", empty.PeerPublicKey);
        Assert.Equal("hmac:device-1", empty.PeerDeviceId);

        var handler2 = new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, new
        {
            next_after = "01JBQ8Z3K4M5N6P7Q8R9S0T1V2",
            peer_pub = "peer",
            peer_device_id = "hmac:device-2",
            messages = new[]
            {
                new
                {
                    v = 2,
                    id = "01JBQ8Z3K4M5N6P7Q8R9S0T1V3",
                    sid = new string('a', 32),
                    type = "result",
                    from = "phone",
                    ts = "2026-11-29T10:12:03Z",
                    nonce = "nonce",
                    ct = "ct",
                    size = 5,
                    ack_of = (string?)null,
                },
            },
        })));
        using var http2 = new HttpClient(handler2);
        var client2 = new RelayClient(http2, "https://relay.test");
        var result = await client2.GetMessagesAsync(new string('a', 32), "v2.token", "after", 25, CancellationToken.None);
        Assert.False(result.NoContent);
        Assert.Equal("peer", result.PeerPublicKey);
        Assert.Equal("hmac:device-2", result.PeerDeviceId);
        Assert.Single(result.Messages);
        Assert.Equal("result", result.Messages[0].Type);
    }

    [Fact]
    public async Task Error_429_Carries_RetryAfter()
    {
        var handler = new StubHandler(_ => Task.FromResult(Json((HttpStatusCode)429, new
        {
            error = "rate_limited",
            message = "too many",
            retry_after = 77,
        })));
        using var http = new HttpClient(handler);
        var client = new RelayClient(http, "https://relay.test");

        var ex = await Assert.ThrowsAsync<RelayApiException>(() =>
            client.GetMessagesAsync(new string('a', 32), "v2.token", null, 25, CancellationToken.None));
        Assert.Equal(429, ex.Status);
        Assert.Equal("rate_limited", ex.Code);
        Assert.Equal(77, ex.RetryAfter);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request);
    }
}
