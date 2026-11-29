using System.Security.Cryptography;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// Bridge side of relay v2: creates a session, sends new In/ tasks, long-polls
/// for results, decrypts them into Out/, and acknowledges delivery.
/// Only outgoing HTTPS is used; the relay never sees tokens in logs or file contents.
/// </summary>
public sealed class RelayService : IDisposable
{
    public const int MaxRelayFileBytes = 14 * 1024 * 1024;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);

    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly RelayStateStore _state;
    private readonly TransferActivity _activity;
    private readonly Func<AppConfig, IRelayClient> _clientFactory;
    private readonly RelayClientFactory? _ownedFactory;
    private readonly TimeProvider _time;
    private readonly RelayPollPolicy _pollPolicy;
    private readonly object _statusGate = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _sendSignal = new(0, 1);
    private readonly SemaphoreSlim _pollWake = new(0, 1);
    private DateTimeOffset _lastActivityUtc;
    private volatile bool _sparseMode;
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private Task? _sendTask;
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
        RelayPollPolicy? pollPolicy = null)
    {
        _config = config;
        _tasks = tasks;
        _log = log;
        _ops = ops;
        _state = new RelayStateStore(statePath);
        _time = time ?? TimeProvider.System;
        _pollPolicy = pollPolicy ?? RelayPollPolicy.Default;
        _activity = activity ?? TransferActivity.Shared;
        _lastActivityUtc = _time.GetUtcNow();

        if (clientFactory is null)
        {
            _ownedFactory = new RelayClientFactory();
            _clientFactory = _ownedFactory.Create;
        }
        else
        {
            _clientFactory = clientFactory;
        }

        _status = BuildStatus(config.Current.RelayEnabled ? RelayState.Starting : RelayState.Disabled,
            config.Current.RelayEnabled ? "Подключение…" : "Выключен");
        _tasks.Changed += OnTasksChanged;
    }

    public RelayStatus Status { get { lock (_statusGate) return _status; } }
    public RelayRuntimeState State => _state.Current;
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
        _log.Info($"Relay: запуск фоновых циклов, enabled={cfg.RelayEnabled}, url={cfg.RelayUrl}.");
        SetStatus(cfg.RelayEnabled ? RelayState.Starting : RelayState.Disabled,
            cfg.RelayEnabled ? "Подключение…" : "Выключен");

        // The loops stay alive while disabled: the user may enable relay later
        // from the UI without restarting the app.
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _pollTask = Task.Run(() => PollLoopAsync(ct), CancellationToken.None);
        _sendTask = Task.Run(() => SendLoopAsync(ct), CancellationToken.None);
        if (cfg.RelayEnabled)
            QueuePendingTasks();
    }

    public async Task<RelayStatus> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        _config.Update(c => c.RelayEnabled = enabled);
        if (!enabled)
        {
            SetStatus(RelayState.Disabled, "Выключен");
            _log.Info("Relay: интернет-режим выключен.");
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

    public async Task<RelayStatus> RegenerateSessionAsync(CancellationToken ct = default)
    {
        _config.Update(c =>
        {
            c.RelaySession = null;
            c.RelayEnabled = true;
        });
        _state.ResetForSession(null, keepQueue: true);
        SetStatus(RelayState.Starting, "Новая сессия…");
        try
        {
            await EnsureSessionAsync(force: true, ct).ConfigureAwait(false);
            QueuePendingTasks();
            Wake();
            _ops.Add("relay.session", "Интернет-режим: новый код сопряжения");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus(RelayState.Error, ex.Message);
            _log.Warn($"Relay: не удалось пересоздать сессию — {ex.Message}");
            throw;
        }

        return Status;
    }

    public string? BuildQrPayload()
    {
        var cfg = _config.Current;
        var s = cfg.RelaySession;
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

    public async Task<RelaySession> EnsureSessionAsync(bool force, CancellationToken ct = default)
    {
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = _config.Current;
            if (!force && IsUsable(cfg.RelaySession, out var session))
            {
                if (!string.Equals(_state.Current.Sid, session!.Sid, StringComparison.Ordinal))
                    _state.ResetForSession(session.Sid, keepQueue: true);
                var state = _state.Current;
                SetStatus(string.IsNullOrWhiteSpace(state.PhonePublicKey)
                        ? RelayState.WaitingPhone
                        : RelayState.Connected,
                    string.IsNullOrWhiteSpace(state.PhonePublicKey)
                        ? "Подключено к relay, ожидание телефона"
                        : "Подключено");
                return session;
            }

            var pair = RelayCrypto.CreateKeyPair();
            var client = _clientFactory(cfg);
            var deviceId = EnsureDeviceId(cfg);
            var created = await client.CreateSessionAsync(
                pair.PublicKey, RelayDefaults.ProductLabel, ct, deviceId).ConfigureAwait(false);

            var now = _time.GetUtcNow();
            session = new RelaySession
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
            };

            _config.Update(c => c.RelaySession = session);
            _state.ResetForSession(session.Sid, keepQueue: true);
            QueuePendingTasks();
            Wake();

            _ops.Add("relay.session", $"Интернет-режим: сессия {DisplayCode(session).Replace("-", "")}", ok: true);
            _log.Info($"Relay: создана сессия {ShortSid(session.Sid)}, код {DisplayCode(session)}.");
            SetStatus(RelayState.WaitingPhone, "Подключено к relay, ожидание телефона");
            return session!;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public void QueuePendingTasks(bool force = false)
    {
        var pending = _tasks.GetTasks(PackageStatus.Pending)
            .Where(v => !v.ResultReceived)
            .Select(v => v.Id)
            .ToArray();

        _state.Update(st =>
        {
            if (force)
                st.Sent.Clear();
            foreach (var id in pending)
            {
                if (!st.Queue.Contains(id, StringComparer.Ordinal) &&
                    !st.Sent.Contains(id, StringComparer.Ordinal))
                    st.Queue.Add(id);
            }
        });

        if (pending.Length > 0)
        {
            Wake();
            SignalSend();
        }
        RefreshStatus();
    }

    /// <summary>
    /// Immediately returns the poller to normal long-poll: a file appeared in In,
    /// the user pressed "Проверить сейчас", relay was enabled, or a message arrived.
    /// </summary>
    public void Wake()
    {
        _lastActivityUtc = _time.GetUtcNow();
        if (_sparseMode)
            SetSparseMode(false);
        try { _pollWake.Release(); }
        catch (SemaphoreFullException) { /* already signalled */ }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    private void TouchActivity() => _lastActivityUtc = _time.GetUtcNow();

    private bool IsSparseEligible()
    {
        if (_time.GetUtcNow() - _lastActivityUtc < _pollPolicy.IdleAfter)
            return false;

        try
        {
            var state = _state.Current;
            if (state.Queue.Count > 0 || state.PendingAcks.Count > 0)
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
            ? $"Relay: экономный режим — опрос раз в {_pollPolicy.SparseDelay.TotalSeconds:0} с."
            : "Relay: обычный режим long-poll.");
        RefreshStatus();
    }

    private async Task WaitSparseAsync(CancellationToken ct)
    {
        // Drop a stale wake symbol so it cannot shorten this pause.
        while (_pollWake.Wait(0)) { }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_pollPolicy.SparseDelay);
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

    public async Task<bool> PollOnceAsync(CancellationToken ct)
    {
        await _pollGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = _config.Current;
            if (!cfg.RelayEnabled || !IsUsable(cfg.RelaySession, out var session))
                return false;

            var state = _state.Current;
            var client = _clientFactory(cfg);
            var result = await client.GetMessagesAsync(
                session!.Sid, session.Token, state.After, 25, ct).ConfigureAwait(false);

            if (result.Lost)
            {
                _log.Warn("Relay: часть сообщений потеряна по TTL; курсор сброшен.");
                _state.Update(st => st.After = null);
                return false;
            }

            if (result.NoContent)
            {
                var gotPeer = false;
                if (!string.IsNullOrWhiteSpace(result.PeerPublicKey) &&
                    !string.Equals(state.PhonePublicKey, result.PeerPublicKey, StringComparison.Ordinal))
                {
                    _state.Update(st => st.PhonePublicKey = result.PeerPublicKey);
                    gotPeer = true;
                    TouchActivity();
                    SignalSend();
                    _ops.Add("relay.join", "Интернет-режим: телефон подключён");
                    _log.Info("Relay: телефон подключён к сессии.");
                }

                await FlushAcksAsync(ct).ConfigureAwait(false);
                if (gotPeer)
                    SetStatus(RelayState.Connected, "Подключено");
                else
                    RefreshStatus();
                return gotPeer;
            }

            var peerChanged = false;
            if (!string.IsNullOrWhiteSpace(result.PeerPublicKey) &&
                !string.Equals(state.PhonePublicKey, result.PeerPublicKey, StringComparison.Ordinal))
            {
                _state.Update(st => st.PhonePublicKey = result.PeerPublicKey);
                peerChanged = true;
                SignalSend();
                _ops.Add("relay.join", "Интернет-режим: телефон подключён");
                _log.Info("Relay: телефон подключён к сессии.");
                state = _state.Current;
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
                    var handled = HandleResultMessage(session, message);
                    if (!handled)
                        throw new IOException("Не удалось сохранить результат из relay; повторю запрос.");

                    _state.Update(st =>
                    {
                        if (!st.Processed.Contains(message.Id, StringComparer.Ordinal))
                            st.Processed.Add(message.Id);
                        if (!st.PendingAcks.Contains(message.Id, StringComparer.Ordinal))
                            st.PendingAcks.Add(message.Id);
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

            if (result.ExpiresAt is { } expires && expires != session.ExpiresAt)
            {
                _config.Update(c =>
                {
                    if (c.RelaySession is { } s && string.Equals(s.Sid, session.Sid, StringComparison.Ordinal))
                        s.ExpiresAt = expires;
                });
            }

            await FlushAcksAsync(ct).ConfigureAwait(false);
            if (peerChanged)
                SetStatus(RelayState.Connected, "Подключено");
            else
                RefreshStatus();

            if (processedAny || peerChanged || result.Messages.Count > 0)
                TouchActivity();
            return processedAny || peerChanged || result.Messages.Count > 0;
        }
        finally
        {
            _pollGate.Release();
        }
    }

    public async Task<bool> SendNextTaskAsync(CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transfer = _activity.Track("relay-send");
            var cfg = _config.Current;
            if (!cfg.RelayEnabled || !IsUsable(cfg.RelaySession, out var session))
                return false;

            var state = _state.Current;
            if (state.Queue.Count == 0)
                return false;
            if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
                return false;

            var taskId = state.Queue[0];
            var task = _tasks.GetTaskView(taskId);
            if (task is null || task.Status != PackageStatus.Pending || task.ResultReceived)
            {
                RemoveFromQueue(taskId);
                return true;
            }

            var path = Path.Combine(_tasks.InDir, task.File);
            if (!string.Equals(Path.GetFileName(path), task.File, StringComparison.Ordinal) || !File.Exists(path))
            {
                RemoveFromQueue(taskId);
                _log.Warn($"Relay: файл задания исчез, пропущен: {task.File}.");
                return true;
            }

            var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (data.Length > MaxRelayFileBytes)
            {
                RemoveFromQueue(taskId);
                _ops.Add("relay.skip", $"Файл больше {MaxRelayFileBytes / (1024 * 1024)} МБ: {task.File}", ok: false);
                _log.Warn($"Relay: файл {task.File} больше лимита и не отправлен.");
                return true;
            }

            var keys = DeriveKeys(session!, state.PhonePublicKey!);
            var payload = new RelayTaskPayload
            {
                TaskId = task.Id,
                TaskName = task.File,
                Name = task.File,
                ContentType = FileNames.ContentTypeFor(task.File),
                Size = data.LongLength,
                Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                DataBase64 = Convert.ToBase64String(data),
            };
            var plain = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api);

            try
            {
                var envelope = CreateEnvelope(session!, "task", plain, keys.BridgeToPhone, ackOf: null);
                var client = _clientFactory(cfg);
                await client.PostMessageAsync(session!.Sid, session.Token, envelope, ct).ConfigureAwait(false);

                _state.Update(st =>
                {
                    st.Queue.RemoveAll(id => string.Equals(id, taskId, StringComparison.Ordinal));
                    if (!st.Sent.Contains(taskId, StringComparer.Ordinal))
                        st.Sent.Add(taskId);
                    st.LastTransferAt = _time.GetUtcNow();
                    st.LastTransferName = task.File;
                    st.LastTransferDirection = "send";
                });
                _ops.Add("relay.task", $"Отправлено в интернет: {task.File}", ok: true);
                _log.Info($"Relay: отправлено задание {task.File} ({data.Length} Б).");
                TouchActivity();
                SetStatus(RelayState.Connected, "Подключено");
                return true;
            }
            catch (RelayApiException ex) when (ex.Status is 400 or 409 or 413 or 415 or 422)
            {
                RemoveFromQueue(taskId);
                _ops.Add("relay.skip", $"Relay отклонил {task.File}: {ex.Code}", ok: false);
                _log.Warn($"Relay: задание {task.File} отклонено ({ex.Status} {ex.Code}), пропущено.");
                return true;
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task FlushAcksAsync(CancellationToken ct)
    {
        var cfg = _config.Current;
        if (!IsUsable(cfg.RelaySession, out var session))
            return;
        var state = _state.Current;
        if (state.PendingAcks.Count == 0 || !RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
            return;

        var keys = DeriveKeys(session!, state.PhonePublicKey!);
        foreach (var ackOf in state.PendingAcks.ToArray())
        {
            var envelope = CreateEnvelope(session!, "ack", Array.Empty<byte>(), keys.BridgeToPhone, ackOf);
            var client = _clientFactory(cfg);
            try
            {
                await client.PostMessageAsync(session!.Sid, session.Token, envelope, ct).ConfigureAwait(false);
                _state.Update(st => st.PendingAcks.RemoveAll(id => string.Equals(id, ackOf, StringComparison.Ordinal)));
            }
            catch (RelayApiException ex) when (ex.Status is 404 or 410)
            {
                _state.Update(st => st.PendingAcks.RemoveAll(id => string.Equals(id, ackOf, StringComparison.Ordinal)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn($"Relay: ack не отправлен ({ex.Message}); повторю позже.");
                break;
            }
        }
    }

    private bool HandleResultMessage(RelaySession session, RelayMessage message)
    {
        using var transfer = _activity.Track("relay-receive");
        var state = _state.Current;
        if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
            return false;

        if (message.Size > RelayCrypto.MaxPlainBytes)
        {
            _log.Warn("Relay: результат превышает 20 МБ и пропущен.");
            _ops.Add("relay.error", "Результат превышает 20 МБ", ok: false);
            return true;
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
        catch (CryptographicException)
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
        catch (JsonException)
        {
            _log.Warn($"Relay: результат {ShortId(message.Id)} не является JSON; пропущен.");
            _ops.Add("relay.error", "Некорректный результат из интернета", ok: false);
            return true;
        }

        if (payload is null)
            return true;

        byte[] data;
        try
        {
            data = DecodePayload(payload);
        }
        catch (FormatException)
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
                payload.TaskId, payload.TaskName, data, safeName, payload.ContentType, "relay", "Интернет");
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
        _ops.Add("relay.result", $"Получено из интернета: {savedName}", ok: true, path: savedPath);
        _log.Info($"Relay: получен результат {savedName} ({data.Length} Б).");
        SetStatus(RelayState.Connected, "Подключено");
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

    private string EnsureDeviceId(AppConfig cfg)
    {
        if (RelayCrypto.TryDecodeSecret(cfg.RelayDeviceSecret, out _))
            return RelayCrypto.DeviceId(cfg.RelayDeviceSecret);

        var secret = RelayCrypto.CreateDeviceSecret();
        _config.Update(c => c.RelayDeviceSecret = secret);
        return RelayCrypto.DeviceId(secret);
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

    private void RemoveFromQueue(string taskId)
    {
        _state.Update(st => st.Queue.RemoveAll(id => string.Equals(id, taskId, StringComparison.Ordinal)));
    }

    private void OnTasksChanged(PackageChange change)
    {
        if (_disposed)
            return;
        if (change.AddedPending.Count > 0 || change.Changed)
            QueuePendingTasks();
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        _log.Info("Relay: цикл long-poll запущен.");
        var errorAttempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _config.Current;
                if (!cfg.RelayEnabled)
                {
                    SetStatus(RelayState.Disabled, "Выключен");
                    await Task.Delay(IdleDelay, ct).ConfigureAwait(false);
                    continue;
                }

                if (!IsUsable(cfg.RelaySession, out _))
                {
                    try
                    {
                        await EnsureSessionAsync(force: false, ct).ConfigureAwait(false);
                        errorAttempt = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        SetStatus(RelayState.Error, ex.Message);
                        await Task.Delay(RelayBackoff.Delay(errorAttempt++), ct).ConfigureAwait(false);
                    }
                    continue;
                }

                var polled = await PollOnceAsync(ct).ConfigureAwait(false);
                errorAttempt = 0;
                if (polled)
                {
                    // Any incoming message returns us to the normal continuous long-poll.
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
                InvalidateSession(ex);
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SetStatus(RelayState.Error, ex.Message);
                _log.Warn($"Relay: ошибка long-poll — {ex.Message}");
                var delay = ex is RelayApiException api
                    ? RelayBackoff.ForApiError(api, errorAttempt++)
                    : RelayBackoff.Delay(errorAttempt++);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        var errorAttempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _config.Current;
                if (!cfg.RelayEnabled || !IsUsable(cfg.RelaySession, out _))
                {
                    await Task.Delay(IdleDelay, ct).ConfigureAwait(false);
                    continue;
                }

                var state = _state.Current;
                if (state.Queue.Count == 0)
                {
                    await _sendSignal.WaitAsync(IdleDelay, ct).ConfigureAwait(false);
                    continue;
                }

                if (!RelayCrypto.TryDecodePublicKey(state.PhonePublicKey, out _))
                {
                    SetStatus(RelayState.WaitingPhone, "Подключено к relay, ожидание телефона");
                    await Task.Delay(IdleDelay, ct).ConfigureAwait(false);
                    continue;
                }

                var sent = await SendNextTaskAsync(ct).ConfigureAwait(false);
                errorAttempt = 0;
                if (!sent)
                    await Task.Delay(IdleDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (RelayApiException ex) when (ex.Status is 401 or 404 or 410)
            {
                InvalidateSession(ex);
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SetStatus(RelayState.Error, ex.Message);
                _log.Warn($"Relay: ошибка отправки — {ex.Message}");
                var delay = ex is RelayApiException api
                    ? RelayBackoff.ForApiError(api, errorAttempt++)
                    : RelayBackoff.Delay(errorAttempt++);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private void InvalidateSession(RelayApiException ex)
    {
        _config.Update(c => c.RelaySession = null);
        _state.ResetForSession(null, keepQueue: true);
        SetStatus(RelayState.Error, $"Сессия недействительна ({ex.Status}); создаю новую");
        _log.Warn($"Relay: сессия недействительна ({ex.Status} {ex.Code}); будет создана новая.");
        _ops.Add("relay.error", "Сессия relay истекла или отозвана", ok: false);
    }

    private void SignalSend()
    {
        try
        {
            if (_sendSignal.CurrentCount == 0)
                _sendSignal.Release();
        }
        catch (SemaphoreFullException) { /* already signalled */ }
    }

    private void RefreshStatus()
    {
        var cfg = _config.Current;
        if (!cfg.RelayEnabled)
        {
            SetStatus(RelayState.Disabled, "Выключен");
            return;
        }

        if (!IsUsable(cfg.RelaySession, out _))
        {
            var current = Status;
            if (current.State == RelayState.Error)
                SetStatus(RelayState.Error, current.Detail);
            else
                SetStatus(RelayState.Starting, "Подключение…");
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
        var cfg = _config.Current;
        var st = _state.Current;
        var code = cfg.RelaySession?.ShortCode;
        if (!string.IsNullOrWhiteSpace(code))
            code = NormalizeCode(code);

        var status = new RelayStatus(
            state,
            detail,
            string.IsNullOrWhiteSpace(code) ? null : code,
            st.LastTransferAt,
            st.LastTransferName,
            st.LastTransferDirection,
            st.Queue.Count,
            _sparseMode);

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
                _status.Sparse != status.Sparse)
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

    private RelayStatus BuildStatus(RelayState state, string detail)
    {
        var cfg = _config.Current;
        var st = _state.Current;
        var code = cfg.RelaySession?.ShortCode;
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
            _sparseMode);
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

    private static string ShortId(string id) =>
        id.Length <= 8 ? id : id[..8] + "…";

    private static string SafeFingerprint(string publicKey)
    {
        try { return RelayCrypto.Fingerprint(publicKey); } catch { return ""; }
    }

    public void Dispose()
    {
        lock (_statusGate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _tasks.Changed -= OnTasksChanged;
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try
        {
            var loops = new[] { _pollTask, _sendTask }.OfType<Task>().ToArray();
            if (loops.Length > 0)
                Task.WaitAll(loops, TimeSpan.FromSeconds(3));
        }
        catch { /* best effort */ }
        _cts?.Dispose();
        _sessionGate.Dispose();
        _pollGate.Dispose();
        _sendGate.Dispose();
        _sendSignal.Dispose();
        _pollWake.Dispose();
        _ownedFactory?.Dispose();
    }
}
