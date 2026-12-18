namespace ZnakScanBridge.Core;

public sealed record PackageView(
    string Id,
    string File,
    long Size,
    DateTimeOffset CreatedAt,
    string Sha256,
    string Status,
    string? ClaimedBy,
    string? ClaimedByName,
    DateTimeOffset? ClaimedAt,
    DateTimeOffset? ClaimExpiresAt,
    bool ResultReceived,
    string? ResultName,
    DateTimeOffset? DoneAt,
    string? ProcessedName,
    string? Doc = null,
    string Kind = TaskKind.Task,
    string? RequestId = null,
    string? Title = null,
    bool Consumed = false,
    DateTimeOffset? ConsumedAt = null,
    string? ResultById = null,
    string? ResultByName = null,
    DateTimeOffset? ResultAt = null,
    string? Scenario = null);

/// <summary>
/// Status of a collect request as seen by 1С through <c>GET /scan/task?request_id=…</c>.
/// Unlike <see cref="PackageStatus"/>, a package whose result is available is
/// reported as <see cref="Done"/> even before the local ack, and a deleted result
/// is <see cref="Consumed"/> while the package itself stays in state.json.
/// </summary>
public static class CollectStatus
{
    public const string Pending = "pending";
    public const string Claimed = "claimed";
    public const string Done = "done";
    public const string Consumed = "consumed";
    public const string Missing = "missing";
}

/// <summary>Everything 1С may know about a collect request; never secrets or user paths.</summary>
public sealed record CollectSnapshot(
    string Status,
    string? RequestId,
    string? PackageId,
    string? File,
    string? Title,
    PhoneRef? Claimed,
    PhoneRef? ResultBy,
    string? ResultFile,
    long ResultSize,
    string? ResultSha256,
    /// <summary>Absolute path in Out; the HTTP layer does not expose it, it only reads the file.</summary>
    string? ResultPath,
    string? Kind = null,
    string? Scenario = null);

/// <summary>Who took the request or sent the result: id, human name, when. No tokens.</summary>
public sealed record PhoneRef(string? Id, string? Name, DateTimeOffset? At);

/// <summary>Phone identity seen in queue history (claims and results).</summary>
public sealed record PhoneActivity(string Id, string? Name, DateTimeOffset? LastSeenAt);

public enum ConsumeStatus
{
    Deleted,
    Already,
    NotFound,
    NotReady,
    Failed,
}

public sealed record ConsumeOutcome(
    ConsumeStatus Status,
    string? RequestId,
    string? File,
    /// <summary>For <see cref="ConsumeStatus.NotReady"/>: pending/claimed/missing.</summary>
    string? PackageStatus = null,
    string? Detail = null);

public sealed record PackageChange(
    IReadOnlyList<string> AddedPending,
    int PendingCount,
    int ClaimedCount,
    bool FirstScan,
    bool Changed);

public enum ClaimStatus
{
    Ok,
    NotFound,
    ClaimedByOther,
    Done,
    Missing,
    Error,
}

public sealed record ClaimOutcome(ClaimStatus Status, PackageView? Task, string? Message = null);

public enum ReleaseStatus
{
    Ok,
    AlreadyPending,
    NotFound,
    Done,
    Missing,
    ResultReceived,
    NotOwner,
    Error,
}

public sealed record ReleaseOutcome(
    ReleaseStatus Status,
    PackageView? Task,
    string? PreviousClaim = null,
    string? Message = null);

public enum AckStatus
{
    Ok,
    AlreadyDone,
    NotFound,
    FileBusy,
    Error,
    NotOwner,
    NotClaimed,
}

public sealed record AckOutcome(
    AckStatus Status,
    PackageView? Task,
    string? ProcessedPath = null,
    bool Deleted = false,
    string? Message = null);

public enum ResultStatus
{
    Ok,
    NotFound,
    Conflict,
    Error,
}

public sealed record PackageDetails(
    PackageView Task,
    DateTimeOffset? ResultReceivedAt,
    string? ResultPath,
    string? ProcessedPath,
    bool Deleted);

public sealed record SavedResult(
    string TaskId,
    string Task,
    string Name,
    string FullPath,
    long Size,
    string Sha256,
    DateTimeOffset SavedAt,
    bool Duplicate = false);

public sealed record ResultOutcome(ResultStatus Status, SavedResult? Saved, string? Message = null);

public sealed record UploadedFile(
    string RequestedName,
    string Name,
    string FullPath,
    long Size,
    string Sha256);

public sealed class TaskStoreOptions
{
    public TimeSpan StableAge { get; init; } = TimeSpan.FromMilliseconds(1500);
    public TimeSpan ClaimTtl { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Short lease on a relay claim while the POST is in flight; released if the Bridge crashes.</summary>
    public TimeSpan RelaySendLeaseTtl { get; init; } = TimeSpan.FromMinutes(2);
    public int MaxListed { get; init; } = 200;
    public int HashCacheLimit { get; init; } = 2000;
    /// <summary>Hard cap for any In file; larger files are moved to In\rejected without reading.</summary>
    public long MaxTaskFileBytes { get; init; } = 20 * 1024 * 1024;
    /// <summary>Meta-only collect request cap (JSON/CSV header, no code list).</summary>
    public long MaxCollectRequestBytes { get; init; } = CollectTask.MaxBytes;
    /// <summary>Test seam: runs after a task file is hashed, before it is re-checked for stability.</summary>
    public Action<string>? AfterHashForTests { get; init; }
}
