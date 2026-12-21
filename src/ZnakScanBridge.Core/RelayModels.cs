using System.Text.Json.Serialization;

namespace ZnakScanBridge.Core;

public sealed record RelayCreatedSession(
    string Sid,
    string Token,
    string ShortCode,
    string Sas,
    string Fingerprint,
    DateTimeOffset ExpiresAt,
    string Label);

public sealed record RelayEnvelope(
    int V,
    string Id,
    string Sid,
    string Type,
    string From,
    string Ts,
    string Nonce,
    string Ct,
    int Size,
    [property: JsonPropertyName("ack_of")] string? AckOf);

public sealed record RelayMessage(
    int V,
    string Id,
    string Sid,
    string Type,
    string From,
    string Ts,
    string Nonce,
    string Ct,
    int Size,
    string? AckOf);

public sealed record RelayPollResult(
    bool NoContent,
    string? NextAfter,
    string? PeerPublicKey,
    IReadOnlyList<RelayMessage> Messages,
    bool Lost,
    DateTimeOffset? ExpiresAt,
    long ResponseBytes = 0,
    string? PeerDeviceId = null);

public sealed class RelayApiException : Exception
{
    public RelayApiException(int status, string code, string message, int? retryAfter = null)
        : base(message)
    {
        Status = status;
        Code = code;
        RetryAfter = retryAfter;
    }

    public int Status { get; }
    public string Code { get; }
    public int? RetryAfter { get; }
}

public interface IRelayClient
{
    Task<RelayCreatedSession> CreateSessionAsync(
        string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null);
    Task<RelayPollResult> GetMessagesAsync(string sid, string token, string? after, int waitSeconds, CancellationToken ct);
    Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct);
    Task DeleteSessionAsync(string sid, string token, CancellationToken ct);
}

/// <summary>Plaintext sent inside a type=task envelope. Mirrors relay v1 file object + task id.</summary>
public sealed class RelayTaskPayload
{
    [JsonPropertyName("task_id")]
    public string TaskId { get; set; } = "";

    [JsonPropertyName("task_name")]
    public string TaskName { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("content_type")]
    public string ContentType { get; set; } = "application/octet-stream";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("data_base64")]
    public string DataBase64 { get; set; } = "";

    /// <summary><c>"collect"</c> for a meta-only «сбор кодов» request; null for a normal task.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>
    /// Warehouse scenario of an HTTP <c>type=task</c> request (receiving, shipping,
    /// inventory, returns, pick). Null for ordinary file tasks and collect requests.
    /// </summary>
    [JsonPropertyName("scenario")]
    public string? Scenario { get; set; }
}

/// <summary>Plaintext received inside a type=result envelope.</summary>
public sealed class RelayResultPayload
{
    [JsonPropertyName("task_id")]
    public string? TaskId { get; set; }

    [JsonPropertyName("task_name")]
    public string? TaskName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("filename")]
    public string? FileName { get; set; }

    [JsonPropertyName("content_type")]
    public string? ContentType { get; set; }

    [JsonPropertyName("data_base64")]
    public string? DataBase64 { get; set; }

    [JsonPropertyName("data")]
    public string? Data { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    /// <summary>Collect request id the scanned codes belong to (collect tasks only).</summary>
    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }

    /// <summary>
    /// Operator-visible name of the phone («Приёмка Иван»), sent only inside the
    /// E2E-encrypted payload. Null/blank in older Android builds and in messages
    /// that do not carry a name; the Bridge then keeps its previous name.
    /// </summary>
    [JsonPropertyName("device_name")]
    public string? DeviceName { get; set; }

    /// <summary>
    /// Payload discriminator for lookup traffic that reuses <c>type=result</c>:
    /// <c>"lookup_request"</c>. Null for a normal file result.
    /// </summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    /// <summary>Lookup requests when <see cref="Kind"/> is <c>"lookup_request"</c>.</summary>
    [JsonPropertyName("requests")]
    public List<RelayLookupRequestItem>? Requests { get; set; }
}

/// <summary>One «Информация о товаре» request received from the phone over relay.</summary>
public sealed class RelayLookupRequestItem
{
    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = "";

    [JsonPropertyName("code")]
    public string Code { get; set; } = "";

    [JsonPropertyName("format")]
    public string Format { get; set; } = "";

    [JsonPropertyName("ts")]
    public DateTimeOffset? Ts { get; set; }
}

/// <summary>
/// Plaintext sent inside <c>type=task</c> for lookup results. The phone distinguishes
/// it from a normal task by <c>kind</c>; relay ALLOWED_TYPES is unchanged.
/// </summary>
public sealed class RelayLookupResultPayload
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = RelayLookupKinds.Result;

    [JsonPropertyName("results")]
    public List<Dictionary<string, object?>> Results { get; set; } = new();
}

public static class RelayLookupKinds
{
    public const string Request = "lookup_request";
    public const string Result = "lookup_result";
}

public enum RelayState
{
    Disabled,
    Starting,
    WaitingPhone,
    Connected,
    Error,
    Expired,
}

public sealed record RelayStatus(
    RelayState State,
    string Detail,
    string? ShortCode,
    DateTimeOffset? LastTransferAt,
    string? LastTransferName,
    string? LastTransferDirection,
    int Queued,
    bool Sparse = false,
    string? Sas = null,
    RelayLicenseReport? License = null,
    bool Paused = false,
    int PendingAcks = 0)
{
    public bool Enabled => State != RelayState.Disabled;
    public bool IsConnected => State == RelayState.Connected;
}

/// <summary>
/// License status the phone reported over the relay (type="progress", kind="license").
/// Information only: it never gates tasks, claims or the connection state.
/// No account ids, purchases or other personal data are part of it.
/// </summary>
public sealed record RelayLicenseReport(
    string Tier,
    string? Source,
    string? Plan,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? GraceUntil,
    DateTimeOffset ReceivedAt);

/// <summary>One phone (relay session) as shown in the main window.</summary>
public sealed record RelayPhone(
    string Sid,
    string Name,
    RelayStatus Status,
    DateTimeOffset ExpiresAt,
    RelayTrafficStats Traffic = default,
    bool CodeUsed = false);

/// <summary>
/// Long-poll cadence. Currently (with no messages and no files in In) the poller
/// falls back to one request per <see cref="SparseDelay"/> to save relay quota.
/// </summary>
public sealed record RelayPollPolicy(TimeSpan IdleAfter, TimeSpan SparseDelay)
{
    /// <summary>Upper bound accepted by relay for the <c>wait</c> parameter.</summary>
    public const int MaxWaitSeconds = 25;

    /// <summary>
    /// Short window used while the phone is still unknown: relay reports the peer
    /// key only in the response, so a full 25 s window would delay "Подключено"
    /// almost that long after the phone joins.
    /// </summary>
    public const int DefaultWaitingPhoneWaitSeconds = 4;

    public static RelayPollPolicy Default { get; } =
        new(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));

    /// <summary>
    /// Sparse pause for a session where no phone has joined yet. Longer than the
    /// paired delay on purpose: nobody is waiting for a card, only the pairing
    /// itself, and thousands of unpaired sessions must not hold the relay busy.
    /// </summary>
    public TimeSpan UnpairedSparseDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Long-poll <c>wait</c> while the phone public key is not known yet.</summary>
    public int WaitingPhoneWaitSeconds { get; init; } = DefaultWaitingPhoneWaitSeconds;

    /// <summary>How long after the QR/code is shown the short window stays active.</summary>
    public TimeSpan QrFastWindow { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Pure choice of the next long-poll window. Short (4 s) only while the QR is
    /// fresh and the phone has never connected; 25 s otherwise (joined, ever joined,
    /// or the code has been shown for longer than the window).
    /// </summary>
    public int WaitSeconds(bool phoneKnown, bool everConnected, TimeSpan sinceCodeShown, TimeSpan? qrWindow = null)
    {
        if (phoneKnown || everConnected)
            return MaxWaitSeconds;

        var window = qrWindow ?? QrFastWindow;
        if (window <= TimeSpan.Zero)
            return MaxWaitSeconds;
        if (sinceCodeShown < TimeSpan.Zero)
            sinceCodeShown = TimeSpan.Zero;

        return sinceCodeShown < window
            ? Math.Clamp(WaitingPhoneWaitSeconds, 1, MaxWaitSeconds)
            : MaxWaitSeconds;
    }

    /// <summary>
    /// Pure choice of the next long-poll window: short until <c>phone_pub</c> arrives,
    /// full <see cref="MaxWaitSeconds"/> afterwards.
    /// </summary>
    public int WaitSecondsFor(string? phonePublicKey) =>
        string.IsNullOrWhiteSpace(phonePublicKey)
            ? Math.Clamp(WaitingPhoneWaitSeconds, 1, MaxWaitSeconds)
            : MaxWaitSeconds;
}
