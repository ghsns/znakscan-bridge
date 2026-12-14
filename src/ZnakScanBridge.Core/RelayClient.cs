using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// Outgoing-only HTTP client for relay v2. Tokens and keys are only placed in
/// headers; URLs contain the session id and never the token.
/// </summary>
public sealed class RelayClient : IRelayClient
{
    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string? _bridgeKey;
    private readonly string _userAgent;

    public RelayClient(HttpClient http, string baseUrl, string? bridgeKey = null, string userAgent = RelayDefaults.UserAgent)
    {
        _http = http;
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? RelayDefaults.Url : baseUrl.Trim();
        if (!raw.EndsWith('/'))
            raw += "/";
        _baseUri = new Uri(raw, UriKind.Absolute);
        _bridgeKey = string.IsNullOrWhiteSpace(bridgeKey) ? null : bridgeKey.Trim();
        _userAgent = userAgent;
    }

    public async Task<RelayCreatedSession> CreateSessionAsync(
        string bridgePublicKey,
        string label,
        CancellationToken ct,
        string? deviceId = null)
    {
        // PII is forbidden by relay: no name/device_name/email/phone and no
        // open filename. Only the pseudonymous hmac: device id is allowed.
        var payloadFields = new Dictionary<string, object?>
        {
            ["op"] = "create",
            ["bridge_pub"] = bridgePublicKey,
            ["label"] = label,
            ["ttl_hours"] = 720,
        };
        if (!string.IsNullOrWhiteSpace(deviceId))
            payloadFields["device_id"] = deviceId;
        var payload = JsonSerializer.Serialize(payloadFields, JsonDefaults.Api);

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint("v1/sessions"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("N"));
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        if (_bridgeKey is not null)
            request.Headers.TryAddWithoutValidation("X-Bridge-Key", _bridgeKey);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK))
            await ThrowApiErrorAsync(response, ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        var sid = GetString(root, "sid") ?? GetString(root, "session_id")
            ?? throw new RelayApiException((int)response.StatusCode, "bad_response", "relay did not return a session id");
        var token = GetString(root, "token") ?? GetString(root, "session_token")
            ?? throw new RelayApiException((int)response.StatusCode, "bad_response", "relay did not return a session token");
        var shortCode = GetString(root, "short_code") ?? "";
        var fingerprint = GetString(root, "fingerprint") ?? SafeFingerprint(bridgePublicKey);
        var sas = GetString(root, "sas") ?? SafeSas(bridgePublicKey);
        var expires = GetDate(root, "expires_at") ?? DateTimeOffset.UtcNow.AddDays(30);
        var sessionLabel = GetString(root, "label") ?? label;

        return new RelayCreatedSession(sid, token, shortCode, sas, fingerprint, expires, sessionLabel);
    }

    public async Task<RelayPollResult> GetMessagesAsync(
        string sid,
        string token,
        string? after,
        int waitSeconds,
        CancellationToken ct)
    {
        var query = new List<string>
        {
            "limit=20",
            "wait=" + Math.Clamp(waitSeconds, 0, 25).ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(after))
            query.Add("after=" + Uri.EscapeDataString(after));

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            Endpoint($"v1/sessions/{sid}/messages?{string.Join('&', query)}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            // Optional extension: peer key is available before the first
            // message (otherwise Bridge cannot encrypt its first task).
            string? peerHeader = null;
            if (response.Headers.TryGetValues("X-Peer-Pub", out var peerValues))
                peerHeader = peerValues.FirstOrDefault();
            string? deviceHeader = null;
            if (response.Headers.TryGetValues("X-Peer-Device", out var deviceValues))
                deviceHeader = deviceValues.FirstOrDefault();
            var bytes204 = HeaderBytes(response) + (response.Content.Headers.ContentLength ?? 0);
            return new RelayPollResult(true, after, peerHeader, Array.Empty<RelayMessage>(), false, null, bytes204, deviceHeader);
        }
        if (!response.IsSuccessStatusCode)
            await ThrowApiErrorAsync(response, ct).ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var messages = new List<RelayMessage>();
        if (root.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object)
                    continue;
                var id = GetString(m, "id");
                var type = GetString(m, "type");
                var from = GetString(m, "from");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(from))
                    continue;
                messages.Add(new RelayMessage(
                    GetInt(m, "v") ?? 2,
                    id,
                    GetString(m, "sid") ?? sid,
                    type,
                    from,
                    GetString(m, "ts") ?? "",
                    GetString(m, "nonce") ?? "",
                    GetString(m, "ct") ?? "",
                    GetInt(m, "size") ?? 0,
                    GetString(m, "ack_of")));
            }
        }

        return new RelayPollResult(
            false,
            GetString(root, "next_after") ?? after,
            GetString(root, "peer_pub"),
            messages,
            root.TryGetProperty("lost", out var lost) && lost.ValueKind == JsonValueKind.True,
            GetDate(root, "expires_at"),
            HeaderBytes(response) + Encoding.UTF8.GetByteCount(body),
            GetString(root, "peer_device_id"));
    }

    /// <summary>Rough HTTP header overhead, used only for the traffic estimate.</summary>
    private static long HeaderBytes(HttpResponseMessage response)
    {
        long bytes = 200; // status line + typical headers
        foreach (var header in response.Headers)
            bytes += header.Key.Length + 4 + header.Value.Sum(v => (long)v.Length) + 2;
        return bytes;
    }

    public async Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(envelope, JsonDefaults.Api);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint($"v1/sessions/{sid}/messages"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            await ThrowApiErrorAsync(response, ct).ConfigureAwait(false);
    }

    public async Task DeleteSessionAsync(string sid, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, Endpoint($"v1/sessions/{sid}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            await ThrowApiErrorAsync(response, ct).ConfigureAwait(false);
    }

    private Uri Endpoint(string relative) => new(_baseUri, relative);

    private static async Task ThrowApiErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var code = "http_" + status.ToString(CultureInfo.InvariantCulture);
        var message = response.ReasonPhrase ?? code;
        int? retryAfter = null;

        if (response.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta is { } delta)
                retryAfter = Math.Max(1, (int)delta.TotalSeconds);
            else if (ra.Date is { } date)
                retryAfter = Math.Max(1, (int)(date - DateTimeOffset.UtcNow).TotalSeconds);
        }

        try
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > 0 && bytes.Length <= 16 * 1024)
            {
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                code = GetString(root, "error") ?? code;
                message = GetString(root, "message") ?? message;
                if (GetInt(root, "retry_after") is { } jsonRetry)
                    retryAfter = Math.Max(1, jsonRetry);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException)
        {
            // Keep status/reason; the body is optional.
        }

        throw new RelayApiException(status, code, message, retryAfter);
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            _ => null,
        };
    }

    private static int? GetInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n))
            return n;
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static DateTimeOffset? GetDate(JsonElement obj, string name)
    {
        var s = GetString(obj, name);
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string SafeFingerprint(string publicKey)
    {
        try { return RelayCrypto.Fingerprint(publicKey); } catch { return ""; }
    }

    private static string SafeSas(string publicKey)
    {
        try { return RelayCrypto.CodeSas(publicKey); } catch { return ""; }
    }
}

public sealed class RelayClientFactory : IDisposable
{
    private HttpClient? _http = NewClient();

    private static HttpClient NewClient() => new()
    {
        Timeout = TimeSpan.FromSeconds(70),
    };

    public IRelayClient Create(AppConfig config)
    {
        var http = Volatile.Read(ref _http)
            ?? throw new ObjectDisposedException(nameof(RelayClientFactory));
        return new RelayClient(http, config.RelayUrl, config.RelayBridgeKey);
    }

    /// <summary>
    /// Drops the pooled connections after a silent poll: a TLS/socket wedged by
    /// sleep, a VPN change or a dead DNS entry does not recover inside the same
    /// pool. In-flight requests of other sessions fail fast and retry — the
    /// caller only calls this after 75 s of silence.
    /// </summary>
    public void Reset()
    {
        if (Volatile.Read(ref _http) is null)
            return;
        var old = Interlocked.Exchange(ref _http, NewClient());
        try { old?.Dispose(); } catch { /* in-flight requests are already lost */ }
    }

    public void Dispose()
    {
        var current = Interlocked.Exchange(ref _http, null);
        try { current?.Dispose(); } catch { /* best effort */ }
    }
}
