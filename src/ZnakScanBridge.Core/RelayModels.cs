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
    DateTimeOffset? ExpiresAt);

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
    bool Sparse = false)
{
    public bool Enabled => State != RelayState.Disabled;
    public bool IsConnected => State == RelayState.Connected;
}

/// <summary>
/// Long-poll cadence. Currently (with no messages and no files in In) the poller
/// falls back to one request per <see cref="SparseDelay"/> to save relay quota.
/// </summary>
public sealed record RelayPollPolicy(TimeSpan IdleAfter, TimeSpan SparseDelay)
{
    public static RelayPollPolicy Default { get; } =
        new(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60));
}
