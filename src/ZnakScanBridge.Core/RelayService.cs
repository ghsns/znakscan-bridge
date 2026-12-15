using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// Internet mode (relay v2) for several phones at once: one independent relay
/// session (code/QR/SAS) per phone, one long-poll loop each, and one dispatcher that
/// hands every package to exactly one connected phone.
/// Only outgoing HTTPS is used; the relay never sees tokens in logs or file contents.
/// </summary>
public sealed class RelayService : IDisposable
{
    public const int MaxRelayFileBytes = 14 * 1024 * 1024;

    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly RelayStateFile _stateFile;
    private readonly TransferActivity _activity;
    private readonly Func<AppConfig, IRelayClient> _clientFactory;
    private readonly RelayClientFactory? _ownedFactory;
    private readonly LookupStore? _lookup;
    private readonly TimeProvider _time;
    private readonly RelayPollPolicy _pollPolicy;
    private readonly object _statusGate = new();
    private readonly object _workersGate = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _sendSignal = new(0, 1);
    private readonly Dictionary<string, RelaySessionWorker> _workers = new(StringComparer.Ordinal);
    /// <summary>Restart counter/last restart per session (silent poller backoff).</summary>
    private readonly Dictionary<string, WorkerRestart> _restarts = new(StringComparer.Ordinal);
    private DateTimeOffset _lastClientResetUtc;
    private int _dispatchCursor;
    private CancellationTokenSource? _cts;
    private Task? _dispatchTask;
    private Task? _watchdogTask;
    private bool _started;
    private bool _disposed;
    private RelayStatus _status;

    public RelayService(
        ConfigStore config,
        TaskStore tasks,
        BridgeLog log,
        OperationLog ops,
        string statePath,
        Func<AppConfig, IRelayClient>? clientFactory = null,
        TimeProvider? time = null,
        TransferActivity? activity = null,
        RelayPollPolicy? pollPolicy = null,
        LookupStore? lookup = null)
    {
        _config = config;
        _tasks = tasks;
        _log = log;
        _ops = ops;
        _stateFile = new RelayStateFile(statePath);
        _time = time ?? TimeProvider.System;
        _pollPolicy = pollPolicy ?? RelayPollPolicy.Default;
        _activity = activity ?? TransferActivity.Shared;
        _lookup = lookup;

        if (clientFactory is null)
        {
            _ownedFactory = new RelayClientFactory();
            _clientFactory = _ownedFactory.Create;
        }
        else
        {
            _clientFactory = clientFactory;
        }

        // A crash between claiming a package and a confirmed relay POST leaves a
        // short send lease in state.json. Release those before dispatch; packages
        // already in relay `sent` are re-claimed permanently by MigrateDeliveredClaims.
        var interrupted = _tasks.ReconcileInterruptedRelaySends();
        if (interrupted > 0)
            _log.Info($"Relay: восстановлено прерванных отправок после перезапуска: {interrupted}.");
        SyncSessionsLocked();
        // ≤1.3.1 kept `sent` only in relay-state and never marked the package as
        // delivered. Restore those claims before any dispatch, otherwise a restart
        // re-sends everything the phone already has.
        MigrateDeliveredClaims();
        _status = ComputeStatus();

        _tasks.Changed += OnTasksChanged;
        _tasks.Released += OnTasksReleased;
        _config.Changed += OnConfigChanged;
        if (_lookup is not null)
            _lookup.ResultsReady += OnLookupResultsReady;
    }

    /// <summary>Aggregated status for the whole internet mode (single phone: its own status).</summary>
    public RelayStatus Status { get { lock (_statusGate) return _status; } }

    /// <summary>Phones (relay sessions) in the order they were added.</summary>
    public IReadOnlyList<RelayPhone> Phones
    {
        get
        {
            lock (_workersGate)
            {
                return _workers.Values
                    .OrderBy(w => w.Session.CreatedAt)
                    .ThenBy(w => w.Session.Sid, StringComparer.Ordinal)
                    .Select(w => new RelayPhone(w.Sid, w.DisplayName, w.Status, w.Session.ExpiresAt,
                        w.Traffic, w.CodeUsed))
                    .ToArray();
            }
        }
    }

    /// <summary>State of the first phone (compatibility for single-phone callers).</summary>
    public RelayRuntimeState State
    {
        get
        {
            var worker = FirstWorker();
            return worker?.State.Current ?? new RelayRuntimeState();
        }
    }

    public event Action? StatusChanged;

    public void Start()
    {
        lock (_statusGate)
        {
            if (_started || _disposed)
                return;
            _started = true;
        }

        var cfg = _config.Current;
        _log.Info($"Relay: запуск фоновых циклов, enabled={cfg.RelayEnabled}, url={cfg.RelayUrl}, " +
                  $"телефонов={cfg.RelaySessions.Count}.");
        SetStartingStatus();

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        foreach (var worker in SnapshotWorkers())
            worker.Start();

        _dispatchTask = Task.Run(() => DispatchLoopAsync(ct), CancellationToken.None);
        _watchdogTask = Task.Run(() => WatchdogLoopAsync(ct), CancellationToken.None);

        if (cfg.RelayEnabled)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await EnsureSessionAsync(force: false, ct).ConfigureAwait(false);
                    QueuePendingTasks();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    SetError(ex.Message);
                    _log.Warn($"Relay: не удалось создать сессию — {ex.Message}");
                }
            }, CancellationToken.None);
        }

        RefreshStatus();
    }

    public async Task<RelayStatus> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        _config.Update(c => c.RelayEnabled = enabled);
        if (!enabled)
        {
            SetStatus(RelayState.Disabled, "Выключен");
            _log.Info("Relay: интернет-режим выключен.");
            Wake();
            return Status;
        }

        SetStatus(RelayState.Starting, "Подключение…");
        _log.Info("Relay: включение интернет-режима.");
        try
        {
            await EnsureSessionAsync(force: false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus(RelayState.Error, ex.Message);
            _log.Warn($"Relay: не удалось создать сессию — {ex.Message}");
            throw;
        }

        QueuePendingTasks();
        Wake();
        return Status;
    }

    /// <summary>Adds one more phone: a new relay session with its own code/QR and SAS.</summary>
    public async Task<RelayPhone> AddPhoneAsync(string? name = null, CancellationToken ct = default)
    {
        var cfg = _config.Current;
        if (cfg.RelaySessions.Count >= RelayDefaults.MaxPhones)
            throw new InvalidOperationException($"Не более {RelayDefaults.MaxPhones} телефонов одновременно.");

        if (!cfg.RelayEnabled)
            _config.Update(c => c.RelayEnabled = true);

        var session = await CreateSessionAsync(name, ct).ConfigureAwait(false);
        RefreshStatus();
        var worker = FindWorker(session.Sid);
        return new RelayPhone(session.Sid, session.Name, worker?.Status ?? Status,
            session.ExpiresAt, worker?.Traffic ?? default, worker?.CodeUsed ?? false);
    }

    /// <summary>Re-issues the code/QR of one phone (its old QR and code stop working).</summary>
    public async Task<RelayPhone> RegenerateSessionAsync(string sid, CancellationToken ct = default)
    {
        var session = FindSession(sid) ?? throw new InvalidOperationException("Телефон не найден.");
        var name = session.Name;

        RemoveWorker(sid);
        _config.Update(c => c.RelaySessions.RemoveAll(s =>
            s is not null && string.Equals(s.Sid, sid, StringComparison.Ordinal)));
        _stateFile.RemoveSession(sid);

        // The relay session itself must die too: otherwise the old code/QR stays
        // joinable until TTL. Best effort: a relay failure never blocks the new code.
        await DeleteRelaySessionBestEffortAsync(session, sid, ct).ConfigureAwait(false);

        SetStatus(RelayState.Starting, "Новая сессия…");
        var created = await CreateSessionAsync(name, ct).ConfigureAwait(false);
        QueuePendingTasks();
        Wake();
        _ops.Add("relay.session", $"Интернет-режим: новый код для «{name}»");
        var worker = FindWorker(created.Sid);
        return new RelayPhone(created.Sid, created.Name,
            worker?.Status ?? Status, created.ExpiresAt,
            worker?.Traffic ?? default, worker?.CodeUsed ?? false);
    }

    /// <summary>Compatibility: re-issues the code of the first phone.</summary>
    public async Task<RelayStatus> RegenerateSessionAsync(CancellationToken ct = default)
    {
        var first = _config.Current.RelaySessions.FirstOrDefault();
        if (first is null)
        {
            await CreateSessionAsync(null, ct).ConfigureAwait(false);
            return Status;
        }

        await RegenerateSessionAsync(first.Sid, ct).ConfigureAwait(false);
        return Status;
    }

    /// <summary>Removes one phone; its packages return to the shared queue.</summary>
    public async Task<bool> RemoveSessionAsync(string sid, CancellationToken ct = default)
    {
        var worker = RemoveWorker(sid);
        var session = FindSession(sid);
        if (worker is null && session is null)
            return false;

        _config.Update(c => c.RelaySessions.RemoveAll(s =>
            s is not null && string.Equals(s.Sid, sid, StringComparison.Ordinal)));
        _stateFile.RemoveSession(sid);

        // Drop the session on the relay as well, so its code/QR cannot be joined
        // until TTL. Best effort: local removal has already happened.
        await DeleteRelaySessionBestEffortAsync(session, sid, ct).ConfigureAwait(false);

        var name = session?.Name ?? session?.ShortCode ?? sid;
        if (session is not null)
        {
            var released = _tasks.ReleaseClaimsByDevice("relay:" + sid, $"{name} (интернет)");
            _ops.Add("relay.session", $"Интернет-режим: телефон «{name}» удалён" +
                                     (released > 0 ? $", заданий возвращено: {released}" : ""));
            _log.Info($"Relay: сессия {ShortSid(sid)} ({name}) удалена.");
        }

        RefreshStatus();
        return true;
    }

    /// <summary>
    /// Deletes one relay session on the server. Only called for the exact stored
    /// session with its own token; failures are logged and never propagate, because
    /// local removal/reissue must still complete.
    /// </summary>
    private async Task DeleteRelaySessionBestEffortAsync(
        RelaySession? session, string sid, CancellationToken ct)
    {
        if (session is null ||
            string.IsNullOrWhiteSpace(sid) ||
            !string.Equals(session.Sid, sid, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(session.Token))
            return;

        try
        {
            var client = _clientFactory(_config.Current);
            await client.DeleteSessionAsync(session.Sid, session.Token, ct).ConfigureAwait(false);
            _log.Info($"Relay: сессия {ShortSid(sid)} удалена на сервере.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Relay: не удалось удалить сессию {ShortSid(sid)} на сервере — " +
                      $"{ex.Message}. Локально сессия уже удалена.");
        }
    }

    public string? BuildQrPayload() => BuildQrPayload(_config.Current.RelaySessions.FirstOrDefault()?.Sid);

    public string? BuildQrPayload(string? sid)
    {
        var cfg = _config.Current;
        var s = sid is null
            ? cfg.RelaySessions.FirstOrDefault()
            : cfg.RelaySessions.FirstOrDefault(x =>
                string.Equals(x.Sid, sid, StringComparison.Ordinal));
        if (s is null || string.IsNullOrWhiteSpace(s.Sid) || string.IsNullOrWhiteSpace(s.PublicKey))
            return null;

        var fp = string.IsNullOrWhiteSpace(s.Fingerprint)
            ? SafeFingerprint(s.PublicKey)
            : s.Fingerprint;
        var payload = new
        {
            v = 2,
            u = cfg.RelayUrl.TrimEnd('/'),
            c = NormalizeCode(s.ShortCode),
            sid = s.Sid,
            pk = s.PublicKey,
            fp,
            n = RelayDefaults.ProductLabel,
        };
        return JsonSerializer.Serialize(payload, JsonDefaults.Api);
    }

    /// <summary>Ensures at least one usable session exists; returns it (single-phone compat).</summary>
    public async Task<RelaySession> EnsureSessionAsync(bool force, CancellationToken ct = default)
    {
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = _config.Current;
            if (!force)
            {
                var usable = cfg.RelaySessions.FirstOrDefault(s => IsUsable(s, out _));
                if (usable is not null)
                {
                    EnsureWorker(usable);
                    RefreshStatus();
                    return usable;
                }

                // Drop sessions that can no longer be used (and their state).
                foreach (var dead in cfg.RelaySessions.Where(s => !IsUsable(s, out _)).ToArray())
                {
                    RemoveWorker(dead.Sid);
                    _stateFile.RemoveSession(dead.Sid);
                    _config.Update(c => c.RelaySessions.RemoveAll(s =>
                        s is not null && string.Equals(s.Sid, dead.Sid, StringComparison.Ordinal)));
                }
            }
            else
            {
                return cfg.RelaySessions.FirstOrDefault() ?? throw new InvalidOperationException("Нет телефонов.");
            }

            return await CreateSessionAsync(null, ct).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>Immediately returns every poller to the normal long-poll.</summary>
    public void Wake()
    {
        foreach (var worker in SnapshotWorkers())
            worker.Wake();
        SignalSend();
    }

    /// <summary>Compatibility: marks all pending packages as available for sending.</summary>
    public void QueuePendingTasks(bool force = false)
    {
        if (force)
        {
            foreach (var worker in SnapshotWorkers())
                worker.State.Update(st => st.Sent.Clear());
        }

        SignalSend();
        RefreshStatus();
    }

    /// <summary>Polls one session once (first phone by default).</summary>
    public async Task<bool> PollOnceAsync(CancellationToken ct) => await PollOnceAsync(null, ct).ConfigureAwait(false);

    public async Task<bool> PollOnceAsync(string? sid, CancellationToken ct)
    {
        var worker = sid is null ? FirstWorker() : FindWorker(sid);
        return worker is not null && await worker.PollOnceAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Sends at most one pending package to one connected phone.</summary>
    public async Task<bool> SendNextTaskAsync(CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await DispatchOneAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>
    /// Sends one batch of «Информация о товаре» results to a connected phone.
    /// Uses the same send gate as packages, so relay posts never overlap.
    /// </summary>
    public async Task<bool> SendNextLookupResultsAsync(CancellationToken ct)
    {
        if (_lookup is null || !_config.Current.RelayEnabled)
            return false;

        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var worker in SnapshotWorkers()
                         .Where(w => w.IsConnected && w.IsUsable && !w.IsPaused))
            {
                ct.ThrowIfCancellationRequested();
                if (await worker.SendLookupResultsAsync(ct).ConfigureAwait(false))
                    return true;
            }

            return false;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Flushes queued acks of every session.</summary>
    public async Task FlushAcksAsync(CancellationToken ct)
    {
        foreach (var worker in SnapshotWorkers())
        {
            try
            {
                await worker.FlushAcksAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn($"Relay: ack «{worker.DisplayName}» не отправлен — {ex.Message}");
            }
        }
    }

    private async Task<bool> DispatchOneAsync(CancellationToken ct)
    {
        var cfg = _config.Current;
        if (!cfg.RelayEnabled)
            return false;

        var workers = SnapshotWorkers()
            .Where(w => w.IsConnected && w.IsUsable && !w.IsPaused)
            .OrderBy(w => w.Session.CreatedAt)
            .ToArray();
        if (workers.Length == 0)
            return false;

        var pending = _tasks.GetTasks(PackageStatus.Pending)
            .Where(v => !v.ResultReceived)
            .ToArray();
        if (pending.Length == 0)
            return false;

        // Partial migration safety: packages another session already sent are not
        // sent again even if the TaskStore claim was lost.
        var delivered = DeliveredIds();

        var start = (int)((uint)Interlocked.Increment(ref _dispatchCursor) - 1) % workers.Length;
        for (var i = 0; i < workers.Length; i++)
        {
            var worker = workers[(start + i) % workers.Length];
            foreach (var view in pending)
            {
                ct.ThrowIfCancellationRequested();
                if (delivered.Contains(view.Id))
                    continue;
                var task = _tasks.GetTaskView(view.Id);
                if (task is null || task.Status != PackageStatus.Pending || task.ResultReceived)
                    continue;
                if (task.ClaimedBy is { Length: > 0 } &&
                    string.Equals(task.ClaimedBy, worker.OwnerId, StringComparison.Ordinal))
                    continue;

                // Atomic send-in-progress lease: another session (or a local phone)
                // can never take it, and a crash expires/releases the lease on restart.
                if (!_tasks.TryClaimForRelay(task.Id, worker.OwnerId, worker.ClaimName, _tasks.RelaySendLeaseTtl))
                    continue;

                var ok = false;
                try
                {
                    ok = await worker.SendTaskAsync(task, ct).ConfigureAwait(false);
                    if (ok && !_tasks.ConfirmRelaySend(task.Id, worker.OwnerId))
                        _log.Warn($"Relay: задание {task.File} отправлено, но подтверждение заявки не найдено.");
                }
                finally
                {
                    if (!ok)
                        _tasks.Release(task.Id, worker.OwnerId);
                }

                if (ok)
                {
                    RefreshStatus();
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Сторож опроса: раз в 10 секунд проверяет, что цикл long-poll жив. Раньше
    /// необработанный TaskCanceledException (таймаут HttpClient) убивал Task молча,
    /// и Мост навсегда оставался «подключённым» без единого запроса к relay.
    /// </summary>
    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                if (!_disposed && _config.Current.RelayEnabled)
                    CheckWorkers();
                RefreshStatus();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"Relay: сторож опроса — {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Сторож опроса: перезапускает сессию, которая замолчала раньше, чем
    /// телефон покажет «ПК не отвечает» (75 с, затем backoff). Вызывается
    /// фоновым циклом, но доступен тестам напрямую — иначе проверка ждала бы
    /// реальные 10 с на тик.
    /// </summary>
    internal void CheckWorkers()
    {
        var now = _time.GetUtcNow();
        foreach (var worker in SnapshotWorkers())
        {
            var sid = worker.Sid;
            _restarts.TryGetValue(sid, out var known);
            var attempts = known.Attempts;
            // A success after the last restart proves the recovery worked: drop
            // back to the shortest limit instead of keeping the longer one.
            if (known.RestartedAt != default && worker.LastSuccessUtc > known.RestartedAt)
            {
                attempts = 0;
                _restarts.Remove(sid);
            }

            var silent = RelayWorkerLiveness.SilentFor(
                now, worker.LastSuccessUtc, worker.StartedUtc);
            if (!RelayWorkerLiveness.ShouldRestart(
                    silent, worker.IsPollLoopDead, attempts, out var reason))
                continue;

            var session = _config.Current.RelaySessions.FirstOrDefault(s => s.Sid == sid);
            if (session is null)
            {
                // The phone was removed while this check ran.
                _restarts.Remove(sid);
                continue;
            }

            // Read before disposing: a disposed worker no longer reports «dead».
            var loopDead = worker.IsPollLoopDead;
            _log.Warn($"Relay: сессия {ShortSid(sid)} — {reason}; перезапуск опроса.");
            _ops.Add("relay.restart", $"Опрос relay перезапущен: {reason}", ok: true);

            // A wedged socket survives a new worker: drop the pooled connections
            // before the replacement starts, so it cannot inherit the hang. Pure
            // code failures (a dead loop) need no new HttpClient.
            if (!loopDead)
                ResetClientPool(now);

            RemoveWorker(sid);
            EnsureWorker(session);
            _restarts[sid] = new WorkerRestart(attempts + 1, now);
        }

        // Forget counters of phones that no longer exist.
        if (_restarts.Count > 0)
        {
            var alive = SnapshotWorkers().Select(w => w.Sid).ToHashSet(StringComparer.Ordinal);
            foreach (var sid in _restarts.Keys.Where(sid => !alive.Contains(sid)).ToArray())
                _restarts.Remove(sid);
        }
    }

    /// <summary>
    /// Recreates the shared relay HttpClient after a silent poll. A TLS
    /// connection wedged by sleep/VPN/DNS never recovers on its own; a fresh
    /// pool does. Rate-limited so several silent sessions share one reset.
    /// </summary>
    private void ResetClientPool(DateTimeOffset now)
    {
        if (_ownedFactory is null)
            return;
        if (_lastClientResetUtc != default &&
            now - _lastClientResetUtc < TimeSpan.FromSeconds(60))
            return;
        _lastClientResetUtc = now;
        _ownedFactory.Reset();
        _log.Warn("Relay: соединения с relay пересозданы после молчания (сброс пула сокетов).");
    }

    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_config.Current.RelayEnabled)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    continue;
                }

                var sentTask = await SendNextTaskAsync(ct).ConfigureAwait(false);
                var sentLookup = await SendNextLookupResultsAsync(ct).ConfigureAwait(false);
                if (!sentTask && !sentLookup)
                    await _sendSignal.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn($"Relay: ошибка отправки задания — {ex.Message}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task<RelaySession> CreateSessionAsync(string? name, CancellationToken ct)
    {
        var cfg = _config.Current;
        if (cfg.RelaySessions.Count >= RelayDefaults.MaxPhones)
            throw new InvalidOperationException($"Не более {RelayDefaults.MaxPhones} телефонов одновременно.");

        var pair = RelayCrypto.CreateKeyPair();
        var client = _clientFactory(cfg);
        var deviceId = EnsureDeviceId(cfg);
        var created = await client.CreateSessionAsync(
            pair.PublicKey, RelayDefaults.ProductLabel, ct, deviceId).ConfigureAwait(false);

        var now = _time.GetUtcNow();
        var phoneName = string.IsNullOrWhiteSpace(name) ? NextPhoneName(cfg) : CleanName(name);
        var session = new RelaySession
        {
            Sid = created.Sid,
            Token = created.Token,
            ShortCode = NormalizeCode(created.ShortCode),
            Sas = created.Sas,
            Fingerprint = string.IsNullOrWhiteSpace(created.Fingerprint)
                ? SafeFingerprint(pair.PublicKey)
                : created.Fingerprint,
            PublicKey = pair.PublicKey,
            PrivateKey = pair.PrivateKey,
            CreatedAt = now,
            ExpiresAt = created.ExpiresAt,
            Label = string.IsNullOrWhiteSpace(created.Label) ? RelayDefaults.ProductLabel : created.Label,
            Name = phoneName,
        };

        _config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelaySessions.Add(session.Clone());
        });

        // SyncSessions creates the worker from the stored clone; use that object.
        var stored = FindSession(session.Sid) ?? session;
        EnsureWorker(stored);

        _ops.Add("relay.session",
            $"Интернет-режим: добавлен телефон «{stored.Name}», код {DisplayCode(stored)}", ok: true);
        _log.Info($"Relay: создана сессия {ShortSid(stored.Sid)} для «{stored.Name}», код {DisplayCode(stored)}.");
        RefreshStatus();
        return stored;
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (_disposed)
            return;
        SyncSessions();
        RefreshStatus();
    }

    private void OnTasksChanged(PackageChange change)
    {
        if (_disposed)
            return;
        if (change.AddedPending.Count > 0 || change.Changed)
        {
            SignalSend();
            RefreshStatus();
        }
    }

    private void OnTasksReleased(IReadOnlyList<string> taskIds)
    {
        if (_disposed || taskIds.Count == 0)
            return;

        // A released package may be sent again: forget the "already delivered" mark.
        var released = new HashSet<string>(taskIds, StringComparer.Ordinal);
        foreach (var worker in SnapshotWorkers())
        {
            worker.State.Update(st =>
            {
                st.Sent.RemoveAll(id => released.Contains(id));
                st.Queue.RemoveAll(id => released.Contains(id));
            });
        }

        SignalSend();
        Wake();
    }

    /// <summary>
    /// Startup reconciliation for the multi-session migration: ids an older Bridge
    /// already sent (<c>sent</c>) or whose result it already processed are marked as
    /// claimed by that phone, so the dispatcher never sends them again. <c>queue</c>
    /// is left alone — those packages were not sent yet.
    /// </summary>
    private int MigrateDeliveredClaims()
    {
        // One queue snapshot instead of a full scan per id (old `sent` may hold 2000 ids).
        var waiting = _tasks.GetTasks()
            .ToDictionary(v => v.Id, v => v, StringComparer.Ordinal);
        var claimed = 0;

        foreach (var worker in SnapshotWorkers())
        {
            var state = worker.State.Current;
            var ids = state.Sent
                .Concat(state.Processed)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var id in ids)
            {
                if (!waiting.TryGetValue(id, out var view))
                    continue; // already Done/Missing: nothing to restore
                if (view.ResultReceived || view.Status != PackageStatus.Pending)
                    continue; // finished or already claimed (local phone or another session)

                if (_tasks.TryClaimForRelay(id, worker.OwnerId, worker.ClaimName))
                    claimed++;
            }
        }

        if (_stateFile.MigratedFromLegacy && claimed > 0)
            _log.Info($"Relay: старый relay-state перенесён, {claimed} заданий помечены как выданные телефону.");
        else if (_stateFile.MigratedFromLegacy)
            _log.Info("Relay: старый relay-state перенесён (все ранее отправленные задания уже закрыты).");
        else if (claimed > 0)
            _log.Info($"Relay: восстановлено состояние отправки, помечено заданий: {claimed}.");

        if (claimed > 0)
            _ops.Add("relay.migration",
                $"Состояние интернет-режима перенесено: {claimed} заданий уже были на телефоне", ok: true);

        return claimed;
    }

    /// <summary>Ids that at least one session already delivered to its phone.</summary>
    private HashSet<string> DeliveredIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var worker in SnapshotWorkers())
        {
            foreach (var id in worker.State.Current.Sent)
                ids.Add(id);
        }

        return ids;
    }

    /// <summary>Brings workers in line with the configured session list.</summary>
    private void SyncSessions() => SyncSessionsLocked();

    private void SyncSessionsLocked()
    {
        List<RelaySessionWorker>? toDispose = null;
        List<RelaySessionWorker>? toStart = null;

        lock (_workersGate)
        {
            var cfg = _config.Current;
            var wanted = cfg.RelaySessions
                .Where(s => s is not null && s.Sid.Length > 0)
                .GroupBy(s => s.Sid, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToArray();

            foreach (var (sid, worker) in _workers.ToArray())
            {
                if (wanted.Any(s => string.Equals(s.Sid, sid, StringComparison.Ordinal)))
                    continue;
                _workers.Remove(sid);
                (toDispose ??= new List<RelaySessionWorker>()).Add(worker);
            }

            foreach (var session in wanted)
            {
                if (_workers.ContainsKey(session.Sid))
                    continue;
                var worker = CreateWorker(session);
                _workers[session.Sid] = worker;
                if (_started)
                    (toStart ??= new List<RelaySessionWorker>()).Add(worker);
            }
        }

        if (toDispose is not null)
            foreach (var worker in toDispose)
                DisposeWorker(worker);
        if (toStart is not null)
            foreach (var worker in toStart)
                worker.Start();
    }

    private RelaySessionWorker CreateWorker(RelaySession session)
    {
        var worker = new RelaySessionWorker(
            session,
            _stateFile.ForSession(session.Sid),
            _config,
            _tasks,
            _log,
            _ops,
            _clientFactory,
            _time,
            _pollPolicy,
            _activity,
            OnWorkerInvalidated,
            _lookup,
            OnWorkerDeviceKnown);
        worker.Changed += OnWorkerChanged;
        worker.PausedChanged += OnWorkerPausedChanged;
        return worker;
    }

    private void EnsureWorker(RelaySession session)
    {
        lock (_workersGate)
        {
            if (_workers.ContainsKey(session.Sid))
                return;
            var worker = CreateWorker(session);
            _workers[session.Sid] = worker;
            if (_started)
                worker.Start();
        }
    }

    private RelaySessionWorker? RemoveWorker(string sid)
    {
        RelaySessionWorker? worker;
        lock (_workersGate)
        {
            if (!_workers.TryGetValue(sid, out worker))
                return null;
            _workers.Remove(sid);
        }

        DisposeWorker(worker);
        return worker;
    }

    private void DisposeWorker(RelaySessionWorker worker)
    {
        try
        {
            worker.Changed -= OnWorkerChanged;
            worker.PausedChanged -= OnWorkerPausedChanged;
            worker.Dispose();
        }
        catch { /* best effort */ }
    }

    private void OnWorkerChanged(RelaySessionWorker worker) => RefreshStatus();

    /// <summary>
    /// A 1С card is ready for a relay phone: wake its poller (so a paused/sparse
    /// session is noticed) and the dispatcher, which sends the result immediately.
    /// </summary>
    private void OnLookupResultsReady(string owner)
    {
        if (_disposed)
            return;

        if (owner.StartsWith("relay:", StringComparison.Ordinal))
            FindWorker(owner["relay:".Length..])?.Wake();
        SignalSend();
    }

    /// <summary>
    /// Phone sent <c>progress kind="resume"</c>: wake the dispatcher at once so queued
    /// packages go out without waiting for the 1 s loop tick. Pause itself needs no
    /// wake — the dispatcher simply stops choosing that session.
    /// </summary>
    private void OnWorkerPausedChanged(RelaySessionWorker worker)
    {
        if (_disposed)
            return;
        if (!worker.IsPaused)
            SignalSend();
        RefreshStatus();
    }

    /// <summary>
    /// The relay refused the session (expired/revoked): replace it with a new one for
    /// the same phone so a single-phone setup keeps working without the UI.
    /// </summary>
    private void OnWorkerInvalidated(RelaySessionWorker worker)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (_disposed)
                    return;

                var sid = worker.Sid;
                var name = worker.DisplayName;
                RemoveWorker(sid);
                _stateFile.RemoveSession(sid);
                _config.Update(c => c.RelaySessions.RemoveAll(s =>
                    s is not null && string.Equals(s.Sid, sid, StringComparison.Ordinal)));
                RefreshStatus();

                if (!_config.Current.RelayEnabled)
                    return;
                await CreateSessionAsync(name, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn($"Relay: не удалось заменить сессию — {ex.Message}");
                SetError(ex.Message);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// A phone paired again: the relay reports the same per-installation hash on
    /// its new session. The old session is removed (its claims released so the
    /// packages go to the new phone), instead of leaving a dead duplicate that
    /// still competes for tasks.
    /// </summary>
    private void OnWorkerDeviceKnown(RelaySessionWorker worker)
    {
        var device = worker.DeviceId;
        if (string.IsNullOrWhiteSpace(device) || _disposed)
            return;

        foreach (var other in SnapshotWorkers())
        {
            if (ReferenceEquals(other, worker) ||
                string.Equals(other.Sid, worker.Sid, StringComparison.Ordinal) ||
                !string.Equals(other.DeviceId, device, StringComparison.Ordinal))
                continue;

            _log.Info($"Relay: телефон уже был подключён — сеанс {ShortSid(other.Sid)} «{other.DisplayName}» " +
                      $"заменён новым {ShortSid(worker.Sid)} «{worker.DisplayName}».");
            _ops.Add("relay.replace",
                $"Телефон «{other.DisplayName}» переподключён: старый сеанс заменён, задания переходят новому");

            var oldSid = other.Sid;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RemoveSessionAsync(oldSid, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.Warn($"Relay: не удалось убрать старый сеанс {ShortSid(oldSid)} телефона — {ex.Message}");
                }
            }, CancellationToken.None);
        }
    }

    private void RefreshStatus()
    {
        if (_disposed)
            return;

        var status = ComputeStatus();        var changed = false;
        lock (_statusGate)
        {
            if (_status.State != status.State ||
                !string.Equals(_status.Detail, status.Detail, StringComparison.Ordinal) ||
                !string.Equals(_status.ShortCode, status.ShortCode, StringComparison.Ordinal) ||
                _status.LastTransferAt != status.LastTransferAt ||
                !string.Equals(_status.LastTransferName, status.LastTransferName, StringComparison.Ordinal) ||
                !string.Equals(_status.LastTransferDirection, status.LastTransferDirection, StringComparison.Ordinal) ||
                _status.Queued != status.Queued ||
                _status.PendingAcks != status.PendingAcks ||
                !string.Equals(_status.Sas, status.Sas, StringComparison.Ordinal) ||
                _status.Sparse != status.Sparse ||
                _status.Paused != status.Paused ||
                !Equals(_status.License, status.License))
            {
                _status = status;
                changed = true;
            }
        }

        if (changed)
        {
            try { StatusChanged?.Invoke(); } catch { /* UI subscriber */ }
        }
    }

    private RelayStatus ComputeStatus()
    {
        var cfg = _config.Current;
        var phones = Phones;
        if (!cfg.RelayEnabled)
            return BuildStatus(RelayState.Disabled, "Выключен", null);

        if (phones.Count == 0)
            return BuildStatus(RelayState.WaitingPhone, "Телефоны не добавлены", null);

        if (phones.Count == 1)
            return phones[0].Status;

        var connected = phones.Count(p => p.Status.State == RelayState.Connected);
        var paused = phones.Count(p => p.Status.Paused);
        var waiting = phones.Count(p => p.Status.State == RelayState.WaitingPhone);
        var starting = phones.Count(p => p.Status.State == RelayState.Starting);
        var error = phones.FirstOrDefault(p => p.Status.State == RelayState.Error);

        var (state, detail) =
            connected > 0 ? (RelayState.Connected, paused > 0
                    ? $"Телефонов на связи: {connected} из {phones.Count}, на паузе: {paused}"
                    : $"Телефонов на связи: {connected} из {phones.Count}")
            : waiting > 0 ? (RelayState.WaitingPhone, $"Ожидание телефонов: {waiting} из {phones.Count}")
            : starting > 0 ? (RelayState.Starting, "Подключение…")
            : error is not null ? (RelayState.Error, error.Status.Detail)
            : (RelayState.WaitingPhone, $"Телефонов не на связи: {phones.Count}");

        var first = phones[0].Status;
        var lastTransfer = phones
            .Where(p => p.Status.LastTransferAt is not null)
            .OrderByDescending(p => p.Status.LastTransferAt)
            .FirstOrDefault();
        var license = phones.Select(p => p.Status.License).FirstOrDefault(l => l is not null);

        return BuildStatus(state, detail, first.ShortCode, first.Sas, license,
            lastTransfer?.Status.LastTransferAt,
            lastTransfer?.Status.LastTransferName,
            lastTransfer?.Status.LastTransferDirection,
            phones.All(p => p.Status.Sparse),
            phones.All(p => p.Status.Paused),
            phones.Sum(p => p.Status.PendingAcks));
    }

    private RelayStatus BuildStatus(
        RelayState state,
        string detail,
        string? code,
        string? sas = null,
        RelayLicenseReport? license = null,
        DateTimeOffset? lastTransferAt = null,
        string? lastTransferName = null,
        string? lastTransferDirection = null,
        bool sparse = false,
        bool paused = false,
        int pendingAcks = 0)
    {
        return new RelayStatus(
            state,
            detail,
            string.IsNullOrWhiteSpace(code) ? null : NormalizeCode(code),
            lastTransferAt,
            lastTransferName,
            lastTransferDirection,
            0,
            sparse,
            sas,
            license,
            paused,
            pendingAcks);
    }

    private void SetStatus(RelayState state, string detail)
    {
        var changed = false;
        lock (_statusGate)
        {
            if (_status.State != state || !string.Equals(_status.Detail, detail, StringComparison.Ordinal))
            {
                var current = _status;
                _status = current with { State = state, Detail = detail };
                changed = true;
            }
        }

        if (changed)
        {
            try { StatusChanged?.Invoke(); } catch { /* UI subscriber */ }
        }
    }

    private void SetStartingStatus()
    {
        if (_config.Current.RelaySessions.Count == 0)
            SetStatus(RelayState.Starting, "Подготовка…");
    }

    private void SetError(string detail)
    {
        var changed = false;
        lock (_statusGate)
        {
            _status = _status with { State = RelayState.Error, Detail = detail };
            changed = true;
        }

        if (changed)
        {
            try { StatusChanged?.Invoke(); } catch { /* UI subscriber */ }
        }
    }

    private RelaySessionWorker? FirstWorker()
    {
        lock (_workersGate)
        {
            return _workers.Values
                .OrderBy(w => w.Session.CreatedAt)
                .ThenBy(w => w.Session.Sid, StringComparer.Ordinal)
                .FirstOrDefault();
        }
    }

    private RelaySessionWorker? FindWorker(string sid)
    {
        lock (_workersGate)
            return _workers.TryGetValue(sid, out var worker) ? worker : null;
    }

    private RelaySessionWorker[] SnapshotWorkers()
    {
        lock (_workersGate)
            return _workers.Values.ToArray();
    }

    private RelaySession? FindSession(string sid) =>
        _config.Current.RelaySessions.FirstOrDefault(s =>
            s is not null && string.Equals(s.Sid, sid, StringComparison.Ordinal));

    private string EnsureDeviceId(AppConfig cfg)
    {
        if (RelayCrypto.TryDecodeSecret(cfg.RelayDeviceSecret, out _))
            return RelayCrypto.DeviceId(cfg.RelayDeviceSecret);

        var secret = RelayCrypto.CreateDeviceSecret();
        _config.Update(c => c.RelayDeviceSecret = secret);
        return RelayCrypto.DeviceId(secret);
    }

    private static string NextPhoneName(AppConfig cfg)
    {
        var used = new HashSet<string>(
            cfg.RelaySessions.Where(s => s is not null).Select(s => s.Name),
            StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i <= RelayDefaults.MaxPhones + 1; i++)
        {
            var candidate = $"Телефон {i}";
            if (used.Add(candidate))
                return candidate;
        }

        return "Телефон";
    }

    private static string CleanName(string? value)
    {
        var cleaned = new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length > 32)
            cleaned = cleaned[..32];
        return cleaned.Length == 0 ? "Телефон" : cleaned;
    }

    private static bool IsUsable(RelaySession? session, out RelaySession? usable)
    {
        usable = null;
        if (session is null ||
            session.Sid.Length != 32 ||
            !session.Sid.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(session.Token) ||
            !session.Token.StartsWith("v2.", StringComparison.Ordinal) ||
            !RelayCrypto.TryDecodePublicKey(session.PublicKey, out _) ||
            !RelayCrypto.TryDecodePrivateKey(session.PrivateKey, out _))
            return false;

        usable = session;
        return session.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2);
    }

    private static string NormalizeCode(string? value) =>
        (value ?? "").Trim().ToUpperInvariant().Replace("-", "").Replace(" ", "");

    private static string DisplayCode(RelaySession session)
    {
        var code = NormalizeCode(session.ShortCode);
        return code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;
    }

    private static string ShortSid(string sid) =>
        sid.Length <= 8 ? sid : sid[..8] + "…";

    private static string SafeFingerprint(string publicKey)
    {
        try { return RelayCrypto.Fingerprint(publicKey); } catch { return ""; }
    }

    private void SignalSend()
    {
        try
        {
            if (_sendSignal.CurrentCount == 0)
                _sendSignal.Release();
        }
        catch (SemaphoreFullException) { /* already signalled */ }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    public void Dispose()
    {
        lock (_statusGate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try { _config.Changed -= OnConfigChanged; } catch { /* ignore */ }
        if (_lookup is not null)
        {
            try { _lookup.ResultsReady -= OnLookupResultsReady; } catch { /* ignore */ }
        }
        _tasks.Changed -= OnTasksChanged;
        _tasks.Released -= OnTasksReleased;
        try { _cts?.Cancel(); } catch { /* ignore */ }

        var workers = SnapshotWorkers();
        lock (_workersGate) _workers.Clear();
        foreach (var worker in workers)
            DisposeWorker(worker);

        try
        {
            if (_dispatchTask is not null)
                _dispatchTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch { /* best effort */ }

        _cts?.Dispose();
        _sessionGate.Dispose();
        _sendGate.Dispose();
        _sendSignal.Dispose();
        _ownedFactory?.Dispose();
    }

    /// <summary>Silent-poller restart bookkeeping for one session.</summary>
    private readonly record struct WorkerRestart(int Attempts, DateTimeOffset RestartedAt);
}
