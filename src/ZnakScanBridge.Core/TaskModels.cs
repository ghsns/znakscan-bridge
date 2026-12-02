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
    string? Title = null);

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
    public int MaxListed { get; init; } = 200;
    public int HashCacheLimit { get; init; } = 2000;
    /// <summary>Hard cap for any In file; larger files are moved to In\rejected without reading.</summary>
    public long MaxTaskFileBytes { get; init; } = 20 * 1024 * 1024;
    /// <summary>Meta-only collect request cap (JSON/CSV header, no code list).</summary>
    public long MaxCollectRequestBytes { get; init; } = CollectTask.MaxBytes;
    /// <summary>
    /// 1С compatibility: after ack copy the last result to <c>Out\result.csv</c>.
    /// The task store also exposes a mutable <see cref="TaskStore.PublishResultAlias"/>.
    /// </summary>
    public bool PublishResultAlias { get; init; }
    public string ResultAliasName { get; init; } = OutRetention.ResultAliasName;
    /// <summary>Test seam: runs after a task file is hashed, before it is re-checked for stability.</summary>
    public Action<string>? AfterHashForTests { get; init; }
}
