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
    public bool Enabled { get; init; } = true;
    public IUpdateFeed? Feed { get; init; }
    public TransferActivity? Activity { get; init; }
    public BridgeLog? Log { get; init; }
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
    private CancellationTokenSource? _cts;
    private Task? _loop;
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

        if (!_options.Enabled)
            return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => LoopAsync(ct), CancellationToken.None);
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

        WritePending(new PendingUpdate(manifest.Version.ToString(), target, manifest.Sha256));
        _log?.Info(manifest.Sha256.Length == 0
            ? $"Обновления: {manifest.Version} скачано ({Mb(size)}), SHA-256 в ответе не указан — проверка пропущена."
            : $"Обновления: {manifest.Version} скачано ({Mb(size)}), SHA-256 совпал.");

        return SetState(new UpdateState(UpdateStatus.Ready, manifest.Version.ToString(),
            $"Доступно обновление {manifest.Version} — установится при закрытии", target));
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

            var pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(marker), JsonDefaults.Config);
            if (pending is null ||
                !BridgeVersion.TryParse(pending.Version, out var version) ||
                string.IsNullOrWhiteSpace(pending.File) ||
                !version.IsNewerThan(_current))
            {
                TryDelete(marker);
                return;
            }

            if (!File.Exists(pending.File))
            {
                TryDelete(marker);
                return;
            }

            _log?.Info($"Обновления: найдено скачанное обновление {version}, ждёт закрытия.");
            SetState(new UpdateState(UpdateStatus.Ready, version.ToString(),
                $"Доступно обновление {version} — установится при закрытии", pending.File));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            TryDelete(PendingPath);
        }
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
        public PendingUpdate(string? version, string? file, string? sha256)
        {
            Version = version;
            File = file;
            Sha256 = sha256;
        }

        public string? Version { get; set; }
        public string? File { get; set; }
        public string? Sha256 { get; set; }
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
        if (_ownsFeed && _feed is IDisposable disposable)
            try { disposable.Dispose(); } catch { /* ignore */ }
    }
}
