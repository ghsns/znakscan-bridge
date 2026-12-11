using System.Text.Json;

namespace ZnakScanBridge.Core;

public enum UpdateStatus
{
    Idle,
    Checking,
    Available,
    Downloading,
    Ready,
    Applying,
    Failed,
}

/// <summary>Snapshot for the UI: status, version text, human detail and pending file.</summary>
public sealed record UpdateState(UpdateStatus Status, string? Version, string? Detail, string? FilePath)
{
    public static readonly UpdateState Idle = new(UpdateStatus.Idle, null, null, null);

    public bool HasPending => Status is UpdateStatus.Ready;
}

public enum UpdateApplyStatus
{
    NotReady,
    Deferred,
    Ok,
    Failed,
}

public sealed record UpdateApplyResult(UpdateApplyStatus Status, string? Version, string Message);

public sealed class UpdateServiceOptions
{
    public string CurrentVersion { get; init; } = "0.0.0";
    public string ManifestUrl { get; init; } = UpdateDefaults.ManifestUrl;
    public string DownloadDirectory { get; init; } = UpdateDefaults.DefaultDownloadDirectory;
    public string? TargetExePath { get; init; }
    public TimeSpan CheckInterval { get; init; } = UpdateDefaults.CheckInterval;
    public TimeSpan DownloadTimeout { get; init; } = UpdateDefaults.DownloadTimeout;
    public TimeSpan WaitForIdleBeforeDownload { get; init; } = UpdateDefaults.WaitForIdleBeforeDownload;
    public TimeSpan WaitForIdleOnExit { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Extra quiet time after the phone exchange goes idle before the update is
    /// installed automatically. Zero disables the automatic install.
    /// </summary>
    public TimeSpan IdleApplyDelay { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>True when no phone exchange is running; null disables auto-install.</summary>
    public Func<bool>? IsIdle { get; init; }
    /// <summary>
    /// Optional pre-flight: returns true when the downloaded exe actually starts
    /// (<c>--health</c>). A false result postpones the swap, so a broken or
    /// blocked update never replaces the working exe.
    /// </summary>
    public Func<string, bool>? VerifyRunnable { get; init; }
    /// <summary>How often the idle predicate is polled (tests use a few milliseconds).</summary>
    public TimeSpan IdleCheckInterval { get; init; } = TimeSpan.FromSeconds(20);
    public bool Enabled { get; init; } = true;
    public IUpdateFeed? Feed { get; init; }
    public TransferActivity? Activity { get; init; }
    public BridgeLog? Log { get; init; }
    /// <summary>Ed25519 public key (raw 32 bytes hex). Defaults to the embedded release key.</summary>
    public string UpdatePublicKeyHex { get; init; } = UpdateDefaults.SigningPublicKeyHex;
}

/// <summary>
/// Background self-update: checks the published version on start and every 6 hours,
/// downloads the new exe into %LOCALAPPDATA%\ZnakScanBridge\update, verifies SHA-256
/// and keeps it pending. The exe is replaced only on exit (and only when no transfer
/// is running), so a running bridge is never interrupted.
/// Logs contain versions, sizes and result codes — never file contents.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly UpdateServiceOptions _options;
    private readonly BridgeVersion _current;
    private readonly TransferActivity _activity;
    private readonly IUpdateFeed _feed;
    private readonly bool _ownsFeed;
    private readonly BridgeLog? _log;
    private readonly object _gate = new();

    private UpdateState _state = UpdateState.Idle;
    private UpdateManifest? _pendingManifest;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Timer? _idleTimer;
    private DateTime _idleSinceUtc;
    private bool _idleRequested;
    private bool _started;
    private bool _applying;
    private bool _disposed;

    public UpdateService(UpdateServiceOptions options)
    {
        _options = options;
        _current = BridgeVersion.TryParse(options.CurrentVersion, out var parsed) ? parsed : new BridgeVersion(0, 0, 0);
        _activity = options.Activity ?? TransferActivity.Shared;
        _log = options.Log;
        if (options.Feed is not null)
        {
            _feed = options.Feed;
        }
        else
        {
            _ownsFeed = true;
            _feed = new HttpUpdateFeed(options.ManifestUrl, downloadTimeout: options.DownloadTimeout);
        }
    }

    public event Action? StateChanged;

    /// <summary>
    /// Raised once per downloaded update when the bridge has been idle long enough:
    /// the exe may be swapped and the app restarted. Raised on a timer thread;
    /// the UI must marshal to its own thread.
    /// </summary>
    public event Action<UpdateState>? IdleApplyReady;

    public UpdateState State
    {
        get { lock (_gate) return _state; }
    }

    public BridgeVersion CurrentVersion => _current;
    public bool HasPendingUpdate => State.HasPending;

    /// <summary>Restores a previously downloaded update, cleans "*.exe.old" and starts the loop.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
                return;
            _started = true;
        }

        // A downloaded update is shown even when automatic checks are disabled.
        CleanupBackup();
        RestorePending();

        if (_options.IsIdle is not null && _options.IdleApplyDelay > TimeSpan.Zero)
        {
            var period = _options.IdleCheckInterval > TimeSpan.Zero
                ? _options.IdleCheckInterval
                : TimeSpan.FromSeconds(20);
            _idleTimer = new Timer(_ => CheckIdleApply(), null, period, period);
        }

        if (!_options.Enabled)
            return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => LoopAsync(ct), CancellationToken.None);
    }

    /// <summary>
    /// Re-arms the idle check after the main window went back to the tray, so an
    /// update that was skipped while the user was looking at the window is applied
    /// later instead of waiting for the next exit.
    /// </summary>
    public void ArmIdleApply()
    {
        _idleRequested = false;
        _idleSinceUtc = default;
    }

    private void CheckIdleApply()
    {
        if (_disposed)
            return;

        UpdateState state;
        lock (_gate)
            state = _state;

        var ready = state.Status == UpdateStatus.Ready && !string.IsNullOrWhiteSpace(state.FilePath);
        var idle = false;
        if (ready && _options.IsIdle is { } isIdle)
        {
            try { idle = isIdle(); } catch { idle = false; }
        }

        if (!idle)
        {
            _idleSinceUtc = default;
            return;
        }

        if (_idleSinceUtc == default)
        {
            _idleSinceUtc = DateTime.UtcNow;
            return;
        }

        if (_idleRequested || DateTime.UtcNow - _idleSinceUtc < _options.IdleApplyDelay)
            return;

        var handler = IdleApplyReady;
        if (handler is null)
            return; // headless mode: nothing to restart, the exit path still applies it

        _idleRequested = true;
        _log?.Info($"Обновления: {state.Version} готово, обмен с телефонами не идёт " +
                   $"{_options.IdleApplyDelay.TotalMinutes:0.#} мин — устанавливаю без ожидания закрытия.");
        try
        {
            handler(state);
        }
        catch (Exception ex)
        {
            _log?.Warn("Обновления: автоматическая установка при простое не запустилась: " + ex.Message);
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // First check right after start (in the background, UI is already up).
        await SafeCheckAsync(ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.CheckInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            await SafeCheckAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task SafeCheckAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return;
        try
        {
            await CheckNowAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            Fail($"не удалось проверить обновления: {ex.Message}");
        }
    }

    public async Task<UpdateState> CheckNowAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_disposed)
                return _state;
            if (_state.Status is UpdateStatus.Ready or UpdateStatus.Downloading or UpdateStatus.Applying)
                return _state;
        }

        if (!_options.Enabled)
            return State;

        SetState(new UpdateState(UpdateStatus.Checking, null, "Проверка обновлений…", null));
        _log?.Info($"Обновления: проверка (текущая версия {_current}).");

        UpdateManifest? manifest;
        try
        {
            manifest = UpdateManifest.TryParse(await _feed.GetManifestAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail($"не удалось проверить обновления: {ex.Message}");
        }

        if (manifest is null)
            return Fail("некорректный ответ сервера обновлений");

        // Unsigned/legacy manifests and manifests signed with a foreign key are not
        // trusted, even before the version is compared and nothing is downloaded.
        if (!UpdateVerifier.VerifyManifest(manifest, _options.UpdatePublicKeyHex))
        {
            _log?.Warn($"Обновления: манифест версии {manifest.Version} без действительной подписи отклонён.");
            return Fail("манифест обновления не подписан или подпись недействительна");
        }

        if (!manifest.Version.IsNewerThan(_current))
        {
            _log?.Info($"Обновления: {manifest.Version} — новее нет, обновление не нужно.");
            return SetState(new UpdateState(UpdateStatus.Idle, manifest.Version.ToString(), "Актуальная версия", null));
        }

        _log?.Info($"Обновления: доступна версия {manifest.Version} (текущая {_current}).");
        SetState(new UpdateState(UpdateStatus.Available, manifest.Version.ToString(),
            $"Доступно обновление {manifest.Version}", null));

        // Never compete with a transfer on the wire: wait for a quiet moment first.
        await WaitForIdleAsync(_options.WaitForIdleBeforeDownload, ct).ConfigureAwait(false);

        var target = Path.Combine(_options.DownloadDirectory, $"ZnakScanBridge-{manifest.Version}.exe");
        var temp = target + ".part";
        try
        {
            Directory.CreateDirectory(_options.DownloadDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"нет доступа к папке обновлений: {ex.Message}");
        }

        SetState(new UpdateState(UpdateStatus.Downloading, manifest.Version.ToString(),
            $"Загружается обновление {manifest.Version}…", null));
        _log?.Info($"Обновления: скачиваю {manifest.Version}.");

        try
        {
            await _feed.DownloadToAsync(manifest.Url, temp, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(temp);
            SetState(UpdateState.Idle);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            return Fail($"не удалось скачать обновление {manifest.Version}: {ex.Message}");
        }

        if (!UpdateVerifier.Matches(temp, manifest.Sha256))
        {
            TryDelete(temp);
            _log?.Warn($"Обновления: SHA-256 файла {manifest.Version} не совпал — файл удалён, установка отменена.");
            return Fail($"контрольная сумма {manifest.Version} не совпала");
        }

        long size;
        try
        {
            if (File.Exists(target))
                File.Delete(target);
            File.Move(temp, target);
            size = new FileInfo(target).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            return Fail($"не удалось сохранить скачанный файл: {ex.Message}");
        }

        if (size <= 0)
        {
            TryDelete(target);
            return Fail("скачанный файл пуст");
        }

        WritePending(new PendingUpdate(manifest.Version.ToString(), target, manifest.Sha256,
            manifest.Url, manifest.Signature));
        lock (_gate)
            _pendingManifest = manifest;

        _log?.Info($"Обновления: {manifest.Version} скачано ({Mb(size)}), SHA-256 совпал, " +
                   "подпись манифеста проверена.");

        return SetState(new UpdateState(UpdateStatus.Ready, manifest.Version.ToString(),
            $"Доступно обновление {manifest.Version} — установится автоматически, когда не идёт обмен (или при закрытии)", target));
    }

    /// <summary>
    /// Applies the pending update. Called on exit: waits for the running transfer (if any)
    /// and never swaps the exe while data is moving.
    /// </summary>
    public UpdateApplyResult TryApplyOnExit(TimeSpan? waitForIdle = null)
    {
        UpdateState state;
        lock (_gate)
        {
            state = _state;
            if (_applying)
                return new UpdateApplyResult(UpdateApplyStatus.Deferred, state.Version, "Установка уже выполняется.");
        }

        if (state.Status != UpdateStatus.Ready || string.IsNullOrWhiteSpace(state.FilePath))
            return new UpdateApplyResult(UpdateApplyStatus.NotReady, state.Version, "Обновление не скачано.");

        if (string.IsNullOrWhiteSpace(_options.TargetExePath))
            return new UpdateApplyResult(UpdateApplyStatus.NotReady, state.Version, "Неизвестен путь к exe.");

        var wait = waitForIdle ?? _options.WaitForIdleOnExit;
        if (_activity.IsActive && !_activity.WaitForIdle(wait))
        {
            _log?.Warn("Обновления: идёт передача — установка отложена до следующего выхода.");
            return new UpdateApplyResult(UpdateApplyStatus.Deferred, state.Version,
                "Идёт передача файла, обновление отложено.");
        }

        if (_activity.IsActive)
            return new UpdateApplyResult(UpdateApplyStatus.Deferred, state.Version, "Идёт передача файла, обновление отложено.");

        // Re-check the signed manifest and the downloaded bytes immediately before
        // touching the running exe: the pending marker/file may have been altered
        // after the download (another local process, interrupted write, malware).
        if (!TryVerifyPendingForApply(state, out var problem))
        {
            _log?.Warn($"Обновления: {state.Version} не установлено — {problem}.");
            DeletePending();
            DeleteDownloaded(state.FilePath);
            SetState(new UpdateState(UpdateStatus.Failed, state.Version,
                "Обновление отклонено: " + problem, null));
            return new UpdateApplyResult(UpdateApplyStatus.Failed, state.Version,
                "Обновление отклонено: " + problem);
        }

        // Pre-flight: the downloaded exe must actually start before it replaces
        // the working one. A blocked binary (AV, broken build, missing runtime)
        // stays in the update folder and is retried, never installed blindly.
        if (_options.VerifyRunnable is { } verifyRunnable)
        {
            bool canRun;
            try { canRun = verifyRunnable(state.FilePath); }
            catch (Exception ex)
            {
                _log?.Warn("Обновления: проверка запуска упала — " + ex.Message);
                canRun = false;
            }

            if (!canRun)
            {
                _log?.Warn($"Обновления: {state.Version} не запускается (--health) — установка отложена.");
                return new UpdateApplyResult(UpdateApplyStatus.Deferred, state.Version,
                    "Скачанный exe не запускается, обновление отложено.");
            }
        }

        lock (_gate)
        {
            if (_applying)
                return new UpdateApplyResult(UpdateApplyStatus.Deferred, state.Version, "Установка уже выполняется.");
            _applying = true;
        }

        SetState(new UpdateState(UpdateStatus.Applying, state.Version, $"Устанавливаю {state.Version}…", state.FilePath));
        _log?.Info($"Обновления: применяю {state.Version} при выходе.");

        var result = UpdateInstaller.Apply(_options.TargetExePath, state.FilePath);
        if (!result.Ok)
        {
            _log?.Warn($"Обновления: {state.Version} не установлено — {result.Message}; попробую при следующем выходе.");
            SetState(new UpdateState(UpdateStatus.Ready, state.Version,
                "Обновление не установлено: " + result.Message, state.FilePath));
            return new UpdateApplyResult(UpdateApplyStatus.Failed, state.Version, result.Message);
        }

        DeletePending();
        _log?.Info($"Обновления: {state.Version} установлено, прежний exe сохранён как {UpdateDefaults.BackupSuffix}.");
        SetState(new UpdateState(UpdateStatus.Idle, state.Version, $"Обновление {state.Version} установлено", null));
        return new UpdateApplyResult(UpdateApplyStatus.Ok, state.Version, result.Message);
    }

    private async Task WaitForIdleAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (!_activity.IsActive)
            return;

        var deadline = DateTime.UtcNow + timeout;
        while (_activity.IsActive && DateTime.UtcNow < deadline)
        {
            try
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private UpdateState Fail(string detail)
    {
        _log?.Warn($"Обновления: {detail}.");
        return SetState(new UpdateState(UpdateStatus.Failed, null, detail, null));
    }

    private UpdateState SetState(UpdateState state)
    {
        bool changed;
        lock (_gate)
        {
            changed = _state != state;
            _state = state;
        }

        if (state.Status != UpdateStatus.Ready)
        {
            // A new cycle (applied/failed/checking) must be able to fire again.
            _idleRequested = false;
            _idleSinceUtc = default;
        }

        if (changed)
        {
            try { StateChanged?.Invoke(); } catch { /* UI subscriber */ }
        }
        return state;
    }

    private void CleanupBackup()
    {
        if (string.IsNullOrWhiteSpace(_options.TargetExePath))
            return;
        var message = UpdateInstaller.CleanupBackup(_options.TargetExePath);
        if (!string.IsNullOrWhiteSpace(message))
            _log?.Info(message);
    }

    private void RestorePending()
    {
        try
        {
            var marker = PendingPath;
            if (!File.Exists(marker))
                return;

            if (!TryReadVerifiedPending(out var pending, out var manifest, out var problem))
            {
                _log?.Warn($"Обновления: сохранённое обновление отклонено — {problem}.");
                TryDelete(marker);
                return;
            }

            if (!manifest.Version.IsNewerThan(_current))
            {
                TryDelete(marker);
                return;
            }

            lock (_gate)
                _pendingManifest = manifest;

            _log?.Info($"Обновления: найдено подписанное обновление {manifest.Version}, ждёт закрытия.");
            SetState(new UpdateState(UpdateStatus.Ready, manifest.Version.ToString(),
                $"Доступно обновление {manifest.Version} — установится автоматически, когда не идёт обмен (или при закрытии)", pending.File));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            TryDelete(PendingPath);
        }
    }

    /// <summary>
    /// Reads pending.json and trusts it only when the record carries a URL, hash and
    /// signature that verify with the embedded key, and the downloaded file still
    /// matches that hash. Used on start and again right before the exe swap.
    /// </summary>
    private bool TryReadVerifiedPending(
        out PendingUpdate pending,
        out UpdateManifest manifest,
        out string problem)
    {
        pending = null!;
        manifest = null!;
        problem = "";

        var marker = PendingPath;
        if (!File.Exists(marker))
        {
            problem = "нет отметки об обновлении";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<PendingUpdate>(
                File.ReadAllText(marker), JsonDefaults.Config);
            if (parsed is null ||
                !BridgeVersion.TryParse(parsed.Version, out var version) ||
                string.IsNullOrWhiteSpace(parsed.File))
            {
                problem = "некорректная отметка об обновлении";
                return false;
            }

            var created = UpdateManifest.TryCreate(
                version, parsed.Url, parsed.Sha256, parsed.Signature);
            if (created is null)
            {
                problem = "в отметке нет URL, SHA-256 или подписи";
                return false;
            }

            if (!UpdateVerifier.VerifyManifest(created, _options.UpdatePublicKeyHex))
            {
                problem = "подпись манифеста недействительна";
                return false;
            }

            if (!File.Exists(parsed.File))
            {
                problem = "скачанный файл не найден";
                return false;
            }

            if (!UpdateVerifier.Matches(parsed.File, created.Sha256))
            {
                problem = "контрольная сумма скачанного файла не совпала";
                return false;
            }

            pending = parsed;
            manifest = created;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            problem = "не удалось прочитать отметку об обновлении";
            return false;
        }
    }

    private bool TryVerifyPendingForApply(UpdateState state, out string problem)
    {
        problem = "";

        UpdateManifest? manifest;
        lock (_gate)
            manifest = _pendingManifest;

        if (manifest is null)
        {
            if (!TryReadVerifiedPending(out _, out var loaded, out problem))
                return false;
            manifest = loaded;
        }

        if (!UpdateVerifier.VerifyManifest(manifest, _options.UpdatePublicKeyHex))
        {
            problem = "подпись манифеста недействительна";
            return false;
        }

        if (string.IsNullOrWhiteSpace(state.Version) ||
            !string.Equals(manifest.Version.ToString(), state.Version, StringComparison.Ordinal))
        {
            problem = "манифест не совпадает с ожидаемой версией";
            return false;
        }

        if (string.IsNullOrWhiteSpace(state.FilePath) ||
            !UpdateVerifier.Matches(state.FilePath, manifest.Sha256))
        {
            problem = "контрольная сумма скачанного файла не совпала";
            return false;
        }

        return true;
    }

    private void WritePending(PendingUpdate pending)
    {
        try
        {
            Directory.CreateDirectory(_options.DownloadDirectory);
            var json = JsonSerializer.Serialize(pending, JsonDefaults.Config);
            File.WriteAllText(PendingPath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The update is still ready for this session; only the restart is lost.
            _log?.Warn($"Обновления: не удалось сохранить отметку об обновлении ({ex.Message}).");
        }
    }

    private void DeletePending() => TryDelete(PendingPath);

    /// <summary>Deletes a rejected download only if it really lives in the update folder.</summary>
    private void DeleteDownloaded(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var full = Path.GetFullPath(path);
            var directory = Path.GetFullPath(_options.DownloadDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!full.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
                return;
            TryDelete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // best effort
        }
    }

    private string PendingPath => Path.Combine(_options.DownloadDirectory, UpdateDefaults.PendingFileName);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    private static string Mb(long bytes) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{bytes / (1024.0 * 1024.0):0.0} МБ");

    private sealed class PendingUpdate
    {
        public PendingUpdate(string? version, string? file, string? sha256, string? url, string? signature)
        {
            Version = version;
            File = file;
            Sha256 = sha256;
            Url = url;
            Signature = signature;
        }

        public string? Version { get; set; }
        public string? File { get; set; }
        public string? Sha256 { get; set; }
        public string? Url { get; set; }
        public string? Signature { get; set; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* best effort */ }
        _cts?.Dispose();
        try { _idleTimer?.Dispose(); } catch { /* ignore */ }
        if (_ownsFeed && _feed is IDisposable disposable)
            try { disposable.Dispose(); } catch { /* ignore */ }
    }
}

