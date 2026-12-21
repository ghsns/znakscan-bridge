using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>
/// The queue: scans In, keeps package state (pending / claimed / done) in state.json,
/// enforces claim TTL and moves acked files to Processed (or deletes them).
/// Thread-safe; long-polling uses a change signal with a version guard.
/// </summary>
public sealed class TaskStore : IDisposable
{
    private sealed record HashCacheEntry(long Length, long LastWriteTicks, string Sha256);

    private readonly object _gate = new();
    private readonly PackageStateStore _states;
    private readonly TaskStoreOptions _options;
    private readonly TimeProvider _time;
    private readonly BridgeLog? _log;
    private readonly ChangeSignal _signal = new();
    private readonly Dictionary<string, HashCacheEntry> _hashCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenPending = new(StringComparer.Ordinal);
    private string _inDir;
    private string _outDir;
    private string _processedDir;
    private bool _deleteAfterProcess;
    private int _lastPendingCount = -1;
    private int _lastClaimedCount = -1;
    private bool _firstSnapshot = true;
    private long _version;
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private readonly HashSet<string> _unstableLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rejectedLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _quarantineFailed = new(StringComparer.OrdinalIgnoreCase);

    public TaskStore(
        string inDir,
        string outDir,
        string processedDir,
        string statePath,
        TaskStoreOptions? options = null,
        TimeProvider? time = null,
        BridgeLog? log = null)
    {
        _inDir = Path.GetFullPath(inDir);
        _outDir = Path.GetFullPath(outDir);
        _processedDir = Path.GetFullPath(processedDir);
        _options = options ?? new TaskStoreOptions();
        _time = time ?? TimeProvider.System;
        _log = log;
        _states = new PackageStateStore(statePath);
        if (_states.LoadWarning is { } warning)
            _log?.Warn(warning);
        EnsureDirectories();
    }

    public event Action<PackageChange>? Changed;

    /// <summary>
    /// Raised (outside the store lock) after packages were released back to
    /// <see cref="PackageStatus.Pending"/>. The relay uses it to allow sending the
    /// same package to the phone again.
    /// </summary>
    public event Action<IReadOnlyList<string>>? Released;

    /// <summary>Owner id of a package handed over through the relay (internet mode).</summary>
    public const string RelayDevice = "relay";

    /// <summary>Human name shown in the queue for a relay claim.</summary>
    public const string RelayDeviceName = "Телефон (интернет)";

    public string InDir { get { lock (_gate) return _inDir; } }
    public string OutDir { get { lock (_gate) return _outDir; } }
    public string ProcessedDir { get { lock (_gate) return _processedDir; } }
    public bool DeleteAfterProcess { get { lock (_gate) return _deleteAfterProcess; } }
    public TimeSpan ClaimTtl => _options.ClaimTtl;
    public TimeSpan RelaySendLeaseTtl =>
        _options.RelaySendLeaseTtl > TimeSpan.Zero ? _options.RelaySendLeaseTtl : TimeSpan.FromMinutes(2);

    public void Configure(string inDir, string outDir, string processedDir, bool deleteAfterProcess)
    {
        lock (_gate)
        {
            _inDir = Path.GetFullPath(inDir);
            _outDir = Path.GetFullPath(outDir);
            _processedDir = Path.GetFullPath(processedDir);
            _deleteAfterProcess = deleteAfterProcess;
            _hashCache.Clear();
            EnsureDirectories();
            _lastPendingCount = -1;
            _lastClaimedCount = -1;
        }

        Refresh();
    }

    public IReadOnlyList<PackageView> Refresh()
    {
        PackageChange change;
        IReadOnlyList<PackageView> views;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);
            views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: false);
            if (change.Changed)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (change.Changed)
            RaiseChanged(change);

        return views;
    }

    public IReadOnlyList<PackageView> GetTasks(string? statusFilter = null)
    {
        var views = Refresh();
        return Filter(views, statusFilter);
    }

    public PackageView? GetTaskView(string id)
    {
        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            var state = _states.Get(id);
            return state is null ? null : ToView(state);
        }
    }

    /// <summary>
    /// Active (<see cref="PackageStatus.Pending"/>/<see cref="PackageStatus.Claimed"/>)
    /// package with this request id, regardless of kind, or null. Used by
    /// <c>POST /scan/task</c> to answer 409 before creating a second file for the
    /// same request.
    /// </summary>
    public PackageView? FindActiveRequest(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
            return null;

        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            var state = FindActiveRequestLocked(requestId.Trim(), exceptId: null);
            return state is null ? null : ToView(state);
        }
    }

    /// <summary>Backward-compatible alias for <see cref="FindActiveRequest"/>.</summary>
    public PackageView? FindActiveCollect(string requestId) => FindActiveRequest(requestId);

    /// <summary>
    /// Latest package with this request id (collect or HTTP task), including
    /// done/consumed/missing ones, or null. Public: <c>GET/DELETE /scan/task?request_id=…</c>
    /// must see the finished request too, not only an active one.
    /// </summary>
    public PackageDetails? FindRequest(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
            return null;

        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            var state = FindRequestLocked(requestId.Trim());
            return state is null ? null : ToDetails(state);
        }
    }

    /// <summary>Backward-compatible alias for <see cref="FindRequest"/>.</summary>
    public PackageDetails? FindCollect(string requestId) => FindRequest(requestId);

    /// <summary>
    /// Request status for 1С: no user paths and no secrets, only the request
    /// id, the package, the request file name and (when available) the result.
    /// Works for collect and HTTP <c>type=task</c> packages.
    /// </summary>
    public CollectSnapshot GetRequest(string requestId)
    {
        var id = (requestId ?? "").Trim();
        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            var state = id.Length == 0 ? null : FindRequestLocked(id);
            return state is null
                ? new CollectSnapshot(CollectStatus.Missing, id.Length == 0 ? null : id,
                    null, null, null, null, null, null, 0, null, null, null, null)
                : BuildCollectSnapshotLocked(state);
        }
    }

    /// <summary>Backward-compatible alias for <see cref="GetRequest"/>.</summary>
    public CollectSnapshot GetCollect(string requestId) => GetRequest(requestId);

    /// <summary>
    /// 1С has processed the result: delete exactly that result file from Out and
    /// mark the package as consumed. Works for collect and HTTP task packages.
    /// The package stays in state.json, so a repeated delete answers
    /// <see cref="ConsumeStatus.Already"/> instead of an error. A pending/claimed
    /// request is <see cref="ConsumeStatus.NotReady"/>; the request file in In and
    /// every other result are never touched.
    /// </summary>
    public ConsumeOutcome ConsumeRequest(string requestId)
    {
        var id = (requestId ?? "").Trim();
        ConsumeOutcome outcome;
        PackageChange change;
        var notify = false;

        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);
            var state = id.Length == 0 ? null : FindRequestLocked(id);

            if (state is null)
            {
                outcome = new ConsumeOutcome(ConsumeStatus.NotFound, id.Length == 0 ? null : id, null);
            }
            else if (state.ConsumedAt is not null)
            {
                outcome = new ConsumeOutcome(ConsumeStatus.Already, state.RequestId ?? id, state.ResultName, state.Status);
            }
            else
            {
                var path = SafeResultPath(state.ResultPath);
                var exists = path is not null && FileExists(path);
                var ready = state.Status == PackageStatus.Done || state.ResultReceivedAt is not null;

                if (!exists)
                {
                    if (ready)
                    {
                        // The result was already removed (retention or a previous
                        // delete of a package written before ConsumedAt existed).
                        state.ConsumedAt = now;
                        _states.Put(state);
                        if (TrySaveLocked("consume collect"))
                        {
                            notify = true;
                            outcome = new ConsumeOutcome(ConsumeStatus.Already, state.RequestId ?? id, state.ResultName, state.Status);
                        }
                        else
                        {
                            outcome = new ConsumeOutcome(ConsumeStatus.Failed, state.RequestId ?? id, state.ResultName,
                                state.Status, _states.LastSaveError ?? "state save failed");
                        }
                    }
                    else
                    {
                        outcome = new ConsumeOutcome(ConsumeStatus.NotReady, state.RequestId ?? id, null, state.Status);
                    }
                }
                else
                {
                    var name = Path.GetFileName(path!);
                    if (!name.StartsWith("result_", StringComparison.OrdinalIgnoreCase))
                    {
                        // Defensive: never delete anything that is not this result.
                        outcome = new ConsumeOutcome(ConsumeStatus.Failed, state.RequestId ?? id, name, state.Status,
                            "unexpected result file name");
                    }
                    else
                    {
                        try
                        {
                            File.Delete(path!);
                            state.ConsumedAt = now;
                            _states.Put(state);
                            if (TrySaveLocked("consume request"))
                            {
                                notify = true;
                                _log?.Info($"Результат задания «{state.RequestId ?? id}» забран 1С и удалён: {name}.");
                                outcome = new ConsumeOutcome(ConsumeStatus.Deleted, state.RequestId ?? id, name, state.Status);
                            }
                            else
                            {
                                outcome = new ConsumeOutcome(ConsumeStatus.Failed, state.RequestId ?? id, name, state.Status,
                                    _states.LastSaveError ?? "state save failed");
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _log?.Error($"Не удалось удалить результат сбора «{state.RequestId ?? id}»", ex);
                            outcome = new ConsumeOutcome(ConsumeStatus.Failed, state.RequestId ?? id, name, state.Status, ex.Message);
                        }
                    }
                }
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: notify);
            if (notify)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (notify)
            RaiseChanged(change);
        return outcome;
    }

    /// <summary>Backward-compatible alias for <see cref="ConsumeRequest"/>.</summary>
    public ConsumeOutcome ConsumeCollect(string requestId) => ConsumeRequest(requestId);

    /// <summary>
    /// Distinct phones seen in queue history (claims and results), newest first.
    /// Used by <c>GET /scan/phones</c> to keep ids consistent with
    /// <c>claimed.id</c>/<c>result_by.id</c> even for a revoked or removed session.
    /// No tokens, keys or addresses are returned.
    /// </summary>
    public IReadOnlyList<PhoneActivity> GetPhoneActivity()
    {
        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            var map = new Dictionary<string, (string? Name, DateTimeOffset? At)>(StringComparer.OrdinalIgnoreCase);

            void Add(string? id, string? name, DateTimeOffset? at)
            {
                if (string.IsNullOrWhiteSpace(id))
                    return;

                var key = id.Trim();
                var cleanName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
                if (!map.TryGetValue(key, out var existing))
                {
                    map[key] = (cleanName, at);
                    return;
                }

                var newer = at is { } value && (existing.At is null || value > existing.At);
                map[key] = (cleanName ?? existing.Name, newer ? at : existing.At);
            }

            foreach (var s in _states.All())
            {
                Add(s.ClaimedBy, s.ClaimedByName, s.ClaimedAt);
                Add(s.ResultById, s.ResultByName, s.ResultAt ?? s.ResultReceivedAt);
            }

            return map
                .Select(p => new PhoneActivity(p.Key, p.Value.Name, p.Value.At))
                .OrderByDescending(p => p.LastSeenAt ?? DateTimeOffset.MinValue)
                .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>
    /// Registers a collect file that was just written to In by <c>POST /scan/task</c>,
    /// without waiting for the watcher's stable-age window (the file is complete before
    /// it becomes visible). Ids are computed exactly like <see cref="ScanLocked"/>, so
    /// the next scan keeps the same package.
    /// Returns null when the same request id is already active (the caller must delete
    /// its own file) or the file cannot be read.
    /// </summary>
    public PackageView? TryRegisterCollectFile(string fileName, string requestId, string? title)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(requestId))
            return null;

        PackageChange change;
        PackageView? view = null;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var path = Path.Combine(_inDir, fileName);
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > _options.MaxCollectRequestBytes)
                return null;

            var sha = TryHash(path, fi);
            if (sha is null)
                return null;

            var id = ComputeId(fi.Name, fi.Length, fi.LastWriteTimeUtc, sha);
            var duplicate = FindActiveRequestLocked(requestId, id);
            if (duplicate is not null)
                return null;

            var state = _states.Get(id);
            if (state is null)
            {
                state = new PackageState
                {
                    Id = id,
                    FileName = fi.Name,
                    Size = fi.Length,
                    Sha256 = sha,
                    Doc = null,
                    Kind = TaskKind.Collect,
                    RequestId = requestId,
                    Title = title,
                    CreatedAt = SafeCreatedAt(fi, now),
                    FirstSeenAt = now,
                    Status = PackageStatus.Pending,
                };
                _states.Put(state);
                if (!TrySaveLocked("register collect"))
                    return null;
                _log?.Info($"Запрос сбора «{requestId}» создан по HTTP: {fi.Name}.");
            }
            else if (state.Status == PackageStatus.Missing)
            {
                state.Status = state.ResultReceivedAt is null ? PackageStatus.Pending : PackageStatus.Claimed;
                state.ClaimedAt = null;
                state.ClaimExpiresAt = null;
                state.ClaimedByName = null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                if (!TrySaveLocked("register collect"))
                    return null;
            }

            view = ToView(state);

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: true);
            Interlocked.Increment(ref _version);
            _signal.Pulse();
        }

        RaiseChanged(change);
        return view;
    }

    /// <summary>
    /// Registers an HTTP <c>type=task</c> file just written to In by
    /// <c>POST /scan/task</c>, without waiting for the watcher's stable-age window.
    /// The package is an ordinary <see cref="TaskKind.Task"/> with the request id,
    /// title and scenario attached so GET/DELETE and the relay can use it.
    /// Returns null when the same request id is already active (the caller must
    /// delete its own file) or the file cannot be read.
    /// </summary>
    public PackageView? TryRegisterHttpTaskFile(
        string fileName,
        string requestId,
        string? title,
        string scenario)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(requestId) ||
            string.IsNullOrWhiteSpace(scenario))
            return null;

        PackageChange change;
        PackageView? view = null;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var path = Path.Combine(_inDir, fileName);
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > _options.MaxTaskFileBytes)
                return null;

            var sha = TryHash(path, fi);
            if (sha is null)
                return null;

            var id = ComputeId(fi.Name, fi.Length, fi.LastWriteTimeUtc, sha);
            var duplicate = FindActiveRequestLocked(requestId, id);
            if (duplicate is not null)
                return null;

            var state = _states.Get(id);
            if (state is null)
            {
                state = new PackageState
                {
                    Id = id,
                    FileName = fi.Name,
                    Size = fi.Length,
                    Sha256 = sha,
                    Doc = TaskDocument.ReadFromTaskFile(path) ?? TaskDocument.FromFileName(fi.Name),
                    Kind = TaskKind.Task,
                    RequestId = requestId,
                    Title = title,
                    Scenario = scenario,
                    CreatedAt = SafeCreatedAt(fi, now),
                    FirstSeenAt = now,
                    Status = PackageStatus.Pending,
                };
                _states.Put(state);
                if (!TrySaveLocked("register http task"))
                    return null;
                _log?.Info($"Задание «{requestId}» ({scenario}) создано по HTTP: {fi.Name}.");
            }
            else
            {
                var dirty = false;
                if (state.Status == PackageStatus.Missing)
                {
                    state.Status = state.ResultReceivedAt is null ? PackageStatus.Pending : PackageStatus.Claimed;
                    state.ClaimedAt = null;
                    state.ClaimExpiresAt = null;
                    state.ClaimedByName = null;
                    state.RelaySendStartedAt = null;
                    dirty = true;
                }

                if (!string.Equals(state.Kind, TaskKind.Task, StringComparison.Ordinal))
                {
                    state.Kind = TaskKind.Task;
                    dirty = true;
                }
                if (!string.Equals(state.RequestId, requestId, StringComparison.Ordinal))
                {
                    state.RequestId = requestId;
                    dirty = true;
                }
                if (!string.Equals(state.Title, title, StringComparison.Ordinal))
                {
                    state.Title = title;
                    dirty = true;
                }
                if (!string.Equals(state.Scenario, scenario, StringComparison.Ordinal))
                {
                    state.Scenario = scenario;
                    dirty = true;
                }

                if (dirty)
                {
                    _states.Put(state);
                    if (!TrySaveLocked("register http task"))
                        return null;
                }
            }

            view = ToView(state);

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: true);
            Interlocked.Increment(ref _version);
            _signal.Pulse();
        }

        RaiseChanged(change);
        return view;
    }

    public PackageDetails? GetTaskDetails(string id)
    {
        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            var state = _states.Get(id);
            return state is null ? null : ToDetails(state);
        }
    }

    public async Task<IReadOnlyList<PackageView>> WaitForTasksAsync(
        TimeSpan wait,
        string? statusFilter,
        CancellationToken cancellationToken)
    {
        var views = Refresh();

        var wantsPending = statusFilter is null or "" or "all" or "waiting" or PackageStatus.Pending;
        if (wait <= TimeSpan.Zero || !wantsPending ||
            Filter(views, statusFilter).Any(v => v.Status == PackageStatus.Pending && !v.ResultReceived))
            return Filter(views, statusFilter);

        var deadline = DateTimeOffset.UtcNow + wait;
        if (wait > TimeSpan.FromSeconds(60))
            deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;

            var chunk = remaining > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : remaining;
            var version = Volatile.Read(ref _version);
            await _signal.WaitAsync(chunk, cancellationToken).ConfigureAwait(false);

            views = Refresh();
            if (Volatile.Read(ref _version) != version ||
                Filter(views, statusFilter).Any(v => v.Status == PackageStatus.Pending && !v.ResultReceived))
                break;
        }

        return Filter(views, statusFilter);
    }

    public ClaimOutcome Claim(string id, string device, string? deviceName = null)
    {
        ClaimOutcome outcome;
        PackageChange change;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);

            var state = _states.Get(id);
            var sameDevice = state is not null && SameDevice(state.ClaimedBy, device);
            if (state is null)
            {
                outcome = new ClaimOutcome(ClaimStatus.NotFound, null, "task not found");
            }
            else if (state.Status == PackageStatus.Done)
            {
                outcome = new ClaimOutcome(ClaimStatus.Done, ToView(state), "task already done");
            }
            else if (state.Status == PackageStatus.Missing)
            {
                outcome = new ClaimOutcome(ClaimStatus.Missing, ToView(state), "task file is missing");
            }
            else if (state.Status == PackageStatus.Claimed &&
                     !sameDevice &&
                     (state.ClaimExpiresAt is null || state.ClaimExpiresAt > now))
            {
                outcome = new ClaimOutcome(ClaimStatus.ClaimedByOther, ToView(state), "task is claimed by another device");
            }
            else
            {
                state.Status = PackageStatus.Claimed;
                state.ClaimedBy = string.IsNullOrWhiteSpace(device) ? "unknown" : device;
                if (!string.IsNullOrWhiteSpace(deviceName))
                    state.ClaimedByName = deviceName.Trim();
                else if (!sameDevice)
                    state.ClaimedByName = null;
                state.ClaimedAt = now;
                state.ClaimExpiresAt = state.ResultReceivedAt is null ? now + _options.ClaimTtl : null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                if (!TrySaveLocked("claim task"))
                {
                    outcome = new ClaimOutcome(ClaimStatus.Error, _states.Get(id) is { } rolledBack ? ToView(rolledBack) : null,
                        _states.LastSaveError ?? "state save failed");
                }
                else
                {
                    outcome = new ClaimOutcome(ClaimStatus.Ok, ToView(state));
                    var who = state.ClaimedByName is { Length: > 0 } ? $"{state.ClaimedByName} / {state.ClaimedBy}" : state.ClaimedBy;
                    _log?.Info($"Задание {state.FileName} взято в работу ({who}).");
                }
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: true);
            Interlocked.Increment(ref _version);
            _signal.Pulse();
        }

        RaiseChanged(change);
        return outcome;
    }

    /// <summary>
    /// Internet mode: the phone never calls <c>/task/claim</c>, so the Bridge marks the
    /// package as handed over right after a successful relay POST. The claim has no TTL
    /// — it must not revert on its own, otherwise the same file would be sent twice.
    /// The operator can release it from the queue at any time.
    /// </summary>
    public bool MarkSentToPhone(string id, string? deviceName = null)
    {
        PackageChange change;
        bool marked;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);

            var state = _states.Get(id);
            marked = state is not null &&
                     state.Status is not (PackageStatus.Done or PackageStatus.Missing);
            if (marked && state is not null)
            {
                state.Status = PackageStatus.Claimed;
                state.ClaimedBy = RelayDevice;
                state.ClaimedByName = string.IsNullOrWhiteSpace(deviceName)
                    ? RelayDeviceName
                    : deviceName.Trim();
                state.ClaimedAt = now;
                state.ClaimExpiresAt = null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                if (!TrySaveLocked("mark sent"))
                {
                    marked = false;
                }
                else
                {
                    _log?.Info($"Задание {state.FileName} отправлено в интернет: ожидание результата.");
                }
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: marked);
            if (marked)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (marked)
            RaiseChanged(change);
        return marked;
    }

    /// <summary>
    /// Atomically hands a pending package to one internet-mode phone. Returns false
    /// when the package is no longer free (another session or a local phone took it),
    /// so the same file can never be sent to two phones.
    /// </summary>
    public bool TryClaimForRelay(string id, string ownerId, string? ownerName) =>
        TryClaimForRelay(id, ownerId, ownerName, sendLeaseTtl: null);

    /// <summary>
    /// Atomically hands a pending package to a relay session. With a non-null
    /// <paramref name="sendLeaseTtl"/> the claim is a short-lived send-in-progress
    /// lease (released on failure, expiry or restart); after a successful POST the
    /// caller promotes it with <see cref="ConfirmRelaySend"/>. Without a lease the
    /// claim is permanent (migration/already-delivered path).
    /// </summary>
    public bool TryClaimForRelay(string id, string ownerId, string? ownerName, TimeSpan? sendLeaseTtl)
    {
        PackageChange change;
        bool claimed;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);

            var state = _states.Get(id);
            claimed = state is not null &&
                      state.Status == PackageStatus.Pending &&
                      state.ResultReceivedAt is null;
            if (claimed && state is not null)
            {
                state.Status = PackageStatus.Claimed;
                state.ClaimedBy = string.IsNullOrWhiteSpace(ownerId) ? RelayDevice : ownerId.Trim();
                state.ClaimedByName = string.IsNullOrWhiteSpace(ownerName)
                    ? RelayDeviceName
                    : ownerName.Trim();
                state.ClaimedAt = now;
                if (sendLeaseTtl is { } ttl)
                {
                    var lease = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromMinutes(2);
                    state.ClaimExpiresAt = now + lease;
                    state.RelaySendStartedAt = now;
                }
                else
                {
                    state.ClaimExpiresAt = null;
                    state.RelaySendStartedAt = null;
                }
                _states.Put(state);
                if (!TrySaveLocked("claim relay send"))
                {
                    claimed = false;
                }
                else
                {
                    _log?.Info(sendLeaseTtl is null
                        ? $"Задание {state.FileName} отправлено в интернет ({state.ClaimedByName})."
                        : $"Задание {state.FileName} готовится к отправке в интернет ({state.ClaimedByName}).");
                }
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: claimed);
            if (claimed)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (claimed)
            RaiseChanged(change);
        return claimed;
    }

    /// <summary>
    /// The relay POST succeeded: turn the short send lease into a permanent claim
    /// (no TTL) so the package is never sent twice after an overlap/restart.
    /// </summary>
    public bool ConfirmRelaySend(string id, string ownerId)
    {
        PackageChange change;
        bool confirmed;
        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            var state = _states.Get(id);
            confirmed = state is not null &&
                        state.Status == PackageStatus.Claimed &&
                        state.ResultReceivedAt is null &&
                        SameDevice(state.ClaimedBy, string.IsNullOrWhiteSpace(ownerId) ? RelayDevice : ownerId.Trim());
            if (confirmed && state is not null)
            {
                state.ClaimExpiresAt = null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                if (!TrySaveLocked("confirm relay send"))
                    confirmed = false;
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: confirmed);
            if (confirmed)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (confirmed)
            RaiseChanged(change);
        return confirmed;
    }

    /// <summary>
    /// The phone reported a new operator-visible name inside an encrypted relay
    /// message: rename the still-active claims of this relay session so the queue
    /// shows the same name as for a local phone. History (received results and
    /// operations already written) keeps the name it had at that moment.
    /// </summary>
    public int RenameRelayClaims(string ownerId, string? claimName)
    {
        var owner = (ownerId ?? "").Trim();
        if (owner.Length == 0)
            return 0;
        var name = string.IsNullOrWhiteSpace(claimName) ? RelayDeviceName : claimName.Trim();

        var updated = 0;
        PackageChange change;
        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            foreach (var state in _states.All())
            {
                if (state.Status != PackageStatus.Claimed ||
                    state.ResultReceivedAt is not null ||
                    !string.Equals(state.ClaimedBy, owner, StringComparison.Ordinal) ||
                    string.Equals(state.ClaimedByName, name, StringComparison.Ordinal))
                    continue;
                state.ClaimedByName = name;
                _states.Put(state);
                updated++;
            }

            if (updated > 0 && !TrySaveLocked("rename relay claims"))
                updated = 0;

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: updated > 0);
            if (updated > 0)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (updated > 0)
            RaiseChanged(change);
        return updated;
    }

    /// <summary>
    /// Startup reconciliation: a relay claim that still carries a send lease or
    /// finite TTL was interrupted before a confirmed POST. Return it to Pending so
    /// the dispatcher can resend it; packages already in relay <c>sent</c> are
    /// re-claimed permanently afterwards by <c>RelayService.MigrateDeliveredClaims</c>.
    /// </summary>
    public int ReconcileInterruptedRelaySends()
    {
        var released = new List<string>();
        PackageChange change;
        lock (_gate)
        {
            ScanLocked(_time.GetUtcNow());
            foreach (var state in _states.All())
            {
                if (state.Status != PackageStatus.Claimed || state.ResultReceivedAt is not null)
                    continue;
                var relayOwner = IsRelayOwner(state.ClaimedBy);
                var unconfirmedLease = state.RelaySendStartedAt is not null ||
                                       (relayOwner && state.ClaimExpiresAt is not null);
                if (!unconfirmedLease || !relayOwner)
                    continue;

                state.Status = PackageStatus.Pending;
                state.ClaimedBy = null;
                state.ClaimedByName = null;
                state.ClaimedAt = null;
                state.ClaimExpiresAt = null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                released.Add(state.Id);
            }

            if (released.Count > 0 && !TrySaveLocked("reconcile relay leases"))
                released.Clear();

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: released.Count > 0);
            if (released.Count > 0)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (released.Count > 0)
        {
            RaiseChanged(change);
            RaiseReleased(released);
        }
        return released.Count;
    }

    private static bool IsRelayOwner(string? owner) =>
        !string.IsNullOrWhiteSpace(owner) &&
        (string.Equals(owner.Trim(), RelayDevice, StringComparison.OrdinalIgnoreCase) ||
         owner.Trim().StartsWith(RelayDevice + ":", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Manual release: clears the claim regardless of TTL. Idempotent for an already
    /// pending package. Does not reopen a package whose result was already received
    /// (that one must be acked) or a done package. When <paramref name="owner"/> is
    /// given, only the device that currently holds the claim may release it.
    /// </summary>
    public ReleaseOutcome Release(string id, string? owner = null)
    {
        ReleaseOutcome outcome;
        PackageChange change;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);

            var state = _states.Get(id);
            var ownerMatches = owner is not null && state is not null && SameDevice(state.ClaimedBy, owner);
            if (state is null)
            {
                outcome = new ReleaseOutcome(ReleaseStatus.NotFound, null, Message: "task not found");
            }
            else if (owner is not null &&
                     state.Status != PackageStatus.Pending &&
                     state.Status != PackageStatus.Missing &&
                     !ownerMatches)
            {
                outcome = new ReleaseOutcome(ReleaseStatus.NotOwner, ToView(state),
                    Message: "task is claimed by another device");
            }
            else if (state.Status == PackageStatus.Done)
            {
                outcome = new ReleaseOutcome(ReleaseStatus.Done, ToView(state), Message: "task already done");
            }
            else if (state.Status == PackageStatus.Missing)
            {
                outcome = new ReleaseOutcome(ReleaseStatus.Missing, ToView(state), Message: "task file is missing");
            }
            else if (state.ResultReceivedAt is not null)
            {
                outcome = new ReleaseOutcome(ReleaseStatus.ResultReceived, ToView(state), Message: "result already received; use ack");
            }
            else if (state.Status == PackageStatus.Pending)
            {
                outcome = new ReleaseOutcome(ReleaseStatus.AlreadyPending, ToView(state));
            }
            else
            {
                var previous = state.ClaimedByName is { Length: > 0 }
                    ? $"{state.ClaimedByName} / {state.ClaimedBy}"
                    : state.ClaimedBy;
                state.Status = PackageStatus.Pending;
                state.ClaimedBy = null;
                state.ClaimedByName = null;
                state.ClaimedAt = null;
                state.ClaimExpiresAt = null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                if (!TrySaveLocked("release task"))
                {
                    outcome = new ReleaseOutcome(ReleaseStatus.Error,
                        _states.Get(id) is { } rolledBack ? ToView(rolledBack) : null,
                        Message: _states.LastSaveError ?? "state save failed");
                }
                else
                {
                    outcome = new ReleaseOutcome(ReleaseStatus.Ok, ToView(state), previous);
                    _log?.Info($"Задание {state.FileName} освобождено вручную (было: {previous ?? "—"}).");
                }
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: true);
            Interlocked.Increment(ref _version);
            _signal.Pulse();
        }

        RaiseChanged(change);
        if (outcome.Status == ReleaseStatus.Ok && outcome.Task is { } releasedTask)
            RaiseReleased(new[] { releasedTask.Id });
        return outcome;
    }

    /// <summary>
    /// Frees every claim this device holds. Called when the phone is revoked: its
    /// token no longer works, so it can never ack — the packages would otherwise
    /// hang until the claim TTL (10 minutes). Matches by device id and, because an
    /// older client sent its operator name as the claim owner, by that name too.
    /// </summary>
    public int ReleaseClaimsByDevice(string deviceId, string? deviceName = null)
    {
        var id = (deviceId ?? "").Trim();
        var name = (deviceName ?? "").Trim();
        if (id.Length == 0 && name.Length == 0)
            return 0;

        var released = 0;
        var releasedIds = new List<string>();
        PackageChange change;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);
            foreach (var state in _states.All())
            {
                if (state.Status != PackageStatus.Claimed || state.ResultReceivedAt is not null)
                    continue;
                var matches = (id.Length > 0 && SameDevice(state.ClaimedBy, id)) ||
                              (name.Length > 0 && SameDevice(state.ClaimedBy, name)) ||
                              (name.Length > 0 && SameDevice(state.ClaimedByName, name));
                if (!matches)
                    continue;

                var previous = state.ClaimedByName is { Length: > 0 }
                    ? $"{state.ClaimedByName} / {state.ClaimedBy}"
                    : state.ClaimedBy;
                state.Status = PackageStatus.Pending;
                state.ClaimedBy = null;
                state.ClaimedByName = null;
                state.ClaimedAt = null;
                state.ClaimExpiresAt = null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                _log?.Info($"Задание {state.FileName} освобождено: устройство отозвано (было: {previous ?? "—"}).");
                releasedIds.Add(state.Id);
                released++;
            }

            if (released > 0 && !TrySaveLocked("release claims by device"))
            {
                released = 0;
                releasedIds.Clear();
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: released > 0);
            if (released > 0)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (released > 0)
        {
            RaiseChanged(change);
            RaiseReleased(releasedIds);
        }
        return released;
    }

    /// <summary>Frees all claims (revoke-all); returns how many packages came back.</summary>
    public int ReleaseAllClaims()
    {
        var released = 0;
        var releasedIds = new List<string>();
        PackageChange change;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);
            foreach (var state in _states.All())
            {
                if (state.Status != PackageStatus.Claimed || state.ResultReceivedAt is not null)
                    continue;
                state.Status = PackageStatus.Pending;
                state.ClaimedBy = null;
                state.ClaimedByName = null;
                state.ClaimedAt = null;
                state.ClaimExpiresAt = null;
                state.RelaySendStartedAt = null;
                _states.Put(state);
                releasedIds.Add(state.Id);
                released++;
            }

            if (released > 0 && !TrySaveLocked("release all claims"))
            {
                released = 0;
                releasedIds.Clear();
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: released > 0);
            if (released > 0)
            {
                Interlocked.Increment(ref _version);
                _signal.Pulse();
            }
        }

        if (released > 0)
        {
            RaiseChanged(change);
            RaiseReleased(releasedIds);
        }
        return released;
    }

    /// <summary>
    /// Finishes a package: moves its source to Processed (or deletes it) and marks it
    /// done. When <paramref name="owner"/> is given, only the device holding the claim
    /// may ack; another device or an unclaimed package is refused without touching
    /// any file.
    /// </summary>
    public AckOutcome Ack(string id, bool? deleteOverride = null, string? owner = null)
    {
        AckOutcome outcome;
        PackageChange change;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);

            var state = _states.Get(id);
            var ownerMatches = owner is not null && state is not null && SameDevice(state.ClaimedBy, owner);
            if (state is null)
            {
                outcome = new AckOutcome(AckStatus.NotFound, null, Message: "task not found");
            }
            else if (owner is not null &&
                     state.Status is not (PackageStatus.Pending or PackageStatus.Missing) &&
                     !ownerMatches)
            {
                outcome = new AckOutcome(AckStatus.NotOwner, ToView(state),
                    Message: "task is claimed by another device");
            }
            else if (owner is not null &&
                     state.Status is PackageStatus.Pending or PackageStatus.Missing)
            {
                outcome = new AckOutcome(AckStatus.NotClaimed, ToView(state),
                    Message: "task is not claimed; claim it before ack");
            }
            else if (state.Status == PackageStatus.Done)
            {
                outcome = new AckOutcome(AckStatus.AlreadyDone, ToView(state), state.ProcessedPath, state.DeletedAfterProcess);
            }
            else
            {
                var delete = deleteOverride ?? _deleteAfterProcess;
                var source = SafePath(_inDir, state.FileName);
                string? processedPath = null;
                var deleted = false;
                DateTime sourceWriteUtc = default;
                var hasSourceWrite = false;

                try
                {
                    if (source is not null && File.Exists(source))
                    {
                        try
                        {
                            sourceWriteUtc = File.GetLastWriteTimeUtc(source);
                            hasSourceWrite = true;
                        }
                        catch { /* keep id based on existing mtime */ }

                        if (delete)
                        {
                            File.Delete(source);
                            deleted = true;
                        }
                        else
                        {
                            Directory.CreateDirectory(_processedDir);
                            var destination = FileNames.UniquePath(_processedDir, Path.GetFileName(source));
                            File.Move(source, destination);
                            processedPath = destination;
                            try { File.SetLastWriteTimeUtc(destination, now.UtcDateTime); } catch { /* keep mtime */ }
                        }
                    }

                    state.Status = PackageStatus.Done;
                    state.DoneAt = now;
                    state.ProcessedPath = processedPath;
                    state.DeletedAfterProcess = deleted;
                    state.ClaimExpiresAt = null;
                    state.RelaySendStartedAt = null;
                    _states.Put(state);
                    if (!TrySaveLocked("ack task"))
                    {
                        if (!string.IsNullOrEmpty(processedPath) && source is not null &&
                            File.Exists(processedPath) && !File.Exists(source))
                        {
                            try
                            {
                                File.Move(processedPath, source);
                                if (hasSourceWrite)
                                    File.SetLastWriteTimeUtc(source, sourceWriteUtc);
                            }
                            catch { /* best effort rollback */ }
                        }

                        outcome = new AckOutcome(AckStatus.Error,
                            _states.Get(id) is { } rolledBack ? ToView(rolledBack) : null,
                            Message: _states.LastSaveError ?? "state save failed");
                    }
                    else
                    {
                        _hashCache.Remove(source ?? "");
                        outcome = new AckOutcome(AckStatus.Ok, ToView(state), processedPath, deleted);
                        _log?.Info($"Задание {state.FileName} обработано ({(deleted ? "удалено" : "перемещено в Processed")}).");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Error($"Не удалось завершить задание {state.FileName}", ex);
                    outcome = new AckOutcome(AckStatus.FileBusy, ToView(state), Message: ex.Message);
                }
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: true);
            Interlocked.Increment(ref _version);
            _signal.Pulse();
        }

        RaiseChanged(change);
        return outcome;
    }

    public ResultOutcome SaveResult(
        string? taskId,
        string? taskFileName,
        byte[] data,
        string? uploadFileName,
        string? contentType,
        string device,
        string? deviceName = null,
        string? requestId = null)
    {
        ResultOutcome outcome;
        PackageChange change;

        lock (_gate)
        {
            var now = _time.GetUtcNow();
            ScanLocked(now);

            var state = ResolveTaskLocked(taskId, taskFileName);
            if (state is null)
            {
                outcome = new ResultOutcome(ResultStatus.NotFound, null, "task not found");
                var v0 = BuildWaitingViewsLocked();
                change = BuildChangeLocked(v0, force: false);
                return outcome;
            }

            var ext = FileNames.ExtensionFor(uploadFileName, contentType);
            // The result must carry the task name and the document number in its
            // header, even if the phone did not know them. The hash/idempotency check
            // below works on exactly the bytes that are written to Out.
            var payload = ResultContract.ApplyHeader(data, state.FileName, state.Doc, ext);
            var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            if (state.ResultReceivedAt is not null &&
                string.Equals(state.ResultSha256, sha, StringComparison.OrdinalIgnoreCase) &&
                state.ResultPath is { } existing && File.Exists(existing))
            {
                // Duplicate upload of the same bytes: keep the saved file, but fill
                // the sender identity missing from state.json written by older builds.
                var identityDirty = false;
                if (state.ResultAt is null)
                {
                    state.ResultAt = state.ResultReceivedAt;
                    identityDirty = true;
                }
                if (state.ResultById is null && !string.IsNullOrWhiteSpace(device))
                {
                    state.ResultById = device.Trim();
                    identityDirty = true;
                }
                if (state.ResultByName is null && !string.IsNullOrWhiteSpace(deviceName))
                {
                    state.ResultByName = deviceName.Trim();
                    identityDirty = true;
                }
                if (identityDirty)
                {
                    _states.Put(state);
                    if (!TrySaveLocked("save result identity"))
                    {
                        outcome = new ResultOutcome(ResultStatus.Error, null,
                            _states.LastSaveError ?? "state save failed");
                        var vErr = BuildWaitingViewsLocked();
                        change = BuildChangeLocked(vErr, force: false);
                        return outcome;
                    }
                }

                outcome = new ResultOutcome(ResultStatus.Ok, new SavedResult(
                    state.Id,
                    state.FileName,
                    state.ResultName ?? Path.GetFileName(existing),
                    existing,
                    state.ResultSize ?? payload.LongLength,
                    sha,
                    new DateTimeOffset(File.GetLastWriteTimeUtc(existing), TimeSpan.Zero),
                    Duplicate: true));
                var v1 = BuildWaitingViewsLocked();
                change = BuildChangeLocked(v1, force: false);
                return outcome;
            }

            if (state.Status == PackageStatus.Done)
            {
                outcome = new ResultOutcome(ResultStatus.Conflict, null, "task already done");
                var v2 = BuildWaitingViewsLocked();
                change = BuildChangeLocked(v2, force: false);
                return outcome;
            }

            var uploadExt = Path.GetExtension(uploadFileName ?? "");
            if (uploadExt.Length > 1 && !FileNames.HasAllowedExtension(uploadFileName))
            {
                outcome = new ResultOutcome(ResultStatus.Conflict, null, "result must be .csv or .json");
                var v3 = BuildWaitingViewsLocked();
                change = BuildChangeLocked(v3, force: false);
                return outcome;
            }

            // Defence against hostile results: bounded rows/columns/fields/header.
            if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
            {
                var check = CsvGuard.Validate(payload);
                if (!check.Ok)
                {
                    _log?.Warn($"Результат отклонён ({check.Error}): {state.FileName}.");
                    outcome = new ResultOutcome(ResultStatus.Conflict, null, check.Error);
                    var v4 = BuildWaitingViewsLocked();
                    change = BuildChangeLocked(v4, force: false);
                    return outcome;
                }
            }

            try
            {
                Directory.CreateDirectory(_outDir);
                var baseName = string.Equals(state.Kind, TaskKind.Collect, StringComparison.Ordinal)
                    ? FileNames.BuildCollectResultBaseName(state.RequestId ?? requestId, now)
                    : FileNames.BuildResultBaseName(state.FileName, now);
                var finalPath = FileNames.UniquePath(_outDir, baseName + ext);
                var tempPath = Path.Combine(_outDir, $".tmp-{Guid.NewGuid():N}{ext}");

                try
                {
                    File.WriteAllBytes(tempPath, payload);
                    File.Move(tempPath, finalPath);
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
                    throw;
                }

                state.ResultReceivedAt = now;
                state.ResultName = Path.GetFileName(finalPath);
                state.ResultPath = finalPath;
                state.ResultSha256 = sha;
                state.ResultSize = payload.LongLength;
                state.ResultAt = now;
                state.ResultById = string.IsNullOrWhiteSpace(device) ? null : device.Trim();
                state.ResultByName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim();

                if (state.Status == PackageStatus.Pending || state.Status == PackageStatus.Missing)
                {
                    state.Status = PackageStatus.Claimed;
                    state.ClaimedBy = string.IsNullOrWhiteSpace(device) ? "result" : device;
                    state.ClaimedByName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim();
                    state.ClaimedAt = now;
                }
                else if (string.IsNullOrWhiteSpace(state.ClaimedByName) && !string.IsNullOrWhiteSpace(deviceName))
                {
                    state.ClaimedByName = deviceName.Trim();
                }
                state.ClaimExpiresAt = null;
                state.RelaySendStartedAt = null;

                _states.Put(state);
                if (!TrySaveLocked("save result"))
                {
                    try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { /* ignore */ }
                    outcome = new ResultOutcome(ResultStatus.Error, null,
                        _states.LastSaveError ?? "state save failed");
                }
                else
                {
                    outcome = new ResultOutcome(ResultStatus.Ok, new SavedResult(
                        state.Id,
                        state.FileName,
                        state.ResultName,
                        finalPath,
                        payload.LongLength,
                        sha,
                        now));
                    _log?.Info($"Результат сохранён: {state.ResultName} ({payload.LongLength} Б)." +
                               (state.Doc is { Length: > 0 } doc ? $" Документ: {doc}." : ""));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Error("Не удалось сохранить результат", ex);
                outcome = new ResultOutcome(ResultStatus.Error, null, ex.Message);
            }

            var views = BuildWaitingViewsLocked();
            change = BuildChangeLocked(views, force: true);
            Interlocked.Increment(ref _version);
            _signal.Pulse();
        }

        RaiseChanged(change);
        return outcome;
    }

    public UploadedFile SaveUpload(string requestedName, byte[] data)
    {
        lock (_gate)
        {
            var safe = FileNames.SanitizeUploadName(requestedName);
            if (safe.Length == 0)
                safe = "file";

            var now = _time.GetUtcNow();
            // A result file keeps its name: 1С watches `result_*` in Out, and a
            // manual «Отправить на ПК» must look like an automatic result.
            var baseName = safe.StartsWith("result_", StringComparison.OrdinalIgnoreCase)
                ? safe
                : $"upload_{now.ToLocalTime():yyyyMMdd_HHmmss}_{safe}";
            Directory.CreateDirectory(_outDir);
            var finalPath = FileNames.UniquePath(_outDir, baseName);
            var tempPath = Path.Combine(_outDir, $".tmp-{Guid.NewGuid():N}");

            try
            {
                File.WriteAllBytes(tempPath, data);
                File.Move(tempPath, finalPath);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
                throw;
            }

            var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var display = new string(requestedName.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (display.Length > 80)
                display = display[..80];
            _log?.Info($"Файл с телефона: {display} → Out/{Path.GetFileName(finalPath)}");

            return new UploadedFile(
                requestedName,
                Path.GetFileName(finalPath),
                finalPath,
                data.LongLength,
                sha);
        }
    }

    public IReadOnlyList<ResultFileInfo> ListResults(int max = 100)
    {
        lock (_gate)
        {
            try
            {
                if (!Directory.Exists(_outDir))
                    return Array.Empty<ResultFileInfo>();

                return Directory.EnumerateFiles(_outDir, "*", SearchOption.TopDirectoryOnly)
                    .Where(f => !FileNames.IsTempName(f) && FileNames.HasAllowedExtension(f))
                    .Select(f => new FileInfo(f))
                    .Where(fi => fi.Exists)
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .Take(Math.Max(1, max))
                    .Select(fi => new ResultFileInfo(fi.Name, fi.FullName, fi.Length, fi.LastWriteTimeUtc))
                    .ToArray();
            }
            catch
            {
                return Array.Empty<ResultFileInfo>();
            }
        }
    }

    public int CountDoneToday()
    {
        lock (_gate)
        {
            var today = _time.GetUtcNow().UtcDateTime.Date;
            return _states.All().Count(s =>
                s.Status == PackageStatus.Done && s.DoneAt is { } done && done.UtcDateTime.Date == today);
        }
    }

    private void ScanLocked(DateTimeOffset now)
    {
        EnsureDirectories();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Files that are present but postponed this round (too young, being written,
        // temporarily locked). Their packages must not be reported as missing.
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in EnumerateTaskFiles())
        {
            var name = Path.GetFileName(path);
            if (_quarantineFailed.Contains(path))
            {
                skipped.Add(name);
                continue;
            }

            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists)
                    continue;
                if (now - fi.LastWriteTimeUtc < _options.StableAge)
                {
                    skipped.Add(name);
                    continue;
                }
                if (fi.Length <= 0)
                {
                    skipped.Add(name);
                    continue;
                }

                // Never read a huge or sparse file: check the length first.
                if (fi.Length > _options.MaxTaskFileBytes)
                {
                    QuarantineLocked(path, fi.Name,
                        $"размер больше {_options.MaxTaskFileBytes / (1024 * 1024)} МБ");
                    continue;
                }

                var ext = Path.GetExtension(fi.Name);
                var isJson = string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase);

                var lengthBefore = fi.Length;
                var ticksBefore = fi.LastWriteTimeUtc.Ticks;
                var sha = TryHash(path, fi);
                if (sha is null)
                {
                    skipped.Add(name);
                    continue;
                }

                _options.AfterHashForTests?.Invoke(path);

                // 1С may have rewritten the file while we were reading it (a plain
                // overwrite of task.csv). Re-check length and mtime: a changed file
                // is skipped and picked up by the next scan with a new id.
                fi.Refresh();
                if (!fi.Exists || fi.Length != lengthBefore ||
                    fi.LastWriteTimeUtc.Ticks != ticksBefore)
                {
                    _hashCache.Remove(path);
                    skipped.Add(name);
                    if (_unstableLogged.Add(path))
                        _log?.Warn($"Файл {fi.Name} изменяется во время чтения; задание взято не будет, ждём стабильной копии.");
                    continue;
                }

                if (_unstableLogged.Remove(path))
                    _log?.Info($"Файл {fi.Name} стабилен, задание добавлено в очередь.");

                // Meta-only «сбор кодов» request: no code list, only request_id/title.
                var collect = CollectTask.TryRead(path);
                if (collect.IsCollect && !collect.IsValid)
                {
                    QuarantineLocked(path, fi.Name, collect.Error ?? "некорректный запрос сбора");
                    continue;
                }

                // A JSON task must be either a valid collect request, a known object
                // without `type` (legacy ordinary task), or it is rejected.
                if (isJson)
                {
                    var allowedJson = collect.IsValid ||
                                      (collect.IsJson && !collect.JsonBroken &&
                                       collect.JsonType is null && !collect.IsCollect);
                    if (!allowedJson)
                    {
                        QuarantineLocked(path, fi.Name,
                            collect.Error ?? "JSON не является заданием");
                        continue;
                    }
                }

                if (collect.IsValid && fi.Length > _options.MaxCollectRequestBytes)
                {
                    QuarantineLocked(path, fi.Name, "запрос сбора больше 64 КБ");
                    continue;
                }

                var doc = collect.IsValid
                    ? null
                    : TaskDocument.ReadFromTaskFile(path) ?? TaskDocument.FromFileName(fi.Name);

                var id = ComputeId(fi.Name, fi.Length, fi.LastWriteTimeUtc, sha);
                var state = _states.Get(id);

                if (collect.IsValid && HasActiveRequestLocked(collect.RequestId!, id))
                {
                    if (_rejectedLogged.Add(path))
                        _log?.Warn($"Файл {fi.Name}: запрос сбора «{collect.RequestId}» уже активен; " +
                                   "задание не создано, дождитесь результата.");
                    continue;
                }

                if (state is null)
                {
                    state = new PackageState
                    {
                        Id = id,
                        FileName = fi.Name,
                        Size = fi.Length,
                        Sha256 = sha,
                        Doc = doc,
                        Kind = collect.IsValid ? TaskKind.Collect : TaskKind.Task,
                        RequestId = collect.IsValid ? collect.RequestId : null,
                        Title = collect.IsValid ? collect.Title : null,
                        CreatedAt = SafeCreatedAt(fi, now),
                        FirstSeenAt = now,
                        Status = PackageStatus.Pending,
                    };
                    _states.Put(state);
                }
                else
                {
                    // An HTTP type=task package carries request_id/title/scenario
                    // without any header in the file itself. Keep that metadata when
                    // the watcher later sees the same ordinary task file.
                    var keepHttpTaskMetadata =
                        !collect.IsValid &&
                        string.Equals(state.Kind, TaskKind.Task, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(state.RequestId) &&
                        !string.IsNullOrWhiteSpace(state.Scenario) &&
                        string.Equals(state.FileName, fi.Name, StringComparison.OrdinalIgnoreCase);

                    var dirty = false;
                    if (state.Status == PackageStatus.Missing)
                    {
                        state.Status = state.ResultReceivedAt is null ? PackageStatus.Pending : PackageStatus.Claimed;
                        state.ClaimedAt = null;
                        state.ClaimExpiresAt = null;
                        state.ClaimedByName = null;
                        state.RelaySendStartedAt = null;
                        dirty = true;
                    }

                    if (state.FileName != fi.Name || state.Size != fi.Length ||
                        !string.Equals(state.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                    {
                        state.FileName = fi.Name;
                        state.Size = fi.Length;
                        state.Sha256 = sha;
                        dirty = true;
                    }

                    if (!string.Equals(state.Doc, doc, StringComparison.Ordinal))
                    {
                        state.Doc = doc;
                        dirty = true;
                    }

                    var kind = collect.IsValid ? TaskKind.Collect : TaskKind.Task;
                    var requestId = collect.IsValid ? collect.RequestId
                        : keepHttpTaskMetadata ? state.RequestId
                        : null;
                    var title = collect.IsValid ? collect.Title
                        : keepHttpTaskMetadata ? state.Title
                        : null;
                    var scenario = collect.IsValid ? null
                        : keepHttpTaskMetadata ? state.Scenario
                        : null;
                    if (!string.Equals(state.Kind, kind, StringComparison.Ordinal))
                    {
                        state.Kind = kind;
                        dirty = true;
                    }
                    if (!string.Equals(state.RequestId, requestId, StringComparison.Ordinal))
                    {
                        state.RequestId = requestId;
                        dirty = true;
                    }
                    if (!string.Equals(state.Title, title, StringComparison.Ordinal))
                    {
                        state.Title = title;
                        dirty = true;
                    }
                    if (!string.Equals(state.Scenario, scenario, StringComparison.Ordinal))
                    {
                        state.Scenario = scenario;
                        dirty = true;
                    }

                    if (state.FirstSeenAt == default)
                    {
                        state.FirstSeenAt = now;
                        dirty = true;
                    }

                    if (dirty)
                        _states.Put(state);
                }

                seen.Add(id);

                if (state.Status == PackageStatus.Claimed &&
                    state.ResultReceivedAt is null &&
                    state.ClaimExpiresAt is { } expires && expires <= now)
                {
                    state.Status = PackageStatus.Pending;
                    state.ClaimedBy = null;
                    state.ClaimedByName = null;
                    state.ClaimedAt = null;
                    state.ClaimExpiresAt = null;
                    state.RelaySendStartedAt = null;
                    _states.Put(state);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // File is being written or removed; retry on the next scan.
                skipped.Add(name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One hostile file must never stop the scan loop.
                _hashCache.Remove(path);
                if (_rejectedLogged.Add(path))
                    _log?.Warn($"Файл {Path.GetFileName(path)} пропущен ({ex.GetType().Name}).");
            }
        }

        foreach (var state in _states.All())
        {
            if (state.Status == PackageStatus.Done)
                continue;

            if (!seen.Contains(state.Id))
            {
                if (state.Status is PackageStatus.Pending or PackageStatus.Claimed)
                {
                    // A file present in In but postponed this round (younger than
                    // StableAge, being rewritten or locked) is not missing. This keeps
                    // a collect registered by POST /scan/task alive before the watcher
                    // sees it. A file replaced by another one is scanned under a new id
                    // and the old package does become missing.
                    if (skipped.Contains(state.FileName))
                        continue;

                    state.Status = PackageStatus.Missing;
                    state.ClaimedBy = null;
                    state.ClaimedByName = null;
                    state.ClaimedAt = null;
                    state.ClaimExpiresAt = null;
                    state.RelaySendStartedAt = null;
                    _states.Put(state);
                }
            }
        }

        TrySaveLocked("scan queue");

        if (now - _lastPrune > TimeSpan.FromHours(1))
        {
            _lastPrune = now;
            try
            {
                _states.Prune(now);
            }
            catch (PackageStateSaveException ex)
            {
                _log?.Error("Не удалось сохранить очищенное состояние очереди", ex);
            }
        }
    }

    /// <summary>
    /// Moves a hostile/oversized file out of In so it is not re-read on every scan.
    /// If the move fails (file locked), the path is ignored for this session.
    /// </summary>
    private void QuarantineLocked(string path, string fileName, string reason)
    {
        _log?.Warn($"Файл {fileName} отклонён: {reason}.");
        try
        {
            var dir = Path.Combine(_inDir, "rejected");
            Directory.CreateDirectory(dir);
            var destination = FileNames.UniquePath(dir, fileName);
            File.Move(path, destination);
            _hashCache.Remove(path);
            _log?.Info($"Файл {fileName} перемещён в In\\rejected.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _quarantineFailed.Add(path);
            _log?.Warn($"Не удалось переместить {fileName} в In\\rejected ({ex.Message}); файл игнорируется.");
        }
    }

    private IEnumerable<string> EnumerateTaskFiles()
    {
        try
        {
            if (!Directory.Exists(_inDir))
                return Array.Empty<string>();

            return Directory.EnumerateFiles(_inDir, "*", SearchOption.TopDirectoryOnly)
                .Where(f => !FileNames.IsTempName(f) && FileNames.IsTaskFile(Path.GetFileName(f)))
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private string? TryHash(string path, FileInfo fi)
    {
        if (_hashCache.TryGetValue(path, out var cached) &&
            cached.Length == fi.Length &&
            cached.LastWriteTicks == fi.LastWriteTimeUtc.Ticks)
            return cached.Sha256;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            var sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

            if (_hashCache.Count > _options.HashCacheLimit)
                _hashCache.Clear();
            _hashCache[path] = new HashCacheEntry(fi.Length, fi.LastWriteTimeUtc.Ticks, sha);
            return sha;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ComputeId(string fileName, long size, DateTime lastWriteUtc, string sha)
    {
        var raw = $"{fileName}\n{size}\n{lastWriteUtc.Ticks}\n{sha}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return "pkg_" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static DateTimeOffset SafeCreatedAt(FileInfo fi, DateTimeOffset now)
    {
        try
        {
            var created = new DateTimeOffset(fi.CreationTimeUtc, TimeSpan.Zero);
            if (created.Year >= 2000 && created <= now.AddDays(1))
                return created;
        }
        catch { /* ignore */ }
        return now;
    }

    /// <summary>Another active package (collect or HTTP task) with the same request_id is not allowed.</summary>
    private bool HasActiveRequestLocked(string requestId, string exceptId) =>
        FindActiveRequestLocked(requestId, exceptId) is not null;

    private PackageState? FindActiveRequestLocked(string requestId, string? exceptId)
    {
        return _states.All().FirstOrDefault(s =>
            (exceptId is null || !string.Equals(s.Id, exceptId, StringComparison.Ordinal)) &&
            !string.IsNullOrWhiteSpace(s.RequestId) &&
            string.Equals(s.RequestId, requestId, StringComparison.OrdinalIgnoreCase) &&
            s.Status is PackageStatus.Pending or PackageStatus.Claimed);
    }

    /// <summary>
    /// Latest package (collect or HTTP task) with this request id, in any state.
    /// A request id may be reused after ack, so the newest package wins; history
    /// stays in state.json.
    /// </summary>
    private PackageState? FindRequestLocked(string requestId)
    {
        return _states.All()
            .Where(s => !string.IsNullOrWhiteSpace(s.RequestId) &&
                        string.Equals(s.RequestId, requestId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.FirstSeenAt)
            .ThenByDescending(s => s.CreatedAt)
            .FirstOrDefault();
    }

    private CollectSnapshot BuildCollectSnapshotLocked(PackageState state)
    {
        var path = SafeResultPath(state.ResultPath);
        var exists = path is not null && FileExists(path);

        var status =
            state.ConsumedAt is not null ? CollectStatus.Consumed :
            exists ? CollectStatus.Done :
            state.Status == PackageStatus.Missing ? CollectStatus.Missing :
            state.ResultReceivedAt is not null || state.Status == PackageStatus.Done ? CollectStatus.Consumed :
            state.Status == PackageStatus.Claimed ? CollectStatus.Claimed :
            CollectStatus.Pending;

        string? resultFile = null;
        string? resultPath = null;
        string? resultSha = null;
        long resultSize = 0;
        if (status == CollectStatus.Done && path is not null)
        {
            resultFile = Path.GetFileName(path);
            resultPath = path;
            resultSha = state.ResultSha256;
            try { resultSize = new FileInfo(path).Length; }
            catch { resultSize = state.ResultSize ?? 0; }
        }

        var claimed = PhoneRefOf(state.ClaimedBy, state.ClaimedByName, state.ClaimedAt);
        // Who sent the result. Identity is kept after consume so 1С can still tell
        // which phone brought it; old state.json has no ResultBy* fields at all.
        var resultBy = PhoneRefOf(state.ResultById, state.ResultByName, state.ResultAt ?? state.ResultReceivedAt);

        return new CollectSnapshot(
            status,
            state.RequestId,
            state.Id,
            state.FileName,
            state.Title,
            claimed,
            resultBy,
            resultFile,
            resultSize,
            resultSha,
            resultPath,
            string.IsNullOrWhiteSpace(state.Kind) ? TaskKind.Task : state.Kind,
            state.Scenario);
    }

    private static PhoneRef? PhoneRefOf(string? id, string? name, DateTimeOffset? at)
    {
        var cleanId = string.IsNullOrWhiteSpace(id) ? null : id.Trim();
        var cleanName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (cleanId is null && cleanName is null)
            return null;
        return new PhoneRef(cleanId, cleanName, at);
    }

    /// <summary>
    /// Absolute result path only when it is a plain file directly inside Out;
    /// anything else (tampered state.json, a moved file) is ignored rather than
    /// read or deleted.
    /// </summary>
    private string? SafeResultPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir))
                return null;

            static string Trim(string value) =>
                value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return string.Equals(Trim(dir), Trim(_outDir), StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool FileExists(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    private static PackageDetails ToDetails(PackageState state) => new(
        ToView(state),
        state.ResultReceivedAt,
        state.ResultPath,
        state.ProcessedPath,
        state.DeletedAfterProcess);

    private PackageState? ResolveTaskLocked(string? taskId, string? taskFileName)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
            return _states.Get(taskId.Trim());

        if (string.IsNullOrWhiteSpace(taskFileName))
            return null;

        var name = Path.GetFileName(taskFileName.Trim());
        if (name.Length == 0)
            return null;

        return _states.All()
            .Where(s => s.Status != PackageStatus.Done &&
                        string.Equals(s.FileName, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.FirstSeenAt)
            .FirstOrDefault();
    }

    private IReadOnlyList<PackageView> BuildWaitingViewsLocked()
    {
        return _states.All()
            .Where(s => s.Status is PackageStatus.Pending or PackageStatus.Claimed)
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.FileName, StringComparer.OrdinalIgnoreCase)
            .Take(_options.MaxListed)
            .Select(ToView)
            .ToArray();
    }

    private PackageChange BuildChangeLocked(IReadOnlyList<PackageView> views, bool force)
    {
        var pending = views
            .Where(v => v.Status == PackageStatus.Pending && !v.ResultReceived)
            .Select(v => v.Id)
            .ToArray();

        var added = pending.Where(id => !_seenPending.Contains(id)).ToArray();
        _seenPending.UnionWith(pending);
        if (_seenPending.Count > 5000)
        {
            _seenPending.Clear();
            _seenPending.UnionWith(pending);
        }

        var pendingCount = pending.Length;
        var claimedCount = views.Count(v => v.Status == PackageStatus.Claimed);
        var countsChanged = pendingCount != _lastPendingCount || claimedCount != _lastClaimedCount;
        var firstScan = _firstSnapshot;
        var changed = force || firstScan || added.Length > 0 || countsChanged;

        _lastPendingCount = pendingCount;
        _lastClaimedCount = claimedCount;
        _firstSnapshot = false;

        return new PackageChange(added, pendingCount, claimedCount, firstScan, changed);
    }

    private static IReadOnlyList<PackageView> Filter(IReadOnlyList<PackageView> views, string? statusFilter)
    {
        return statusFilter switch
        {
            null or "" or "all" or "waiting" => views,
            PackageStatus.Pending => views.Where(v => v.Status == PackageStatus.Pending).ToArray(),
            PackageStatus.Claimed => views.Where(v => v.Status == PackageStatus.Claimed).ToArray(),
            _ => views,
        };
    }

    private static PackageView ToView(PackageState s) => new(
        s.Id,
        s.FileName,
        s.Size,
        s.CreatedAt,
        s.Sha256,
        s.Status,
        s.ClaimedBy,
        s.ClaimedByName,
        s.ClaimedAt,
        s.ClaimExpiresAt,
        s.ResultReceivedAt is not null,
        s.ResultName,
        s.DoneAt,
        s.ProcessedPath is null ? null : Path.GetFileName(s.ProcessedPath),
        s.Doc,
        string.IsNullOrWhiteSpace(s.Kind) ? TaskKind.Task : s.Kind,
        s.RequestId,
        s.Title,
        s.ConsumedAt is not null,
        s.ConsumedAt,
        s.ResultById,
        s.ResultByName,
        s.ResultAt,
        s.Scenario);

    private static bool SameDevice(string? claimedBy, string device) =>
        !string.IsNullOrWhiteSpace(claimedBy) &&
        string.Equals(claimedBy, device, StringComparison.OrdinalIgnoreCase);

    private static string? SafePath(string directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            return null;
        return Path.Combine(directory, fileName);
    }

    private void EnsureDirectories()
    {
        foreach (var dir in new[] { _inDir, _outDir, _processedDir })
        {
            try { Directory.CreateDirectory(dir); } catch { /* reported by the UI */ }
        }
    }

    private void RaiseChanged(PackageChange change)
    {
        try { Changed?.Invoke(change); } catch { /* subscriber must not break the queue */ }
    }

    private void RaiseReleased(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
            return;
        try { Released?.Invoke(ids); } catch { /* subscriber must not break the queue */ }
    }

    /// <summary>
    /// Persists pending state mutations; on failure the store rolls its in-memory
    /// snapshot back and this method logs the error and returns false. Callers must
    /// report a failed outcome/false instead of success.
    /// </summary>
    private bool TrySaveLocked(string operation)
    {
        try
        {
            _states.SaveIfDirty();
            return true;
        }
        catch (PackageStateSaveException ex)
        {
            _log?.Error($"Не удалось сохранить состояние очереди ({operation})", ex);
            return false;
        }
    }

    /// <summary>Explicit final flush for shutdown.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!TrySaveLocked("flush"))
                throw new PackageStateSaveException(
                    _states.LastSaveError ?? "Не удалось сохранить state.json.",
                    new IOException(_states.LastSaveError ?? "state save failed"));
        }
    }

    public void Dispose()
    {
        try { Flush(); }
        catch (Exception ex)
        {
            _log?.Error("Не удалось сохранить состояние очереди при закрытии", ex);
        }
        _states.Dispose();
    }
}

public sealed record ResultFileInfo(string Name, string FullPath, long Size, DateTimeOffset Modified);
