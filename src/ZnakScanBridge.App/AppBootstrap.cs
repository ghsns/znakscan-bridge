using System.Runtime.InteropServices;
using System.Text;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>Owns config, queue, watcher, HTTP server and logging for both UI and headless modes.</summary>
internal sealed class AppBootstrap : IDisposable
{
    private readonly object _gate = new();
    private readonly DiscoveryBeacon _discovery;
    private InboxWatcher _watcher;
    private System.Threading.Timer? _rescanTimer;
    private System.Threading.Timer? _archiveTimer;
    private bool _started;
    private bool _disposed;
    private bool? _lastAutostart;
    private bool? _lastDiscovery;
    private (string In, string Out, string Processed, bool Delete)? _lastFolders;
    private (string Dir, bool Delete, int Days)? _lastArchive;
    private (string Dir, int Days)? _lastOutRetention;
    private string? _lastAcl;
    private readonly object _oneCGate = new();
    private readonly string _oneCSettingsPath;
    private (int Port, string Key, bool Enabled)? _lastOneC;
    private readonly string? _pairCodePath;
    private readonly string? _pairingToken;
    private readonly bool _isService;

    public AppBootstrap(CliOptions cli, string? oneCSettingsDirectory = null)
    {
        DataLocation = ResolveDataLocation(cli);
        _isService = cli.Service;
        _oneCSettingsPath = Path.Combine(
            string.IsNullOrWhiteSpace(oneCSettingsDirectory)
                ? OneCSettingsWriter.ExecutableDirectory
                : oneCSettingsDirectory,
            OneCSettingsWriter.FileName);
        // Служба работает от LocalSystem: секреты в области LocalMachine, а свежий
        // config.json кладёт In/Out/Processed внутрь C:\ProgramData\ZnakScanBridge.
        // Трей сохраняет прежнее поведение (CurrentUser).
        Config = new ConfigStore(
            DataLocation.ConfigPath,
            cli.Service ? DataLocation.DataDir : null,
            cli.Service ? DpapiScope.LocalMachine : DpapiScope.CurrentUser,
            defaultRelayEnabled: cli.Service);
        Config.Load();
        Config.Save();
        if (DataLocation.CreatedFresh)
            DataDirectory.EnsureDataFiles(DataLocation.DataDir);
        PairingCode = new PairingCode();
        PairingTicket = new PairingTicket();

        var needsUpdate = cli.InDir is not null || cli.OutDir is not null ||
                          cli.ProcessedDir is not null || cli.Port is not null ||
                          cli.DeleteAfterProcess is not null;
        if (needsUpdate)
        {
            Config.Update(c =>
            {
                if (cli.InDir is not null) c.InDir = ResolvePath(cli.InDir);
                if (cli.OutDir is not null) c.OutDir = ResolvePath(cli.OutDir);
                if (cli.ProcessedDir is not null) c.ProcessedDir = ResolvePath(cli.ProcessedDir);
                if (cli.Port is { } port) c.Port = port;
                if (cli.DeleteAfterProcess is { } delete) c.DeleteAfterProcess = delete;
            });
        }

        if (cli.ResetToken)
            Config.ResetPairing();

        Log = new BridgeLog(Config.LogDir);
        Log.Info($"Данные: {DataLocation.DataDir} ({DataDirectory.Describe(DataLocation.Mode)}).");
        if (DataLocation.CreatedFresh)
            Log.Info($"Создана папка данных рядом с программой: {DataLocation.DataDir}.");
        if (!string.IsNullOrWhiteSpace(DataLocation.Warning))
            Log.Warn("Данные: " + DataLocation.Warning);
        foreach (var warning in Config.Warnings)
            Log.Warn(warning);

        var cfg = Config.Current;
        Log.Info($"{AppInfo.Title} {AppInfo.Version} запускается.");
        Log.Info($"Папки: In={cfg.InDir}; Out={cfg.OutDir}; Processed={cfg.ProcessedDir}; " +
                 $"удалять после обработки={cfg.DeleteAfterProcess}.");
        _lastOneC = OneCSignature(cfg);
        WriteOneCSettings(cfg);

        // У службы нет окна, где показан 6-значный код. Пишем его в файл рядом с
        // config.json (папка закрыта ACL: SYSTEM и Администраторы): администратор
        // сервера читает код и сопрягает телефон заново. В журнал код не пишется.
        if (cli.Service)
        {
            _pairCodePath = Path.Combine(DataLocation.DataDir, "pairing-code.txt");
            PairingCode.Changed += WritePairingCodeFile;
            WritePairingCodeFile();

            // У службы нет окна с QR-кодом: страница /pairing отдаёт его локально.
            // Токен в ссылке защищает от POST-запросов с посторонних сайтов.
            // Храним его между запусками, иначе ярлык на рабочем столе устаревал бы
            // после каждого перезапуска службы.
            _pairingToken = LoadOrCreatePairingToken();
            WritePairingUrlFile(cfg.Port);
        }

        Operations = new OperationLog();
        Tasks = new TaskStore(
            cfg.InDir,
            cfg.OutDir,
            cfg.ProcessedDir,
            Config.StatePath,
            new TaskStoreOptions
            {
                StableAge = TimeSpan.FromMilliseconds(800),
            },
            log: Log);
        Transfers = new TransferActivity();
        Lookup = new LookupStore(Path.Combine(Config.BaseDir, "lookup-queue.json"));
        if (Lookup.LoadWarning is { } lookupWarning)
            Log.Warn(lookupWarning);
        Relay = new RelayService(Config, Tasks, Log, Operations, Config.RelayStatePath,
            activity: Transfers, lookup: Lookup);
        Server = new BridgeServer(
            Config,
            Tasks,
            Log,
            Operations,
            new BridgeServerOptions
            {
                Version = AppInfo.Version,
                PairingPageToken = _pairingToken,
                AdminToken = _pairingToken,
            },
            Transfers,
            PairingCode,
            PairingTicket,
            relay: Relay,
            lookup: Lookup);
        Errors = new ErrorReporter(
            Path.Combine(Config.BaseDir, "error-queue.json"),
            Log,
            () =>
            {
                var c = Config.Current;
                var envUrl = Environment.GetEnvironmentVariable("ZNAKSCAN_ERROR_URL");
                var envKey = Environment.GetEnvironmentVariable("ZNAKSCAN_ERROR_KEY");
                return new ErrorReportSettings(
                    c.ErrorReportEnabled,
                    string.IsNullOrWhiteSpace(envUrl) ? ErrorReporter.DefaultEndpoint : envUrl.Trim(),
                    string.IsNullOrWhiteSpace(envKey) ? c.ErrorReportKey : envKey.Trim(),
                    AppInfo.Version,
                    RuntimeInformation.OSDescription);
            });
        _discovery = new DiscoveryBeacon(
            () => Config.Current.Port,
            () => Server.LanMode,
            Environment.MachineName,
            AppInfo.Version,
            Log);
        Updates = new UpdateService(new UpdateServiceOptions
        {
            CurrentVersion = AppInfo.Version,
            TargetExePath = Environment.ProcessPath,
            DownloadDirectory = ResolveUpdateDirectory(),
            ManifestUrl = ResolveManifestUrl(),
            Enabled = UpdateChecksEnabled(),
            Log = Log,
            Activity = Transfers,
            IsIdle = HasNoActiveExchange,
            VerifyRunnable = UpdateProbe.CanRun,
        });
        Updates.PrepareStartup();
        _watcher = new InboxWatcher(cfg.InDir);

        Config.Changed += OnConfigChanged;
        Server.StateChanged += () => ServerStateChanged?.Invoke();
        Tasks.Changed += change => PackagesChanged?.Invoke(change);
        Relay.StatusChanged += () => RelayStatusChanged?.Invoke();
        Updates.StateChanged += () => UpdateStateChanged?.Invoke();
        _lastFolders = (cfg.InDir, cfg.OutDir, cfg.ProcessedDir, cfg.DeleteAfterProcess);
        _lastArchive = (cfg.ProcessedDir, cfg.DeleteAfterProcess, cfg.ProcessedRetentionDays);
        _lastOutRetention = (cfg.OutDir, cfg.OutRetentionDays);
        _lastAcl = AclSignature(cfg);
        _lastDiscovery = cfg.LanDiscoveryEnabled;
    }

    /// <summary>
    /// Same config location rules as a normal start: --config, --data-dir,
    /// ZNAKSCAN_BRIDGE_DATA, portable (config.json next to the exe), AppData.
    /// Shared with one-shot CLI commands such as <c>--print-scan-settings</c>.
    /// </summary>
    internal static DataDirectoryLocation ResolveDataLocation(CliOptions cli) =>
        DataDirectory.Resolve(
            cli.ConfigPath,
            cli.DataDir,
            Environment.GetEnvironmentVariable(DataDirectory.EnvVariable),
            Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory) ?? AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZnakScanBridge"),
            forcePortable: cli.Portable);

    public ConfigStore Config { get; }
    public DataDirectoryLocation DataLocation { get; }
    /// <summary><c>1c_scan_settings.txt</c> next to the executable (or a test override).</summary>
    public string OneCSettingsPath => _oneCSettingsPath;
    public PairingCode PairingCode { get; }
    /// <summary>One-time QR secret (5 minutes, burns on the first pairing).</summary>
    public PairingTicket PairingTicket { get; }
    public BridgeLog Log { get; }
    public OperationLog Operations { get; }
    public TaskStore Tasks { get; }
    /// <summary>Очередь «Информация о товаре» (durable, общая для LAN и relay).</summary>
    public LookupStore Lookup { get; }
    public BridgeServer Server { get; }
    public RelayService Relay { get; }
    public ErrorReporter Errors { get; }
    public UpdateService Updates { get; }
    public TransferActivity Transfers { get; }
    public bool FirstRun => Config.CreatedNew;

    /// <summary>UDP discovery beacon state (LAN auto-discovery only).</summary>
    public bool IsDiscoveryRunning => _discovery.IsRunning;

    /// <summary>
    /// Applies the «Обнаружение в локальной сети» switch without touching the HTTP
    /// server or the relay loops: only the UDP beacon is started/stopped.
    /// </summary>
    internal void ApplyDiscoverySetting(AppConfig cfg)
    {
        _lastDiscovery = cfg.LanDiscoveryEnabled;

        if (cfg.LanDiscoveryEnabled)
        {
            if (!_discovery.IsRunning)
            {
                _discovery.Start();
                Log.Info("Discovery: включено.");
            }
        }
        else if (_discovery.IsRunning)
        {
            _discovery.Stop();
            Log.Info("Discovery: выключено в настройках (UDP-анонс не отправляется).");
        }
    }

    public event Action<PackageChange>? PackagesChanged;
    public event Action? ConfigChanged;
    public event Action? ServerStateChanged;
    public event Action? RelayStatusChanged;
    public event Action? UpdateStateChanged;
    public event Action? RestartRequested;

    private string[]? _pendingRestartArguments;

    /// <summary>Arguments for the exe that should start after this instance exits.</summary>
    public string[]? PendingRestartArguments => _pendingRestartArguments;

    /// <summary>Asks the tray host to restart the app (e.g. after switching to a portable data folder).</summary>
    public void RequestRestart(params string[] arguments)
    {
        _pendingRestartArguments = arguments ?? Array.Empty<string>();
        RestartRequested?.Invoke();
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
                return;
            _started = true;
        }

        if (Updates.StartupRollbackApplied)
        {
            Log.Warn("Обновления: новая версия не подтвердила запуск; восстановлена предыдущая версия exe. " +
                     "Требуется перезапуск.");
            return;
        }

        _watcher.Changed += OnInboxChanged;
        _watcher.Start();

        Server.Start();
        ApplyDiscoverySetting(Config.Current);
        Relay.Start();
        Errors.Start();
        Updates.Start();
        var cfg = Config.Current;
        _rescanTimer = new System.Threading.Timer(_ => SafeRefresh(), null, 1200, 1200);
        CleanupArchive();
        CleanupOut();
        _archiveTimer = new System.Threading.Timer(_ => CleanupMaintenance(), null,
            TimeSpan.FromHours(24), TimeSpan.FromHours(24));
        SecureFolders(cfg);

        Log.Info(Server.IsRunning
            ? $"HTTP: {Server.BoundPrefix} ({(Server.LanMode ? "LAN" : "только localhost")})."
            : $"HTTP не запущен: {Server.LastError}");

        if (cfg.Autostart && !_isService)
            SyncAutostart(true);
        var initial = Tasks.Refresh();
        Log.Info($"Очередь: ожидают {initial.Count(v => v.Status == PackageStatus.Pending && !v.ResultReceived)}, " +
                 $"в работе {initial.Count(v => v.Status == PackageStatus.Claimed)}.");
    }

    public int RunHeadless(int? runSeconds)
    {
        Start();
        Log.Info("Headless-режим: окно и трей не создаются.");

        if (runSeconds is { } seconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!_disposed && DateTime.UtcNow < deadline)
                Thread.Sleep(200);
        }
        else
        {
            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Set();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();

            while (!_disposed && !stop.Wait(250))
            {
                // keep process alive; HTTP server and watcher run on their own threads
            }
        }

        return FinishHeadless();
    }

    /// <summary>
    /// Цикл для службы Windows: тот же headless-старт, но остановку запрашивает
    /// SCM (STOP/SHUTDOWN), а не Ctrl+C. <paramref name="started"/> вызывается
    /// после успешного <see cref="Start"/>, чтобы хост сообщил SERVICE_RUNNING.
    /// </summary>
    internal int RunService(Func<bool> stopRequested, Action? started = null)
    {
        if (Updates.StartupRollbackApplied)
        {
            Log.Warn("Обновления: восстановлена предыдущая версия exe после неудачного запуска новой.");
            return 3;
        }

        Start();
        Log.Info("Режим службы Windows: без окна, трея и консоли.");
        started?.Invoke();

        while (!_disposed && !stopRequested())
            Thread.Sleep(250);

        return FinishHeadless();
    }

    /// <summary>
    /// Общий выход headless-режима и службы: применить скачанное обновление и
    /// освободить порт/файлы. Возвращает 0, если HTTP-сервер работал.
    /// </summary>
    private int FinishHeadless()
    {
        // Headless installs have no tray/exit hook: apply a downloaded update
        // before leaving so the next start uses the new build.
        try
        {
            var applied = Updates.TryApplyOnExit(TimeSpan.Zero);
            if (applied.Status == UpdateApplyStatus.Ok)
            {
                Log.Info($"Обновления: {applied.Version} установлено перед выходом (headless).");
            }
            else if (applied.Status != UpdateApplyStatus.NotReady)
            {
                Log.Warn($"Обновления: headless-установка не выполнена — {applied.Message}.");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Обновления: headless-установка не выполнена — {ex.Message}.");
        }

        var ok = Server.IsRunning && Server.LastError is null;
        Dispose();
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Шесть цифр сопряжения для службы: без окна их негде показать, поэтому код
    /// лежит в <c>pairing-code.txt</c> рядом с config.json. Папка данных службы
    /// закрыта ACL (SYSTEM + Администраторы), в журнал сам код не попадает.
    /// </summary>
    private void WritePairingCodeFile()
    {
        if (_pairCodePath is null)
            return;

        try
        {
            File.WriteAllText(_pairCodePath, PairingCode.Current + Environment.NewLine);
            Log.Info("Служба: код сопряжения обновлён в " + _pairCodePath + " (в журнал не пишется).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Служба: не удалось записать код сопряжения: {ex.Message}");
        }
    }

    /// <summary>
    /// Токен страницы сопряжения, переживающий перезапуск службы: иначе ярлык на
    /// рабочем столе и pairing-url.txt устаревали бы при каждом старте. Файл лежит
    /// в папке данных с ACL (SYSTEM + Администраторы).
    /// </summary>
    private string LoadOrCreatePairingToken()
    {
        var path = Path.Combine(DataLocation.DataDir, "pairing-token.txt");
        try
        {
            if (File.Exists(path))
            {
                var saved = File.ReadAllText(path).Trim();
                if (saved.Length is >= 16 and <= 128)
                    return saved;
            }

            var token = TokenGenerator.Create();
            File.WriteAllText(path, token + Environment.NewLine);
            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Токен не сохранился — страница всё равно нужна: одноразовый на этот запуск.
            Log.Warn($"Служба: не удалось сохранить токен страницы сопряжения: {ex.Message}");
            return TokenGenerator.Create();
        }
    }

    /// <summary>
    /// Ссылка на локальную страницу сопряжения (только в режиме службы). В службе
    /// нет окна с QR-кодом, поэтому администратор открывает эту ссылку на самом
    /// сервере: <c>http://127.0.0.1:порт/pairing?t=…</c>. Токен — в ссылке.
    /// Пишем два файла: <c>.url</c> (двойной щелчок открывает браузер) и
    /// <c>pairing-url.txt</c> (ссылку удобно скопировать в журнал или письмо).
    /// </summary>
    private void WritePairingUrlFile(int port)
    {
        if (_pairingToken is null)
            return;

        try
        {
            var url = $"http://127.0.0.1:{port}/pairing?t={_pairingToken}";
            var shortcut = Path.Combine(DataLocation.DataDir, PairingShortcut.FileName);
            File.WriteAllText(shortcut, PairingShortcut.Body(url), new UTF8Encoding(false));

            var text = Path.Combine(DataLocation.DataDir, "pairing-url.txt");
            File.WriteAllText(text, url + Environment.NewLine);

            Log.Info("Служба: страница сопряжения — " + shortcut + " (токен в ссылке).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Служба: не удалось записать ссылку на страницу сопряжения: {ex.Message}");
        }
    }

    private void OnInboxChanged()
    {
        SafeRefresh();
    }

    private void SafeRefresh()
    {
        if (_disposed)
            return;
        try
        {
            Tasks.Refresh();
        }
        catch (Exception ex)
        {
            Log.Error("Ошибка сканирования папки In", ex);
        }
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        var folders = (cfg.InDir, cfg.OutDir, cfg.ProcessedDir, cfg.DeleteAfterProcess);
        if (_lastFolders != folders)
        {
            _lastFolders = folders;
            try
            {
                Tasks.Configure(cfg.InDir, cfg.OutDir, cfg.ProcessedDir, cfg.DeleteAfterProcess);
                _watcher.SetDirectory(cfg.InDir);
            }
            catch (Exception ex)
            {
                Log.Error("Не удалось применить новые папки", ex);
            }
        }

        if (_lastAutostart != cfg.Autostart)
        {
            _lastAutostart = cfg.Autostart;
            // У службы нет входа пользователя и трея: HKCU\Run ей не нужен.
            if (!_isService)
                SyncAutostart(cfg.Autostart);
        }

        if (_started && _lastDiscovery != cfg.LanDiscoveryEnabled)
        {
            _lastDiscovery = cfg.LanDiscoveryEnabled;
            ApplyDiscoverySetting(cfg);
        }

        var archive = (cfg.ProcessedDir, cfg.DeleteAfterProcess, cfg.ProcessedRetentionDays);
        if (_lastArchive != archive)
        {
            _lastArchive = archive;
            CleanupArchive();
        }

        var outRetention = (cfg.OutDir, cfg.OutRetentionDays);
        if (_lastOutRetention != outRetention)
        {
            _lastOutRetention = outRetention;
            CleanupOut();
        }

        var acl = AclSignature(cfg);
        if (!string.Equals(_lastAcl, acl, StringComparison.Ordinal))
        {
            _lastAcl = acl;
            SecureFolders(cfg);
        }

        var oneC = OneCSignature(cfg);
        if (_lastOneC != oneC)
        {
            _lastOneC = oneC;
            WriteOneCSettings(cfg);
        }

        ConfigChanged?.Invoke();
    }

    /// <summary>
    /// Pending/claimed tasks plus the internet outbox. Used by the close and tray-exit
    /// prompts so the user does not lose unfinished work by accident.
    ///
    /// Protocol-level relay acknowledgements (<see cref="RelayRuntimeState.PendingAcks"/>)
    /// are deliberately NOT user work: they only confirm delivery of already handled
    /// messages and can be retried/dropped without losing a task or result.
    /// </summary>
    public bool HasUnfinishedWork()
    {
        try
        {
            var pendingTask = Tasks.GetTasks()
                .Any(t => t.Status is PackageStatus.Pending or PackageStatus.Claimed);
            var cfg = Config.Current;
            var relay = Relay.State;

            return HasUnfinishedUserWork(
                pendingTask, cfg.RelayEnabled, cfg.RelayEnabled ? relay.Queue.Count : 0, relay.PendingAcks.Count);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Pure predicate behind <see cref="HasUnfinishedWork"/>: only real work (files,
    /// tasks, queued transfers) counts. <paramref name="pendingAcks"/> is accepted so
    /// a test can prove that protocol acks never trigger the closing dialog.
    /// </summary>
    internal static bool HasUnfinishedUserWork(
        bool hasPendingOrClaimedTask, bool relayEnabled, int relayQueue, int pendingAcks)
    {
        _ = pendingAcks;
        if (hasPendingOrClaimedTask)
            return true;
        return relayEnabled && relayQueue > 0;
    }

    /// <summary>
    /// True when no phone exchange is in flight, so a downloaded update may be
    /// installed and the app restarted without losing anything:
    /// no file transfers, no pending/claimed packages, empty internet outbox,
    /// no scanned codes waiting for 1С. Protocol acks in
    /// <see cref="RelayRuntimeState.PendingAcks"/> are housekeeping and do not count.
    /// </summary>
    public bool HasNoActiveExchange()
    {
        try
        {
            if (Transfers.IsActive)
                return false;
            if (HasUnfinishedWork())
                return false;
            if (Server.ScanQueue.GetState().Count > 0)
                return false;
            return true;
        }
        catch
        {
            // Diagnostics must never block an update; treat an unknown state as busy.
            return false;
        }
    }

    private void CleanupArchive()
    {
        if (_disposed)
            return;

        try
        {
            var cfg = Config.Current;
            if (cfg.DeleteAfterProcess || cfg.ProcessedRetentionDays <= 0)
                return;

            var cutoff = DateTimeOffset.UtcNow.AddDays(-cfg.ProcessedRetentionDays);
            var removed = ProcessedArchive.Cleanup(cfg.ProcessedDir, cutoff);
            if (removed > 0)
                Log.Info($"Архив Processed: удалено {removed} файлов старше {cfg.ProcessedRetentionDays} дн.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Архив Processed: очистка не удалась — {ex.Message}");
        }
    }

    /// <summary>
    /// Out holds real marking codes; it is pruned by age so they do not pile up.
    /// report.txt younger than a day is kept for 1С; results are not special-cased.
    /// </summary>
    private void CleanupOut()
    {
        if (_disposed)
            return;

        try
        {
            var cfg = Config.Current;
            if (cfg.OutRetentionDays <= 0)
                return;

            var removed = OutRetention.Cleanup(cfg.OutDir, cfg.OutRetentionDays, DateTimeOffset.UtcNow);
            if (removed > 0)
                Log.Info($"Out: удалено {removed} файлов старше {cfg.OutRetentionDays} дн.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Out: очистка не удалась — {ex.Message}");
        }
    }

    private void CleanupMaintenance()
    {
        CleanupArchive();
        CleanupOut();
    }

    /// <summary>
    /// Restricts Out/Processed (and configured extra folders) to the current user and
    /// SYSTEM, plus the 1С group when set. Runs in the background: on a big Out the
    /// recursive pass takes a moment.
    /// </summary>
    private void SecureFolders(AppConfig cfg)
    {
        if (!cfg.SecureFolders)
            return;

        var folders = new[] { cfg.OutDir, cfg.ProcessedDir }
            .Concat(cfg.SecuredExtraDirs ?? new List<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (folders.Length == 0)
            return;

        var group = cfg.OneCGroup;
        _ = Task.Run(() =>
        {
            foreach (var folder in folders)
            {
                try
                {
                    var outcome = FolderAcl.Apply(folder, group);
                    if (outcome.Ok)
                        Log.Info("ACL: " + outcome.Message);
                    else
                        Log.Warn($"ACL: {folder} — {outcome.Message}");
                }
                catch (Exception ex)
                {
                    Log.Warn($"ACL: {folder} — {ex.Message}");
                }
            }
        });
    }

    private static string AclSignature(AppConfig cfg) =>
        cfg.SecureFolders + "|" + cfg.OneCGroup + "|" + string.Join(";", cfg.SecuredExtraDirs ?? new List<string>()) +
        "|" + cfg.OutDir + "|" + cfg.ProcessedDir;

    private static (int Port, string Key, bool Enabled) OneCSignature(AppConfig cfg) =>
        (cfg.Port, cfg.ScanApiKey, cfg.OneCScanSettingsEnabled);

    /// <summary>
    /// Re-writes <c>1c_scan_settings.txt</c> next to the exe for the 1С processing.
    /// Called at start and from <see cref="OnConfigChanged"/> when Port or ScanApiKey
    /// changes. The key never reaches the journal; the ACL is not touched.
    /// </summary>
    public OneCSettingsResult WriteOneCSettingsNow() => WriteOneCSettings(Config.Current);

    private OneCSettingsResult WriteOneCSettings(AppConfig cfg)
    {
        if (!cfg.OneCScanSettingsEnabled)
        {
            return new OneCSettingsResult(true, false, _oneCSettingsPath,
                "1С: автообновление файла настроек выключено");
        }

        OneCSettingsResult result;
        lock (_oneCGate)
        {
            try
            {
                result = OneCSettingsWriter.Write(_oneCSettingsPath, cfg.Port, cfg.ScanApiKey);
            }
            catch (Exception ex)
            {
                result = new OneCSettingsResult(false, false, _oneCSettingsPath,
                    "1С: файл настроек не обновлён: " + ex.Message);
            }
        }

        if (result.Ok && result.Changed)
            Log.Info(result.Message);
        else if (!result.Ok)
            Log.Warn("1С: файл настроек не обновлён: " + result.Path + " — " + result.Message);

        return result;
    }

    private void SyncAutostart(bool enabled)
    {
        try
        {
            Autostart.SetEnabled(enabled, DataDirectory.StartupArguments(DataLocation));
            Log.Info(enabled
                ? "Автозапуск включён" + (DataLocation.Mode == DataDirectoryMode.AppData
                    ? "." : $" (папка данных: {DataLocation.DataDir}).")
                : "Автозапуск выключен.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось изменить автозапуск: {ex.Message}");
        }
    }

    private static string ResolvePath(string value)
    {
        var expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        return Path.GetFullPath(expanded);
    }

    /// <summary>
    /// %LOCALAPPDATA%\ZnakScanBridge\update; ZNAKSCAN_UPDATE_DIR overrides it for
    /// support cases and UI tests.
    /// </summary>
    private static string ResolveUpdateDirectory()
    {
        var custom = Environment.GetEnvironmentVariable("ZNAKSCAN_UPDATE_DIR");
        return string.IsNullOrWhiteSpace(custom)
            ? UpdateDefaults.DefaultDownloadDirectory
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom.Trim().Trim('"')));
    }

    /// <summary>
    /// Automated checks can be switched off with ZNAKSCAN_NO_UPDATE_CHECK=1 for
    /// closed networks that must stay fully offline.
    /// </summary>
    private static bool UpdateChecksEnabled()
    {
        var value = Environment.GetEnvironmentVariable("ZNAKSCAN_NO_UPDATE_CHECK");
        return !(string.Equals(value, "1", StringComparison.Ordinal) ||
                 string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>ZNAKSCAN_UPDATE_MANIFEST points the check at a local mirror (support/testing).</summary>
    private static string ResolveManifestUrl()
    {
        var custom = Environment.GetEnvironmentVariable("ZNAKSCAN_UPDATE_MANIFEST");
        return string.IsNullOrWhiteSpace(custom) ? UpdateDefaults.ManifestUrl : custom.Trim().Trim('"');
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _rescanTimer?.Dispose();
        _rescanTimer = null;
        _archiveTimer?.Dispose();
        _archiveTimer = null;
        try { Updates.ConfirmCleanShutdown(); } catch { /* ignore */ }
        try { Updates.Dispose(); } catch { /* ignore */ }
        try { Errors.Dispose(); } catch { /* ignore */ }
        try { _discovery.Dispose(); } catch { /* ignore */ }
        try { _watcher.Dispose(); } catch { /* ignore */ }
        try { Relay.Dispose(); } catch { /* ignore */ }
        try { Server.Dispose(); } catch { /* ignore */ }
        try { Tasks.Dispose(); } catch { /* ignore */ }
        try { PairingCode.Dispose(); } catch { /* ignore */ }
        try { PairingTicket.Dispose(); } catch { /* ignore */ }
        // Не оставлять на диске устаревший код сопряжения остановленной службы.
        try { if (_pairCodePath is not null) File.Delete(_pairCodePath); } catch { /* ignore */ }
        // Ссылка с токеном тоже не должна переживать остановку службы.
        try
        {
            foreach (var name in new[] { "pairing-url.txt", PairingShortcut.FileName })
            {
                var pairingUrl = Path.Combine(DataLocation.DataDir, name);
                if (File.Exists(pairingUrl))
                    File.Delete(pairingUrl);
            }
        }
        catch { /* ignore */ }
        Log.Info("ZnakScan Bridge остановлен.");
        Log.Dispose();
    }
}
