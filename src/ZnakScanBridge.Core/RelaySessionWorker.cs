using System.Security.Cryptography;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// One internet-mode phone: its own relay v2 session, long-poll cursor and SAS.
/// Sending order is owned by <see cref="RelayService"/> (one package — exactly one
/// phone), so a worker never picks tasks by itself.
/// </summary>
public sealed class RelaySessionWorker : IDisposable
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);
    /// <summary>
    /// Protocol acknowledgements are housekeeping, not user work. A relay that keeps
    /// rejecting them must not leave an eternal backlog: after this age the ids are
    /// dropped (the relay will expire them by its own TTL anyway).
    /// </summary>
    private static readonly TimeSpan PendingAckMaxAge = TimeSpan.FromMinutes(15);
    /// <summary>First retry pause after a failed ack; doubles up to <see cref="AckBackoffMax"/>.</summary>
    private static readonly TimeSpan AckBackoffBase = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AckBackoffMax = TimeSpan.FromMinutes(5);
    /// <summary>Base64url ciphertext bigger than this is dropped before decryption.</summary>
    private const int MaxCipherChars = 28 * 1024 * 1024;
    private const string PausedDetail = "Пауза: телефон в локальной сети, задания через интернет не отправляются";

    private readonly RelaySession _session;
    private readonly RelayStateStore _state;
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly Func<AppConfig, IRelayClient> _clientFactory;
    private readonly TimeProvider _time;
    private readonly RelayPollPolicy _pollPolicy;
    private readonly TransferActivity _activity;
    private readonly Action<RelaySessionWorker> _onInvalidated;
    private readonly Action<RelaySessionWorker>? _onDeviceKnown;
    private readonly LookupStore? _lookup;
    private readonly object _statusGate = new();
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly SemaphoreSlim _pollWake = new(0, 1);
    private readonly RelayTrafficMeter _traffic = new();
    private DateTimeOffset _lastActivityUtc;
    private DateTimeOffset _startedUtc;
    private DateTimeOffset _lastAttemptUtc;
    private DateTimeOffset _lastSuccessUtc;
    /// <summary>When the next ack delivery may be attempted after a failure.</summary>
    private DateTimeOffset _ackRetryAtUtc;
    private int _ackFailures;
    /// <summary>True after the first failure; prevents a log line every poll.</summary>
    private bool _ackFailureLogged;
    /// <summary>True after a stale backlog was dropped; prevents a log line every flush.</summary>
    private bool _ackStaleLogged;
    /// <summary>
    /// Предел на один вызов long-poll. HttpClient.Timeout (70 с) не покрывает чтение
    /// тела ответа при ResponseHeadersRead, поэтому ограничиваем весь вызов сами:
    /// иначе «зависший» сокет оставляет опрос мёртвым навсегда.
    /// </summary>
    private static readonly TimeSpan PollCallTimeout = TimeSpan.FromSeconds(70);

    /// <summary>
    /// Дольше этого без ответа relay считаем связь потерянной (в статусе и UI).
    /// Совпадает с порогом перезапуска опроса: ПК и телефон называют одну и ту
    /// же потерю одновременно.
    /// </summary>
    private static readonly TimeSpan RelayStaleAfter = RelayWorkerLiveness.SilenceLimit;
    private volatile bool _sparseMode;
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private bool _started;
    private bool _disposed;
    private int _invalidated;
    private RelayStatus _status;
    /// <summary>Name reported by the phone inside E2E payloads; null for old phones.</summary>
    private volatile string? _phoneName;

    public RelaySessionWorker(
        RelaySession session,
        RelayStateStore state,
        ConfigStore config,
        TaskStore tasks,
        BridgeLog log,
        OperationLog ops,
        Func<AppConfig, IRelayClient> clientFactory,
        TimeProvider time,
        RelayPollPolicy pollPolicy,
        TransferActivity activity,
        Action<RelaySessionWorker> onInvalidated,
        LookupStore? lookup = null,
        Action<RelaySessionWorker>? onDeviceKnown = null)
    {
        _session = session;
        _state = state;
        _config = config;
        _tasks = tasks;
        _log = log;
        _ops = ops;
        _clientFactory = clientFactory;
        _time = time;
        _pollPolicy = pollPolicy;
        _activity = activity;
        _onInvalidated = onInvalidated;
        _lookup = lookup;
        _onDeviceKnown = onDeviceKnown;
        _lastActivityUtc = _time.GetUtcNow();
        _startedUtc = _lastActivityUtc;
        _phoneName = CleanPhoneName(_state.Current.PhoneDisplayName);

        _status = BuildStatus(
            string.IsNullOrWhiteSpace(_state.Current.PhonePublicKey) ? RelayState.WaitingPhone : RelayState.Connected,
            string.IsNullOrWhiteSpace(_state.Current.PhonePublicKey)
                ? "Подключено к relay, ожидание телефона"
                : "Подключено");
    }

    public RelaySession Session => _session;
    public string Sid => _session.Sid;
    public string StatePath => _state.Path;

    /// <summary>
    /// Operator-visible phone name; never sent to the relay. Prefer the name the
    /// phone itself reported inside the encrypted relay messages (same «Имя этого
    /// сканера» as in LAN mode); older builds fall back to the session label.
    /// </summary>
    public string DisplayName
    {
        get
        {
            var reported = _phoneName;
            if (!string.IsNullOrWhiteSpace(reported))
                return reported;
            return string.IsNullOrWhiteSpace(_session.Name) ? "Телефон" : _session.Name.Trim();
        }
    }

    /// <summary>Claim owner id, unique per relay session (also used for release on delete).</summary>
    public string OwnerId => "relay:" + _session.Sid;

    /// <summary>Text shown in the queue as «кому отправлено».</summary>
    public string ClaimName => $"{DisplayName} (интернет)";

    public RelayStateStore State => _state;
    public RelayStatus Status { get { lock (_statusGate) return _status; } }

    /// <summary>Test seam: в проде статус пересчитывает сторож RelayService.</summary>
    internal void RefreshStatusForTests() => RefreshStatus();
    public RelayTrafficStats Traffic => _traffic.Snapshot(_time.GetUtcNow());
    public bool IsConnected => !string.IsNullOrWhiteSpace(_state.Current.PhonePublicKey);

    /// <summary>
    /// The one-time code/QR has been used: a phone joined this session (now or in a
    /// previous run). The code stays hidden even when the phone is briefly offline.
    /// </summary>
    public bool CodeUsed => IsConnected || _state.Current.EverConnected;

    /// <summary>Stable per-installation hash of the phone, reported by the relay.</summary>
    public string? DeviceId => _state.Current.PhoneDeviceId;
    public bool IsUsable => IsSessionUsable(_session, out _);

    /// <summary>
    /// Phone switched to the local channel and asked not to receive internet tasks
    /// (<c>progress kind="pause"</c>). Polling, acks and results keep working.
    /// </summary>
    public bool IsPaused => _state.Current.Paused;

    /// <summary>Raised after this worker's own status changed (SAS, join, transfer).</summary>
    public event Action<RelaySessionWorker>? Changed;

    /// <summary>
    /// Raised after a <c>pause</c>/<c>resume</c> progress message. The service listens
    /// to wake its dispatcher immediately when a phone comes back to the internet.
    /// </summary>
    public event Action<RelaySessionWorker>? PausedChanged;

    public void Start()
    {
        lock (_statusGate)
        {
            if (_started || _disposed)
                return;
            _started = true;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _pollTask = Task.Run(() => PollLoopAsync(ct), CancellationToken.None);
        _log.Info($"Relay: сессия {ShortSid(Sid)} ({DisplayName}) запущена.");
    }

    /// <summary>Когда цикл опроса последний раз начинал запрос (UTC).</summary>
    public DateTimeOffset LastAttemptUtc
    {
        get { lock (_statusGate) return _lastAttemptUtc; }
    }

    /// <summary>Когда relay последний раз ответил (UTC); null — ещё ни разу.</summary>
    public DateTimeOffset LastSuccessUtc
    {
        get { lock (_statusGate) return _lastSuccessUtc; }
    }

    /// <summary>
    /// When this worker (i.e. this poll loop) was created. A worker that never
    /// answered is measured from here, not from the epoch.
    /// </summary>
    public DateTimeOffset StartedUtc => _startedUtc;

    /// <summary>
    /// Цикл опроса завершился сам, без остановки службы: обычно значит, что
    /// необработанное исключение убило Task, и без перезапуска опрос не вернётся.
    /// </summary>
    public bool IsPollLoopDead
    {
        get
        {
            var task = _pollTask;
            var cts = _cts;
            return task is { IsCompleted: true } && !_disposed && cts is { IsCancellationRequested: false };
        }
    }

    /// <summary>Returns the poller to the normal long-poll (file appeared, join, manual check).</summary>
    public void Wake()
    {
        _lastActivityUtc = _time.GetUtcNow();
        if (_sparseMode)
            SetSparseMode(false);
        try { _pollWake.Release(); }
        catch (SemaphoreFullException) { /* already signalled */ }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    public async Task<bool> PollOnceAsync(CancellationToken ct)
    {
        await _pollGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_config.Current.RelayEnabled)
                return false;
            if (!IsSessionUsable(_session, out var session))
                return false;

            var state = _state.Current;
            var cfg = _config.Current;
            var client = _clientFactory(cfg);
            // Short window only while the QR is fresh and the phone never connected.
            var phoneKnown = !string.IsNullOrWhiteSpace(state.PhonePublicKey);
            var everConnected = phoneKnown || state.EverConnected;
            var fastWindow = TimeSpan.FromMinutes(Math.Clamp(cfg.RelayQrFastMinutes, 0, 60));
            var sinceShown = _time.GetUtcNow() - _session.CreatedAt;
            var waitSeconds = _pollPolicy.WaitSeconds(phoneKnown, everConnected, sinceShown, fastWindow);

            var result = await PollWithTrafficAsync(client, session!, state.After, waitSeconds, ct)
                .ConfigureAwait(false);

            if (result.Lost)
            {
                lock (_statusGate) _lastSuccessUtc = _time.GetUtcNow();
                _log.Warn($"Relay: часть сообщений сессии {ShortSid(Sid)} потеряна по TTL; курсор сброшен.");
                _state.Update(st => st.After = null);
                return false;
            }

            if (result.NoContent)
            {
                var gotPeer = false;
                if (IsValidPeerKey(result.PeerPublicKey) &&
                    !string.Equals(state.PhonePublicKey, result.PeerPublicKey, StringComparison.Ordinal))
                {
                    _state.Update(st =>
                    {
                        st.PhonePublicKey = result.PeerPublicKey;
                        st.EverConnected = true;
                    });
                    gotPeer = true;
                    TouchActivity();
                    _ops.Add("relay.join", $"Интернет-режим: телефон «{DisplayName}» подключён");
                    _log.Info($"Relay: телефон «{DisplayName}» подключён к сессии {ShortSid(Sid)}.");
                }

                if (!string.IsNullOrWhiteSpace(result.PeerDeviceId) &&
                    !string.Equals(state.PhoneDeviceId, result.PeerDeviceId, StringComparison.Ordinal))
                {
                    _state.Update(st => st.PhoneDeviceId = result.PeerDeviceId);
                    NotifyDeviceKnown();
                }

                await FlushAcksAsync(ct).ConfigureAwait(false);
                if (gotPeer)
                    SetStatus(RelayState.Connected, ConnectedDetail());
                else
                    RefreshStatus();
                lock (_statusGate) _lastSuccessUtc = _time.GetUtcNow();
                return gotPeer;
            }

            var peerChanged = false;
            if (IsValidPeerKey(result.PeerPublicKey) &&
                !string.Equals(state.PhonePublicKey, result.PeerPublicKey, StringComparison.Ordinal))
            {
                _state.Update(st =>
                {
                    st.PhonePublicKey = result.PeerPublicKey;
                    st.EverConnected = true;
                });
                peerChanged = true;
                _ops.Add("relay.join", $"Интернет-режим: телефон «{DisplayName}» подключён");
                _log.Info($"Relay: телефон «{DisplayName}» подключён к сессии {ShortSid(Sid)}.");
                state = _state.Current;
            }

            if (!string.IsNullOrWhiteSpace(result.PeerDeviceId) &&
                !string.Equals(state.PhoneDeviceId, result.PeerDeviceId, StringComparison.Ordinal))
            {
                _state.Update(st => st.PhoneDeviceId = result.PeerDeviceId);
                state = _state.Current;
                NotifyDeviceKnown();
            }

            var processedAny = false;
            var lastId = state.After;
            foreach (var message in result.Messages)
            {
                ct.ThrowIfCancellationRequested();
                var current = _state.Current;
                if (current.Processed.Contains(message.Id, StringComparer.Ordinal))
                {
                    lastId = message.Id;
                    continue;
                }

                if (string.Equals(message.From, "phone", StringComparison.Ordinal) &&
                    string.Equals(message.Type, "result", StringComparison.Ordinal))
                {
                    var handled = HandleResultMessage(session!, message);
                    if (!handled)
                        throw new IOException("Не удалось сохранить результат из relay; повторю запрос.");

                    _state.Update(st =>
                    {
                        if (!st.Processed.Contains(message.Id, StringComparer.Ordinal))
                            st.Processed.Add(message.Id);
                        if (!st.PendingAcks.Contains(message.Id, StringComparer.Ordinal))
                            st.PendingAcks.Add(message.Id);
                        st.PendingAcksSince ??= _time.GetUtcNow();
                    });
                    processedAny = true;
                }

                // Informational channel: the phone reports its license status there.
                // Unknown progress kinds are acknowledged and ignored without a trace.
                if (string.Equals(message.From, "phone", StringComparison.Ordinal) &&
                    string.Equals(message.Type, RelayLicense.ProgressType, StringComparison.Ordinal))
                {
                    HandleProgressMessage(session!, message);
                    _state.Update(st =>
                    {
                        if (!st.Processed.Contains(message.Id, StringComparer.Ordinal))
                            st.Processed.Add(message.Id);
                        if (!st.PendingAcks.Contains(message.Id, StringComparer.Ordinal))
                            st.PendingAcks.Add(message.Id);
                        st.PendingAcksSince ??= _time.GetUtcNow();
                    });
                    processedAny = true;
                }

                lastId = message.Id;
            }

            _state.Update(st =>
            {
                var next = result.NextAfter;
                if (!string.IsNullOrWhiteSpace(next))
                    st.After = next;
                else if (!string.IsNullOrWhiteSpace(lastId))
                    st.After = lastId;
            });

            if (result.ExpiresAt is { } expires && expires != session!.ExpiresAt)
                UpdateSessionExpiry(expires);

            await FlushAcksAsync(ct).ConfigureAwait(false);
            if (peerChanged)
                SetStatus(RelayState.Connected, ConnectedDetail());
            else
                RefreshStatus();

            lock (_statusGate) _lastSuccessUtc = _time.GetUtcNow();
            if (processedAny || peerChanged || result.Messages.Count > 0)
                TouchActivity();
            return processedAny || peerChanged || result.Messages.Count > 0;
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private static bool IsValidPeerKey(string? peerPublicKey) =>
        !string.IsNullOrWhiteSpace(peerPublicKey) &&
        RelayCrypto.TryDecodePublicKey(peerPublicKey, out _);

    /// <summary>
    /// Encrypts and posts one package to this phone. Returns false on any recoverable
    /// failure so the caller can put the package back into the shared pool.
    /// </summary>
    public async Task<bool> SendTaskAsync(PackageView task, CancellationToken ct)
    {
        using var transfer = _activity.Track("relay-send");
        if (!_config.Current.RelayEnabled || _state.Current.Paused || !IsSessionUsable(_session, out var session))
            return false;

        var state = _state.Current;
        if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
            return false;

        var path = Path.Combine(_tasks.InDir, task.File);
        if (!string.Equals(Path.GetFileName(path), task.File, StringComparison.Ordinal) || !File.Exists(path))
        {
            _log.Warn($"Relay: файл задания исчез, пропущен: {task.File}.");
            return false;
        }

        var isCollect = string.Equals(task.Kind, TaskKind.Collect, StringComparison.Ordinal);
        byte[] data = Array.Empty<byte>();
        if (!isCollect)
        {
            data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (data.Length > RelayService.MaxRelayFileBytes)
            {
                _ops.Add("relay.skip", $"Файл больше {RelayService.MaxRelayFileBytes / (1024 * 1024)} МБ: {task.File}", ok: false);
                _log.Warn($"Relay: файл {task.File} больше лимита и не отправлен.");
                return false;
            }
        }

        var keys = DeriveKeys(session!, state.PhonePublicKey!);
        // A collect request is meta-only: no code list is sent, the phone starts a
        // free-form scan mode for this request_id.
        var payload = new RelayTaskPayload
        {
            TaskId = task.Id,
            TaskName = task.File,
            Name = task.File,
            ContentType = isCollect ? "application/json; charset=utf-8" : FileNames.ContentTypeFor(task.File),
            Size = isCollect ? 0 : data.LongLength,
            Sha256 = isCollect ? "" : Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
            DataBase64 = isCollect ? "" : Convert.ToBase64String(data),
            Kind = isCollect ? TaskKind.Collect : null,
            // HTTP type=task carries request_id/title/scenario alongside the file
            // content; ordinary file tasks have them null and keep the old shape.
            RequestId = task.RequestId,
            Title = task.Title,
            Scenario = task.Scenario,
        };
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api);

        try
        {
            var envelope = CreateEnvelope(session!, "task", plain, keys.BridgeToPhone, ackOf: null);

            // The phone may have switched to the local channel after the dispatcher
            // selected it. Do not post: the caller returns the package to the pool.
            if (_state.Current.Paused)
            {
                _log.Info($"Relay: «{DisplayName}» на паузе — задание {task.File} не отправлено.");
                return false;
            }

            var client = _clientFactory(_config.Current);
            await PostWithTrafficAsync(client, session!, envelope, ct).ConfigureAwait(false);

            _state.Update(st =>
            {
                if (!st.Sent.Contains(task.Id, StringComparer.Ordinal))
                    st.Sent.Add(task.Id);
                st.LastTransferAt = _time.GetUtcNow();
                st.LastTransferName = task.File;
                st.LastTransferDirection = "send";
            });
            _ops.Add("relay.task", $"Отправлено в интернет «{DisplayName}»: {task.File}", ok: true);
            _log.Info($"Relay: отправлено задание {task.File} на «{DisplayName}» ({data.Length} Б).");
            TouchActivity();
            SetStatus(RelayState.Connected, ConnectedDetail());
            return true;
        }
        catch (RelayApiException ex) when (ex.Status is 400 or 409 or 413 or 415 or 422)
        {
            _ops.Add("relay.skip", $"Relay отклонил {task.File}: {ex.Code}", ok: false);
            _log.Warn($"Relay: задание {task.File} отклонено ({ex.Status} {ex.Code}), пропущено.");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"Relay: не удалось отправить {task.File} на «{DisplayName}» — {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Отправляет этой сессии ещё не доставленные карточки «Информация о товаре»
    /// внутри <c>type=task</c>, <c>kind=lookup_result</c>. Возвращает true, если
    /// хотя бы одна пачка ушла. Пометка «доставлено» ставится после успешной
    /// отправки, поэтому обрыв связи не теряет карточку.
    /// </summary>
    public async Task<bool> SendLookupResultsAsync(CancellationToken ct)
    {
        if (_lookup is null)
            return false;
        if (!_config.Current.RelayEnabled || _state.Current.Paused ||
            !IsSessionUsable(_session, out var session))
            return false;

        var state = _state.Current;
        if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
            return false;

        var results = _lookup.TakeForRelay(OwnerId, 5);
        if (results.Count == 0)
            return false;

        using var transfer = _activity.Track("relay-send");
        var payload = new RelayLookupResultPayload
        {
            Results = results.Select(LookupValidation.ResultToDto).ToList(),
        };
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api);

        try
        {
            var keys = DeriveKeys(session!, state.PhonePublicKey!);
            var envelope = CreateEnvelope(session!, "task", plain, keys.BridgeToPhone, ackOf: null);

            // Телефон мог уйти в локальную сеть, пока результат готовился.
            if (_state.Current.Paused)
                return false;

            var client = _clientFactory(_config.Current);
            await PostWithTrafficAsync(client, session!, envelope, ct).ConfigureAwait(false);

            _lookup.MarkRelayed(OwnerId, results.Select(r => r.RequestId).ToArray());
            _state.Update(st =>
            {
                st.LastTransferAt = _time.GetUtcNow();
                st.LastTransferName = "информация о товаре";
                st.LastTransferDirection = "send";
            });
            _ops.Add("relay.lookup.send", $"отправлена информация о товаре: {results.Count}", ok: true);
            _log.Info($"Relay: отправлены карточки информации на «{DisplayName}» ({results.Count} шт.).");
            TouchActivity();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"Relay: не удалось отправить карточку информации на «{DisplayName}» — {ex.Message}");
            return false;
        }
    }

    public async Task FlushAcksAsync(CancellationToken ct)
    {
        if (!IsSessionUsable(_session, out var session))
            return;
        var state = _state.Current;
        if (state.PendingAcks.Count == 0)
        {
            ResetAckBackoff();
            return;
        }
        if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
            return;

        var now = _time.GetUtcNow();
        if (now < _ackRetryAtUtc)
            return;

        // Acks queued by design are transient: the phone polls, the relay expires old
        // ids. A relay that keeps rejecting them must not grow an eternal backlog or
        // make the queue look like unfinished user work.
        if (state.PendingAcksSince is not { } since)
        {
            _state.Update(st => st.PendingAcksSince ??= now);
            since = now;
        }

        if (now - since >= PendingAckMaxAge)
        {
            var dropped = state.PendingAcks.Count;
            _state.Update(st =>
            {
                st.PendingAcks.Clear();
                st.PendingAcksSince = null;
            });
            if (!_ackStaleLogged)
            {
                _ackStaleLogged = true;
                _log.Warn($"Relay: {dropped} протокольных подтверждений «{DisplayName}» не приняты за " +
                          $"{PendingAckMaxAge.TotalMinutes:0} мин и отброшены; это не задания и не результаты.");
            }
            ResetAckBackoff(keepStaleFlag: true);
            return;
        }

        var keys = DeriveKeys(session!, state.PhonePublicKey!);
        foreach (var ackOf in state.PendingAcks.ToArray())
        {
            var envelope = CreateEnvelope(session!, "ack", Array.Empty<byte>(), keys.BridgeToPhone, ackOf);
            var client = _clientFactory(_config.Current);
            try
            {
                await PostWithTrafficAsync(client, session!, envelope, ct).ConfigureAwait(false);
                _state.Update(st =>
                {
                    st.PendingAcks.RemoveAll(id => string.Equals(id, ackOf, StringComparison.Ordinal));
                    if (st.PendingAcks.Count == 0)
                        st.PendingAcksSince = null;
                });
                ResetAckBackoff();
            }
            catch (RelayApiException ex) when (ex.Status is 404 or 410)
            {
                // The relay already forgot this message: there is nothing to confirm.
                _state.Update(st =>
                {
                    st.PendingAcks.RemoveAll(id => string.Equals(id, ackOf, StringComparison.Ordinal));
                    if (st.PendingAcks.Count == 0)
                        st.PendingAcksSince = null;
                });
                ResetAckBackoff();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _ackFailures++;
                var delay = AckDelay(_ackFailures);
                _ackRetryAtUtc = _time.GetUtcNow() + delay;
                if (!_ackFailureLogged)
                {
                    _ackFailureLogged = true;
                    _log.Warn($"Relay: ack для «{DisplayName}» не отправлен ({ex.Message}); " +
                              $"повторю не раньше чем через {delay.TotalSeconds:0} с, без повторов в журнале.");
                }
                break;
            }
        }
    }

    private static TimeSpan AckDelay(int failures)
    {
        var seconds = AckBackoffBase.TotalSeconds * Math.Pow(2, Math.Max(0, Math.Min(failures - 1, 6)));
        return TimeSpan.FromSeconds(Math.Min(seconds, AckBackoffMax.TotalSeconds));
    }

    private void ResetAckBackoff(bool keepStaleFlag = false)
    {
        var recovered = _ackFailureLogged;
        _ackFailures = 0;
        _ackRetryAtUtc = default;
        _ackFailureLogged = false;
        if (!keepStaleFlag)
            _ackStaleLogged = false;
        if (recovered)
            _log.Info($"Relay: протокольные подтверждения «{DisplayName}» снова отправляются.");
    }

    private async Task<RelayPollResult> PollWithTrafficAsync(
        IRelayClient client, RelaySession session, string? after, int waitSeconds, CancellationToken ct)
    {
        // Request estimate: method+path+auth/UA headers and the query string.
        var requestBytes = 420L + session.Sid.Length + (after?.Length ?? 0) +
                           waitSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        try
        {
            var result = await client.GetMessagesAsync(session.Sid, session.Token, after, waitSeconds, ct)
                .ConfigureAwait(false);
            _traffic.Record(requestBytes, result.ResponseBytes, _time.GetUtcNow());
            return result;
        }
        catch
        {
            _traffic.Record(requestBytes, 0, _time.GetUtcNow());
            throw;
        }
    }

    private async Task PostWithTrafficAsync(
        IRelayClient client, RelaySession session, RelayEnvelope envelope, CancellationToken ct)
    {
        // Ciphertext dominates the body; headers are a small fixed overhead.
        var bodyBytes = 300L + envelope.Ct.Length + envelope.Nonce.Length;
        try
        {
            await client.PostMessageAsync(session.Sid, session.Token, envelope, ct).ConfigureAwait(false);
            _traffic.Record(400 + bodyBytes, 200, _time.GetUtcNow());
        }
        catch
        {
            _traffic.Record(400 + bodyBytes, 0, _time.GetUtcNow());
            throw;
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        var errorAttempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_config.Current.RelayEnabled)
                {
                    SetStatus(RelayState.Disabled, "Выключен");
                    await Task.Delay(IdleDelay, ct).ConfigureAwait(false);
                    continue;
                }

                if (!IsSessionUsable(_session, out _))
                {
                    InvalidateOnce();
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    continue;
                }

                lock (_statusGate) _lastAttemptUtc = _time.GetUtcNow();

                // Свой предел на весь вызов: HttpClient.Timeout не покрывает чтение
                // тела при ResponseHeadersRead, а «зависший» сокет не должен
                // останавливать опрос навсегда.
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callCts.CancelAfter(PollCallTimeout);

                var polled = await PollOnceAsync(callCts.Token).ConfigureAwait(false);
                errorAttempt = 0;
                if (polled)
                {
                    SetSparseMode(false);
                    continue;
                }

                if (IsSparseEligible())
                {
                    SetSparseMode(true);
                    await WaitSparseAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    SetSparseMode(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (RelayApiException ex) when (ex.Status is 401 or 404 or 410)
            {
                _log.Warn($"Relay: сессия {ShortSid(Sid)} ({DisplayName}) недействительна ({ex.Status} {ex.Code}).");
                _ops.Add("relay.error", $"Сессия «{DisplayName}» истекла или отозвана", ok: false);
                InvalidateOnce();
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Сюда попадает и TaskCanceledException от нашего PollCallTimeout:
                // это обычный таймаут сети, а не остановка — опрос продолжается.
                var timedOut = ex is OperationCanceledException;
                var detail = timedOut
                    ? $"relay не ответил за {PollCallTimeout.TotalSeconds:0} с"
                    : ex.Message;
                SetStatus(RelayState.Error, detail);
                _log.Warn(timedOut
                    ? $"Relay: таймаут ответа ({DisplayName}) — {PollCallTimeout.TotalSeconds:0} с, повтор."
                    : $"Relay: ошибка long-poll ({DisplayName}) — {ex.Message}");
                var delay = ex is RelayApiException api
                    ? RelayBackoff.ForApiError(api, errorAttempt++)
                    : RelayBackoff.Delay(errorAttempt++);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private void InvalidateOnce()
    {
        if (Interlocked.Exchange(ref _invalidated, 1) == 0)
            _onInvalidated(this);
    }

    private bool IsSparseEligible()
    {
        if (_time.GetUtcNow() - _lastActivityUtc < _pollPolicy.IdleAfter)
            return false;

        try
        {
            var state = _state.Current;
            if (state.PendingAcks.Count > 0)
                return false;

            // Right after a code is shown the poller must notice a join within
            // seconds. After the QR fast window an unpaired session may rest too:
            // only the pairing is waiting, not a card, and thousands of such
            // sessions must not keep the relay busy.
            if (string.IsNullOrWhiteSpace(state.PhonePublicKey) &&
                _time.GetUtcNow() - _startedUtc < _pollPolicy.QrFastWindow)
                return false;

            // A file still in In (pending or claimed) means work is in flight.
            return !_tasks.GetTasks().Any(t => t.Status is PackageStatus.Pending or PackageStatus.Claimed);
        }
        catch
        {
            return false;
        }
    }

    private void SetSparseMode(bool sparse)
    {
        if (_sparseMode == sparse)
            return;

        _sparseMode = sparse;
        _log.Info(sparse
            ? $"Relay: «{DisplayName}» — экономный режим, опрос раз в {CurrentSparseDelay().TotalSeconds:0} с."
            : $"Relay: «{DisplayName}» — обычный режим long-poll.");
        RefreshStatus();
    }

    /// <summary>
    /// Paired sessions wake a waiting user, so they get the short pause; an
    /// unpaired session only awaits the pairing itself and rests longer.
    /// </summary>
    private TimeSpan CurrentSparseDelay()
    {
        try
        {
            return string.IsNullOrWhiteSpace(_state.Current.PhonePublicKey)
                ? _pollPolicy.UnpairedSparseDelay
                : _pollPolicy.SparseDelay;
        }
        catch
        {
            return _pollPolicy.SparseDelay;
        }
    }

    private async Task WaitSparseAsync(CancellationToken ct)
    {
        // Drop a stale wake symbol so it cannot shorten this pause.
        while (_pollWake.Wait(0)) { }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(CurrentSparseDelay());
        var woke = false;
        try
        {
            await _pollWake.WaitAsync(linked.Token).ConfigureAwait(false);
            woke = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout: stay sparse and poll again.
        }

        if (woke)
        {
            _lastActivityUtc = _time.GetUtcNow();
            SetSparseMode(false);
        }
    }

    private void TouchActivity() => _lastActivityUtc = _time.GetUtcNow();

    /// <summary>
    /// The relay reported the phone's stable device hash (or a new one). The
    /// service compares it with other sessions: the same phone paired again must
    /// replace its old session instead of living next to it.
    /// </summary>
    private void NotifyDeviceKnown()
    {
        try
        {
            _onDeviceKnown?.Invoke(this);
        }
        catch (Exception ex)
        {
            _log.Warn("Relay: не удалось обработать смену устройства телефона — " + ex.Message);
        }
    }

    /// <summary>
    /// type="progress" from the phone: license report, phone-initiated release and
    /// the channel pause/resume handshake. Never throws — a broken or unknown message
    /// must not stop the poll loop, and its content is never written to the log.
    /// </summary>
    private void HandleProgressMessage(RelaySession session, RelayMessage message)
    {
        try
        {
            var state = _state.Current;
            if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
                return;
            if (message.Size > RelayCrypto.MaxPlainBytes)
            {
                _log.Warn("Relay: сообщение progress слишком большое; пропущено.");
                return;
            }

            var keys = DeriveKeys(session, state.PhonePublicKey!);
            var aad = RelayCrypto.BuildAad(
                message.V, message.Sid, message.Id, message.Type, message.From,
                message.Ts, message.Size, message.AckOf);

            byte[] plain;
            try
            {
                plain = RelayCrypto.Decrypt(keys.PhoneToBridge, message.Nonce, message.Ct, aad);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                _log.Warn("Relay: не удалось расшифровать сообщение progress; пропущено.");
                return;
            }

            var progress = RelayProgress.Parse(plain);
            if (progress is null)
                return; // непривычный progress — тихо игнорируем

            // Имя приходит внутри шифрованного payload, в том числе в отдельном
            // kind=presence после подключения/переименования. Старый Bridge просто
            // подтверждает неизвестный kind и ничего не меняет.
            NotePhoneDeviceName(progress.DeviceName);

            // The phone frees its own claim: the package goes back to the pool.
            if (string.Equals(progress.Kind, RelayProgress.ReleaseKind, StringComparison.Ordinal))
            {
                HandlePhoneRelease(progress.TaskId);
                return;
            }

            // The phone switched its active channel. Pausing only stops *new* task
            // delivery; existing claims, polling, acks and results are untouched.
            if (string.Equals(progress.Kind, RelayProgress.PauseKind, StringComparison.Ordinal))
            {
                SetPaused(true);
                return;
            }

            if (string.Equals(progress.Kind, RelayProgress.ResumeKind, StringComparison.Ordinal))
            {
                SetPaused(false);
                return;
            }

            var report = RelayLicense.Parse(plain, _time.GetUtcNow());
            if (report is null)
                return; // непривычный kind — тихо игнорируем

            _state.Update(st => st.License = report);
            _ops.Add("relay.license", $"Лицензия телефона «{DisplayName}»: {report.Tier}", ok: true);
            _log.Info($"Relay: «{DisplayName}» — статус лицензии: tier={report.Tier}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"Relay: сообщение progress пропущено ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Запоминает имя телефона из расшифрованного E2E-payload. Пустое/отсутствующее
    /// имя (старые Android) ничего не меняет; смена имени не создаёт новую сессию,
    /// а переименовывает активные задания этой сессии и следующие записи.
    /// </summary>
    private void NotePhoneDeviceName(string? raw)
    {
        var name = CleanPhoneName(raw);
        if (name is null || string.Equals(name, _phoneName, StringComparison.Ordinal))
            return;

        _phoneName = name;
        _state.Update(st => st.PhoneDisplayName = name);
        var renamed = _tasks.RenameRelayClaims(OwnerId, ClaimName);
        _log.Info($"Relay: телефон сессии {ShortSid(Sid)} сообщил имя «{name}»" +
                  (renamed > 0 ? $"; переименовано активных заданий: {renamed}." : "."));
    }

    /// <summary>Same sanitising rules as LAN claims: no control chars, trimmed, ≤64.</summary>
    private static string? CleanPhoneName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var cleaned = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
            return null;
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    /// <summary>
    /// Phone-initiated pause/resume (<c>progress kind="pause|resume"</c>). The flag is
    /// persisted in relay-state.json, so a restarted Bridge keeps a paused session
    /// paused until the phone sends <c>resume</c>. Already claimed packages are never
    /// released here: pause only affects the dispatcher's choice of phone.
    /// </summary>
    private void SetPaused(bool paused)
    {
        var wasPaused = _state.Current.Paused;
        if (wasPaused != paused)
        {
            _state.Update(st => st.Paused = paused);

            if (paused)
            {
                _ops.Add("relay.pause",
                    $"Телефон «{DisplayName}» перешёл в локальную сеть: задания через интернет приостановлены",
                    ok: true);
                _log.Info($"Relay: «{DisplayName}» поставил сессию {ShortSid(Sid)} на паузу " +
                          "(локальный канал); новые задания не отправляются.");
            }
            else
            {
                _ops.Add("relay.pause",
                    $"Телефон «{DisplayName}» вернулся в интернет-режим: задания снова отправляются",
                    ok: true);
                _log.Info($"Relay: «{DisplayName}» снял паузу сессии {ShortSid(Sid)}; " +
                          "задания снова отправляются.");
            }
        }

        // Wake the dispatcher even when resume repeats: the phone may have sent it
        // right after the session was restored from disk.
        if (!paused)
            PausedChanged?.Invoke(this);
    }

    /// <summary>
    /// Phone-initiated release (progress kind="release"): drop the claim and put the
    /// package back into the shared pool. Nothing is closed or acked as a result.
    /// Only the session that holds the claim may release it.
    /// </summary>
    private void HandlePhoneRelease(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return;

        var view = _tasks.GetTaskView(taskId);
        if (view is null ||
            view.Status != PackageStatus.Claimed ||
            view.ResultReceived ||
            !string.Equals(view.ClaimedBy, OwnerId, StringComparison.Ordinal))
            return;

        var outcome = _tasks.Release(taskId);
        if (outcome.Status != ReleaseStatus.Ok)
            return;

        _ops.Add("relay.release", $"Телефон «{DisplayName}» освободил задание {view.File}", ok: true);
        _log.Info($"Relay: «{DisplayName}» освободил задание {view.File}; оно вернулось в пул.");
    }

    private bool HandleResultMessage(RelaySession session, RelayMessage message)
    {
        using var transfer = _activity.Track("relay-receive");
        var state = _state.Current;
        if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
        {
            // Permanently malformed peer identity: acknowledge and skip instead of
            // aborting the poll forever on the same message.
            _log.Warn($"Relay: нет корректного ключа телефона для результата {ShortId(message.Id)}; пропущен.");
            _ops.Add("relay.error", "Некорректный ключ телефона", ok: false);
            return true;
        }

        if (message.Size > RelayCrypto.MaxPlainBytes)
        {
            _log.Warn("Relay: результат превышает 20 МБ и пропущен.");
            _ops.Add("relay.error", "Результат превышает 20 МБ", ok: false);
            return true;
        }

        if (message.Ct.Length > MaxCipherChars)
        {
            _log.Warn("Relay: зашифрованный результат слишком большой и пропущен.");
            _ops.Add("relay.error", "Результат превышает допустимый размер", ok: false);
            return true;
        }

        byte[] plain;
        try
        {
            var keys = DeriveKeys(session, state.PhonePublicKey!);
            var aad = RelayCrypto.BuildAad(
                message.V, message.Sid, message.Id, message.Type, message.From,
                message.Ts, message.Size, message.AckOf);
            plain = RelayCrypto.Decrypt(keys.PhoneToBridge, message.Nonce, message.Ct, aad);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            _log.Warn($"Relay: не удалось расшифровать результат {ShortId(message.Id)}; пропущен.");
            _ops.Add("relay.error", "Не удалось расшифровать результат", ok: false);
            return true;
        }

        RelayResultPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<RelayResultPayload>(plain, JsonDefaults.Api);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            _log.Warn($"Relay: результат {ShortId(message.Id)} не является JSON; пропущен.");
            _ops.Add("relay.error", "Некорректный результат из интернета", ok: false);
            return true;
        }

        if (payload is null)
            return true;

        // Имя задаётся на телефоне («Имя этого сканера») и лежит внутри E2E-
        // конверта; наружу, в поля relay, оно не попадает.
        NotePhoneDeviceName(payload.DeviceName);

        // «Информация о товаре» переиспользует type=result и различается по kind.
        if (string.Equals(payload.Kind, RelayLookupKinds.Request, StringComparison.OrdinalIgnoreCase))
            return HandleLookupRequest(payload.Requests);

        byte[] data;
        try
        {
            data = DecodePayload(payload);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            _log.Warn($"Relay: результат {ShortId(message.Id)} содержит некорректный base64; пропущен.");
            _ops.Add("relay.error", "Некорректный файл в результате", ok: false);
            return true;
        }

        if (data.Length > RelayCrypto.MaxPlainBytes)
        {
            _log.Warn($"Relay: результат {ShortId(message.Id)} больше 20 МБ; пропущен.");
            _ops.Add("relay.error", "Результат больше 20 МБ", ok: false);
            return true;
        }

        if (payload.Size is { } expectedSize && expectedSize != data.LongLength)
        {
            _log.Warn($"Relay: размер результата {ShortId(message.Id)} не совпал; пропущен.");
            _ops.Add("relay.error", "Размер результата не совпал", ok: false);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(payload.Sha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            if (!string.Equals(actual, payload.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _log.Warn($"Relay: SHA-256 результата {ShortId(message.Id)} не совпал; пропущен.");
                _ops.Add("relay.error", "Контрольная сумма результата не совпала", ok: false);
                return true;
            }
        }

        var requested = payload.Name ?? payload.FileName ?? payload.TaskName ?? "result.json";
        var safeName = FileNames.SanitizeUploadName(requested);
        if (safeName.Length == 0)
            safeName = "result.json";

        string savedName;
        string? savedPath;
        if (!string.IsNullOrWhiteSpace(payload.TaskId) || !string.IsNullOrWhiteSpace(payload.TaskName))
        {
            var outcome = _tasks.SaveResult(
                payload.TaskId, payload.TaskName, data, safeName, payload.ContentType,
                OwnerId, DisplayName, payload.RequestId);
            if (outcome.Status == ResultStatus.Error)
            {
                _log.Warn("Relay: не удалось сохранить результат (файл занят); повторю позже.");
                return false;
            }

            if (outcome.Status == ResultStatus.Ok && outcome.Saved is { } saved)
            {
                savedName = saved.Name;
                savedPath = saved.FullPath;
                // The relay result is final: finish the local package too (move
                // to Processed or delete, according to the user's setting).
                var ack = _tasks.Ack(saved.TaskId);
                if (ack.Status is not (AckStatus.Ok or AckStatus.AlreadyDone))
                    _log.Warn($"Relay: результат сохранён, но локальный ack не удался ({ack.Status}).");
            }
            else
            {
                // Unknown task or already done: never lose the file, keep it in Out.
                var upload = _tasks.SaveUpload(safeName, data);
                savedName = upload.Name;
                savedPath = upload.FullPath;
            }
        }
        else
        {
            var upload = _tasks.SaveUpload(safeName, data);
            savedName = upload.Name;
            savedPath = upload.FullPath;
        }

        _state.Update(st =>
        {
            st.LastTransferAt = _time.GetUtcNow();
            st.LastTransferName = savedName;
            st.LastTransferDirection = "receive";
        });
        _ops.Add("relay.result", $"Получено из интернета «{DisplayName}»: {savedName}", ok: true, path: savedPath);
        _log.Info($"Relay: получен результат {savedName} от «{DisplayName}» ({data.Length} Б).");
        SetStatus(RelayState.Connected, ConnectedDetail());
        return true;
    }

    /// <summary>
    /// Запрос карточки из интернет-режима: кладём в общую очередь, откуда его
    /// забирает 1С. Содержимое (код/карточка) не логируется. Возвращает true,
    /// чтобы сообщение было подтверждено и не приходило повторно.
    /// </summary>
    private bool HandleLookupRequest(IReadOnlyList<RelayLookupRequestItem>? requests)
    {
        using var transfer = _activity.Track("relay-receive");
        if (_lookup is null)
        {
            _log.Warn("Relay: получен lookup_request, но очередь информации не подключена; пропущен.");
            return true;
        }

        var inputs = new List<LookupInput>();
        foreach (var item in requests ?? Array.Empty<RelayLookupRequestItem>())
        {
            if (item is null || string.IsNullOrWhiteSpace(item.RequestId) ||
                string.IsNullOrWhiteSpace(item.Code) ||
                !LookupValidation.TryNormalizeFormat(item.Format, out _))
                continue;
            inputs.Add(new LookupInput(item.RequestId, item.Code, item.Format, item.Ts));
        }

        if (inputs.Count == 0)
        {
            _log.Warn($"Relay: «{DisplayName}» прислал lookup_request без корректных запросов; пропущен.");
            return true;
        }

        // Ошибка записи пробрасывается: PollOnce повторит сообщение, а request_id
        // не даст создать дубль при повторной доставке.
        var outcome = _lookup.Append(inputs, DisplayName, OwnerId);
        _state.Update(st =>
        {
            st.LastTransferAt = _time.GetUtcNow();
            st.LastTransferName = "информация о товаре";
            st.LastTransferDirection = "receive";
        });

        // Повторная доставка тех же request_id — штатная ситуация (телефон мог
        // повторить отправку): в «Операции» не пишем, иначе при долгом простое
        // Моста журнал забивается пачками строк «запросов: 0».
        if (outcome.Accepted > 0)
        {
            _ops.Add("relay.lookup", $"запросов информации о товаре: {outcome.Accepted}", ok: true);
            _log.Info($"Relay: от «{DisplayName}» получено запросов информации: {outcome.Accepted}.");
        }
        else if (outcome.Rejected.Count > 0 || outcome.QueueFull || outcome.RateLimited)
        {
            _ops.Add("relay.lookup", $"запросы информации отклонены: {outcome.Rejected.Count}", ok: false);
            _log.Warn($"Relay: от «{DisplayName}» отклонены запросы информации: {outcome.Rejected.Count}" +
                      $" (очередь полна: {outcome.QueueFull}, лимит: {outcome.RateLimited}).");
        }

        TouchActivity();
        return true;
    }

    private RelayEnvelope CreateEnvelope(
        RelaySession session,
        string type,
        byte[] plain,
        byte[] key,
        string? ackOf)
    {
        var now = _time.GetUtcNow();
        var id = RelayCrypto.NewUlid(now);
        var ts = RelayCrypto.Timestamp(now);
        var aad = RelayCrypto.BuildAad(2, session.Sid, id, type, "bridge", ts, plain.Length, ackOf);
        var (nonce, ct) = RelayCrypto.Encrypt(key, plain, aad);
        return new RelayEnvelope(2, id, session.Sid, type, "bridge", ts, nonce, ct, plain.Length, ackOf);
    }

    private (byte[] BridgeToPhone, byte[] PhoneToBridge) DeriveKeys(RelaySession session, string peerPublicKey)
    {
        var shared = RelayCrypto.SharedSecret(session.PrivateKey, session.PublicKey, peerPublicKey);
        return RelayCrypto.DeriveSessionKeys(shared, session.Sid);
    }

    private static byte[] DecodePayload(RelayResultPayload payload)
    {
        var encoded = payload.DataBase64 ?? payload.Data;
        if (string.IsNullOrWhiteSpace(encoded))
            return Array.Empty<byte>();
        try
        {
            return Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return RelayCrypto.Base64UrlDecode(encoded);
        }
    }

    private void UpdateSessionExpiry(DateTimeOffset expires)
    {
        try
        {
            _config.Update(c =>
            {
                var stored = c.RelaySessions.FirstOrDefault(s =>
                    s is not null && string.Equals(s.Sid, _session.Sid, StringComparison.Ordinal));
                if (stored is not null)
                    stored.ExpiresAt = expires;
                _session.ExpiresAt = expires;
            });
        }
        catch { /* best effort */ }
    }

    private void RefreshStatus()
    {        if (!_config.Current.RelayEnabled)
        {
            SetStatus(RelayState.Disabled, "Выключен");
            return;
        }

        if (!IsSessionUsable(_session, out _))
        {
            var current = Status;
            SetStatus(current.State == RelayState.Error ? RelayState.Error : RelayState.Starting,
                current.State == RelayState.Error ? current.Detail : "Подключение…");
            return;
        }

        var state = _state.Current;
        var status = string.IsNullOrWhiteSpace(state.PhonePublicKey)
            ? RelayState.WaitingPhone
            : RelayState.Connected;
        var detail = status == RelayState.WaitingPhone
            ? "Подключено к relay, ожидание телефона"
            : "Подключено";
        SetStatus(status, detail);
    }

    private void SetStatus(RelayState state, string detail)
    {
        var status = BuildStatus(state, detail);
        var changed = false;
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
            try { Changed?.Invoke(this); } catch { /* subscriber */ }
        }
    }

    private string ConnectedDetail() => _state.Current.Paused ? PausedDetail : "Подключено";

    private RelayStatus BuildStatus(RelayState state, string detail)
    {
        // Честный статус: если relay давно не отвечал, «Подключено» показывать нельзя.
        // A worker that has not answered once is measured from its start, so a
        // restarted (or never connected) poller is not shown as connected either.
        var lastSuccess = LastSuccessUtc;
        if (_config.Current.RelayEnabled && state is RelayState.Connected or RelayState.WaitingPhone or RelayState.Starting)
        {
            var since = lastSuccess != default ? lastSuccess : _startedUtc;
            if (since != default)
            {
                var silent = _time.GetUtcNow() - since;
                if (silent > RelayStaleAfter)
                {
                    state = RelayState.Error;
                    detail = $"relay не отвечает {(int)silent.TotalSeconds} с";
                }
            }
        }

        var st = _state.Current;
        if (state == RelayState.Connected && st.Paused)
            detail = PausedDetail;
        var code = _session.ShortCode;
        if (!string.IsNullOrWhiteSpace(code))
            code = NormalizeCode(code);
        return new RelayStatus(
            state,
            detail,
            string.IsNullOrWhiteSpace(code) ? null : code,
            st.LastTransferAt,
            st.LastTransferName,
            st.LastTransferDirection,
            st.Queue.Count,
            _sparseMode,
            PairSasFor(_session, st.PhonePublicKey),
            st.License,
            st.Paused,
            st.PendingAcks.Count);
    }

    /// <summary>Three-char code the operator compares with the phone after join.</summary>
    private static string? PairSasFor(RelaySession? session, string? phonePublicKey)
    {
        if (session is null || string.IsNullOrWhiteSpace(session.PublicKey) ||
            string.IsNullOrWhiteSpace(phonePublicKey))
            return null;
        try
        {
            return RelayCrypto.PairSas(session.Sid, session.PublicKey, phonePublicKey);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSessionUsable(RelaySession? session, out RelaySession? usable)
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

    private static string ShortSid(string sid) =>
        sid.Length <= 8 ? sid : sid[..8] + "…";

    private static string ShortId(string id) =>
        id.Length <= 8 ? id : id[..8] + "…";

    public void Dispose()
    {
        lock (_statusGate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try { _cts?.Cancel(); } catch { /* ignore */ }
        try
        {
            if (_pollTask is not null)
                _pollTask.Wait(TimeSpan.FromSeconds(3));
        }
        catch { /* best effort */ }
        _cts?.Dispose();
        _pollGate.Dispose();
        _pollWake.Dispose();
    }
}
