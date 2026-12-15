using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Служба Windows: до watchdog, разбора CLI и любого UI. Ошибки здесь идут
        // в <папка данных>\logs\service.log, а не в MessageBox (LocalSystem без
        // интерактивного сеанса).
        if (ServiceCommandLine.IsServiceRequested(args))
            return WindowsServiceHost.Run(args);

        // The freshly installed exe waits for the old process and starts the real
        // instance. Handled before anything else: no mutex, config, UI or logging.
        if (RestartWatchdog.TryRun(args, out var watchdogExit))
            return watchdogExit;

        var cli = CliOptions.Parse(args);

        // Elevated-помощники кнопок «Установить как службу…» / «Удалить службу…».
        // Они сами проверяют UAC, поэтому без прав показывают понятный отказ.
        if (cli.InstallService)
            return ServiceInstaller.RunInstall(cli);

        if (cli.UninstallService)
            return ServiceInstaller.RunUninstall(cli);

        if (cli.ShowHelp)
        {
            MessageBox.Show(CliOptions.HelpText, AppInfo.Title + " — параметры",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        // No MessageBox and no console window: 1С starts this mode with
        // ЗапуститьПриложение(..., Истина) and reads the JSON file.
        if (cli.PrintScanSettings)
            return PrintScanSettings(cli);

        if (cli.Error is not null)
        {
            MessageBox.Show(cli.Error + "\n\n" + CliOptions.HelpText, AppInfo.Title,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        if (cli.Health)
        {
            try { Console.WriteLine($"{AppInfo.Title} {AppInfo.Version} OK"); } catch { /* no console */ }
            return 0;
        }

        if (cli.ShowScanKey)
            return ShowScanKey(cli);

        if (cli.TaskFiles.Count > 0)
            return RunSendTask(cli);

        if (cli.Headless)
            return RunHeadless(cli);

        return RunGui(cli);
    }

    /// <summary>
    /// One-shot export for 1С: reads the same config as a normal start, decrypts
    /// ScanApiKey (DPAPI via <see cref="ConfigStore.Load"/>) and writes the JSON.
    /// The key is never printed to stdout/stderr or written to the journal.
    /// Exit codes: 0 — file written, 2 — error.
    /// </summary>
    internal static int PrintScanSettings(CliOptions cli)
    {
        AttachToParentConsole();
        return PrintScanSettings(cli, Console.Out, Console.Error);
    }

    /// <summary>Testable core of <see cref="PrintScanSettings(CliOptions)"/>.</summary>
    internal static int PrintScanSettings(CliOptions cli, TextWriter stdout, TextWriter stderr)
    {
        // Validate before touching config: a typo must not create a new key/config.
        if (string.IsNullOrWhiteSpace(cli.PrintScanSettingsPath))
        {
            stderr.WriteLine("1С: не указан путь для --print-scan-settings");
            return 2;
        }

        try
        {
            var location = AppBootstrap.ResolveDataLocation(cli);
            var (store, config) = LoadConfigForCli(location);
            if (SecretProtector.IsProtected(config.ScanApiKey) ||
                !TokenGenerator.IsWellFormed(config.ScanApiKey))
            {
                var detail = store.Warnings.Count > 0 ? " " + string.Join(" ", store.Warnings) : "";
                var message = "1С: ключ скана недоступен для этого профиля Windows." + detail;
                stderr.WriteLine(message);
                LogLifecycle(message);
                return 2;
            }

            var port = cli.Port ?? config.Port;

            var result = ScanSettingsExport.Write(
                cli.PrintScanSettingsPath, port, config.ScanApiKey, AppInfo.Version);
            if (!result.Ok)
            {
                stderr.WriteLine("1С: " + result.Message);
                LogLifecycle("1С: экспорт настроек не выполнен: " + result.Message);
                return 2;
            }

            stdout.WriteLine("1С: настройки выгружены: " + result.Path);
            LogLifecycle($"1С: настройки выгружены: {result.Path} (порт {port}, версия {AppInfo.Version}).");
            return 0;
        }
        catch (Exception ex)
        {
            var message = "1С: не удалось прочитать настройки Bridge: " + DescribeError(ex);
            stderr.WriteLine(message);
            LogLifecycle(message);
            return 2;
        }
    }

    /// <summary>
    /// One-shot CLI config access: an existing config is loaded strictly read-only
    /// with automatic DPAPI scope detection (CurrentUser vs LocalMachine), so a
    /// service config is never re-encrypted/wiped by a user-scoped CLI process.
    /// Only a missing config is initialized and saved once with the right scope.
    /// </summary>
    private static (ConfigStore Store, AppConfig Config) LoadConfigForCli(DataDirectoryLocation location)
    {
        var scope = ConfigStore.ResolveScopeForPath(location.ConfigPath);
        var store = new ConfigStore(location.ConfigPath, null, scope);
        if (File.Exists(location.ConfigPath))
        {
            var config = store.LoadReadOnly();
            return (store, config);
        }

        var fresh = store.Load();
        store.Save();
        return (store, fresh);
    }

    private static int ShowScanKey(CliOptions cli)
    {
        try
        {
            var location = AppBootstrap.ResolveDataLocation(cli);
            var (store, config) = LoadConfigForCli(location);
            if (SecretProtector.IsProtected(config.ScanApiKey) ||
                !TokenGenerator.IsWellFormed(config.ScanApiKey))
            {
                var detail = store.Warnings.Count > 0 ? "\n\n" + string.Join("\n", store.Warnings) : "";
                MessageBox.Show(
                    "Ключ скана недоступен для этого профиля Windows." + detail,
                    AppInfo.Title + " — ключ скана",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return 2;
            }

            MessageBox.Show(
                "Ключ для обработки 1С (заголовок X-Scan-Key):\n\n" + config.ScanApiKey +
                "\n\nАдрес: http://127.0.0.1:" + config.Port +
                "\nЭндпоинты: /scan, /scan/next, /scan/state (только с этого компьютера).",
                AppInfo.Title + " — ключ скана",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось прочитать настройки " + AppInfo.Title + ":\n\n" + ex.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }

    /// <summary>
    /// «Отправить → ZnakScan» from Explorer: put the files into the inbox, then
    /// make sure an instance is running so the phone can pick them up.
    /// </summary>
    private static int RunSendTask(CliOptions cli)
    {
        var location = AppBootstrap.ResolveDataLocation(cli);
        var running = SingleInstanceGuard.IsRunning(location.DataDir);

        // Never load (and therefore re-save) config.json when another instance
        // owns the folder: its DPAPI secrets belong to that Windows user. The
        // inbox path is plain text and is enough for «Отправить».
        AppConfig? config = null;
        if (!running)
        {
            try
            {
                var (_, loaded) = LoadConfigForCli(location);
                config = loaded;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось прочитать настройки " + AppInfo.Title + ":\n\n" + ex.Message,
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
        }

        var inDir = config?.InDir ?? ReadInDirReadOnly(location.ConfigPath);
        if (string.IsNullOrWhiteSpace(inDir))
        {
            MessageBox.Show(
                "Не удалось определить папку In: " + location.ConfigPath + "\n\n" +
                "Запустите МОСТ и проверьте «Настройки → Папки».",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        var added = 0;
        var problems = new List<string>();
        foreach (var file in cli.TaskFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var result = TaskInbox.Send(file, inDir);
                if (result.Status == TaskInboxStatus.Added)
                    added++;
                else if (result.Status == TaskInboxStatus.Rejected)
                    problems.Add(result.Message);
                // AlreadyQueued: the same task is waiting, nothing to do.
            }
            catch (Exception ex)
            {
                problems.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        if (problems.Count > 0)
        {
            MessageBox.Show(string.Join("\n", problems), AppInfo.Title,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        if (added == 0)
            return problems.Count > 0 ? 1 : 0;

        if (!running && added > 0)
            StartBridge(location);

        return 0;
    }

    /// <summary>
    /// Reads only the plain <c>inDir</c> field. Used when another process owns the
    /// data folder: ConfigStore.Load would decrypt (and re-save) DPAPI secrets
    /// that belong to that other Windows user.
    /// </summary>
    private static string? ReadInDirReadOnly(string configPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            if (!doc.RootElement.TryGetProperty("inDir", out var element) ||
                element.ValueKind != JsonValueKind.String)
                return null;

            var value = element.GetString();
            if (string.IsNullOrWhiteSpace(value))
                return null;

            value = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
            return Path.GetFullPath(value);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the GUI after Explorer's «Отправить». The child must use the same
    /// data folder as this one-shot process, otherwise it lands in a different
    /// config and the task never reaches the phone.
    /// </summary>
    private static void StartBridge(DataDirectoryLocation location)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
                return;

            var startup = DataDirectory.StartupArguments(location);
            var arguments = startup.Length == 0
                ? null
                : string.Join(' ', startup.Select(QuoteArgument));
            if (!SafeProcessLauncher.TryStart(
                    exe, arguments, Path.GetDirectoryName(exe), TimeSpan.FromSeconds(8), out var error))
            {
                LogLifecycle($"Не удалось запустить Bridge после SendTo: {error}");
            }
        }
        catch
        {
            // The task is already in the inbox; the user can start the app manually.
        }
    }

    private static int RunHeadless(CliOptions cli)
    {
        AttachToParentConsole();
        try
        {
            var location = AppBootstrap.ResolveDataLocation(cli);
            using var guard = SingleInstanceGuard.Acquire(location.DataDir);
            if (!guard.IsAcquired)
            {
                var owner = string.IsNullOrWhiteSpace(guard.Owner) ? "другой процесс" : guard.Owner;
                if (!string.IsNullOrWhiteSpace(guard.Error))
                    Console.Error.WriteLine(
                        $"{AppInfo.Title}: папка данных {guard.DataDir} недоступна: {guard.Error}.");
                else
                    Console.Error.WriteLine(
                        $"{AppInfo.Title}: уже запущен для папки {guard.DataDir} ({owner}).");
                return 2;
            }

            Console.WriteLine($"{AppInfo.Title} {AppInfo.Version} — headless");
            using var app = new AppBootstrap(cli);
            if (app.Updates.StartupRollbackApplied)
            {
                Console.WriteLine("Обновления: восстановлена предыдущая версия exe; перезапустите программу.");
                return 3;
            }

            Console.WriteLine($"In: {app.Config.Current.InDir}");
            Console.WriteLine($"Out: {app.Config.Current.OutDir}");
            Console.WriteLine($"Port: {app.Config.Current.Port}");
            var code = app.RunHeadless(cli.RunSeconds);
            Console.WriteLine($"Exit: {code}");
            return code;
        }
        catch (Exception ex)
        {
            var path = Path.Combine(Path.GetTempPath(), "ZnakScanBridge-headless-error.txt");
            try { File.WriteAllText(path, ex.ToString()); } catch { /* ignore */ }
            Console.WriteLine("FATAL: " + ex);
            return 3;
        }
    }

    private static int RunGui(CliOptions cli)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetDefaultFont(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont);

        var location = AppBootstrap.ResolveDataLocation(cli);
        using var guard = SingleInstanceGuard.Acquire(location.DataDir);
        if (!guard.IsAcquired)
        {
            LogLifecycle($"Второй экземпляр для {guard.DataDir} отклонён: " +
                         (guard.Owner ?? "владелец неизвестен") + ".");
            // Same session: bring the existing window up, as before. Another
            // session/user: explain why the copy cannot start.
            if (!TryActivateExistingWindow(location.DataDir))
                ShowStartRefused(guard);
            return 0;
        }

        LogLifecycle("RunGui: enter");
        Application.ApplicationExit += (_, _) => LogLifecycle("ApplicationExit: message loop ended");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => LogLifecycle("ProcessExit: process is exiting");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        try
        {
            using var showEvent = new EventWaitHandle(
                false, EventResetMode.AutoReset, SingleInstanceGuard.ShowEventName(location.DataDir));
            using var app = new AppBootstrap(cli);
            if (app.Updates.StartupRollbackApplied)
            {
                LogLifecycle("Обновления: новая версия не подтвердила запуск; восстановлена предыдущая версия, перезапуск.");
                RestartAfterUpdate(RestartArguments(), app.Errors, afterUpdate: false);
                return 0;
            }

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                LogLifecycle("UnobservedTaskException", e.Exception);
                app.Errors.Report(e.Exception, "error", "unobserved task");
                e.SetObserved();
            };
            Application.ThreadException += (_, e) =>
            {
                LogLifecycle("ThreadException", e.Exception);
                TryLogCrash(e.Exception);
                app.Errors.Report(e.Exception, "error", "UI thread");
                MessageBox.Show("Непредвиденная ошибка:\n\n" + DescribeError(e.Exception) +
                                "\n\nПодробности записаны в журнал: " +
                                Path.Combine(LogDirectory, "crash-*.log"),
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                LogLifecycle("UnhandledException (terminating=" + e.IsTerminating + ")", ex);
                TryLogCrash(ex);
                app.Errors.Report(ex, "crash", e.IsTerminating ? "terminating" : "unhandled");
                if (e.IsTerminating)
                {
                    // Give the reporter a chance to persist the queue entry.
                    try { app.Errors.FlushAsync().Wait(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
                }
            };

            using var tray = new TrayAppContext(app, cli, showEvent);
            Application.Run(tray);
            LogLifecycle("Application.Run returned normally");

            if (tray.RestartRequested)
                RestartAfterUpdate(tray.RestartArguments ?? RestartArguments(), app.Errors,
                    tray.RestartIsUpdate);

            return 0;
        }
        catch (Exception ex)
        {
            LogLifecycle("RunGui: fatal", ex);
            TryLogCrash(ex);
            MessageBox.Show("Не удалось запустить " + AppInfo.Title + ":\n\n" + DescribeError(ex) +
                            "\n\nЖурнал: " + Path.Combine(LogDirectory, "bridge-*.log"),
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }

    /// <summary>
    /// Activates the window of an instance that owns the same data folder. The
    /// event is Local\ (per session), so it only works for the same user session;
    /// another RDS session gets <see cref="ShowAlreadyRunning"/> instead.
    /// </summary>
    private static bool TryActivateExistingWindow(string dataDir)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(
                    SingleInstanceGuard.ShowEventName(dataDir));
                existing.Set();
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // The owner is still starting up; give it a moment.
            }
            catch
            {
                return false;
            }
            Thread.Sleep(100);
        }
        return false;
    }

    private static void ShowStartRefused(SingleInstanceGuard guard)
    {
        if (!string.IsNullOrWhiteSpace(guard.Error))
        {
            MessageBox.Show(
                "Не удалось открыть папку данных МОСТа.\n\n" +
                "Папка: " + guard.DataDir + "\n" +
                "Причина: " + guard.Error + "\n\n" +
                "Выберите папку, доступную на запись, или запустите с другой:\n" +
                "  ZnakScanBridge.exe --data-dir \"C:\\ZnakScan\\Bridge\"",
                AppInfo.Title + " — папка данных",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var owner = string.IsNullOrWhiteSpace(guard.Owner) ? "сведения недоступны" : guard.Owner;
        MessageBox.Show(
            AppInfo.Title + " уже запущен для этой папки данных.\n\n" +
            "Папка: " + guard.DataDir + "\n" +
            "Экземпляр: " + owner + "\n\n" +
            "Второй экземпляр в той же папке не сможет расшифровать ключи (DPAPI)\n" +
            "и будет перезаписывать config.json, state.json и журнал.\n\n" +
            "Закройте работающий экземпляр — в том числе в другом сеансе — или\n" +
            "запустите этот с отдельной папкой данных и своим портом:\n" +
            "  ZnakScanBridge.exe --data-dir \"C:\\ZnakScan\\Bridge-2\"",
            AppInfo.Title + " — уже запущен",
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>
    /// The exe was replaced on exit (or a portable switch asks for a restart). The new
    /// build is started by a hidden helper that waits for this PID to exit. The new exe
    /// is never started from the live process: it would hit the single-instance mutex
    /// (<c>createdNew=false</c>), exit silently, and the log would still claim success —
    /// that is the field report «не запускается после обновления». When no helper can be
    /// scheduled the failure goes to the journal, crash log and error report only: the
    /// window is already closing, and a modal dialog there is noise, not help.
    /// </summary>
    private static void RestartAfterUpdate(string[] arguments, ErrorReporter? reporter, bool afterUpdate)
    {
        var exe = Environment.ProcessPath;
        var argString = arguments.Length == 0
            ? null
            : string.Join(' ', arguments.Select(QuoteArgument));
        var directory = string.IsNullOrWhiteSpace(exe) ? null : Path.GetDirectoryName(exe);

        // Keep the mutex while the helper waits; exiting the process releases it.
        var result = UpdateRestart.Schedule(
            exe, argString, directory, Environment.ProcessId, TimeSpan.FromSeconds(120),
            afterUpdate,
            SafeProcessLauncher.TryStartWatchdog,
            SafeProcessLauncher.TryStartAfterExit,
            SafeProcessLauncher.TryStartAfterExitFallback,
            SafeProcessLauncher.TryStartAfterExitPowerShell);

        if (result.Started)
        {
            var logPrefix = afterUpdate ? "Обновление применено" : "Перезапуск подготовлен";
            LogLifecycle(result.UsedFallback
                ? $"{logPrefix}: новая версия будет запущена после выхода " +
                  $"(резервный помощник; основной не сработал: {result.PrimaryError})."
                : $"{logPrefix}: новая версия будет запущена после выхода.");
            return;
        }

        var subject = afterUpdate ? "после обновления" : "с новыми настройками";
        LogLifecycle($"Не удалось запланировать перезапуск {subject}: {result.Error}. " +
                     "Новый exe не запускался — нужен ручной запуск.");
        TryLogCrash(new InvalidOperationException(
            $"Не удалось запланировать перезапуск {subject}: " + result.Error));
        reporter?.ReportMessage($"Не удалось перезапустить Bridge {subject}: " + result.Error,
            null, "update", "restart");

        // No modal dialog while the window is closing: the update is already on
        // disk, so a silent close means the user simply starts the new exe next
        // time (or Windows autostart does). The reason is in both journals.
    }

    private static string QuoteArgument(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "\"\"";
        var needsQuotes = value.Any(ch =>
            char.IsWhiteSpace(ch) || ch == '"' || "&|<>^".IndexOf(ch) >= 0);
        return needsQuotes ? $"\"{value.Replace("\"", "")}\"" : value;
    }

    /// <summary>Command line for the restarted instance, minus one-shot flags.</summary>
    private static string[] RestartArguments()
    {
        var all = Environment.GetCommandLineArgs();
        if (all.Length <= 1)
            return Array.Empty<string>();

        var result = new List<string>(all.Length - 1);
        for (var i = 1; i < all.Length; i++)
        {
            if (string.Equals(all[i], "--reset-token", StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(all[i]);
        }
        return result.ToArray();
    }

    /// <summary>%APPDATA%\ZnakScanBridge\logs — where lifecycle and crash records go.</summary>
    internal static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ZnakScanBridge",
        "logs");

    /// <summary>
    /// User-facing error text. An exception with an empty Message used to show a blank
    /// dialog; fall back to the full type name and the first lines of ToString().
    /// </summary>
    internal static string DescribeError(Exception? ex, int maxLines = 4, int maxLength = 800)
    {
        if (ex is null)
            return "неизвестная ошибка";

        var type = ex.GetType().FullName ?? ex.GetType().Name;
        var message = (ex.Message ?? string.Empty).Trim();
        if (message.Length > 0)
            return message;

        string body;
        try
        {
            var lines = (ex.ToString() ?? string.Empty)
                .Replace("\r\n", "\n")
                .Split('\n')
                .Take(Math.Max(1, maxLines))
                .Select(line => line.TrimEnd())
                .Where(line => line.Length > 0)
                .ToArray();
            body = string.Join("\n", lines).Trim();
        }
        catch
        {
            body = string.Empty;
        }

        if (body.Length == 0)
            body = type;
        else if (!body.StartsWith(type, StringComparison.Ordinal))
            body = type + "\n" + body;

        if (body.Length > maxLength)
            body = body[..maxLength] + "…";
        return body;
    }

    /// <summary>
    /// Crash record: timestamp, PID, version, OS and the full exception. Built as text
    /// so it can be unit-tested independently of the log directory.
    /// </summary>
    internal static string BuildCrashRecord(Exception ex, DateTimeOffset timestamp)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("ZnakScanBridge crash");
        sb.AppendLine("time: " + timestamp.ToString("O"));
        sb.AppendLine("pid: " + Environment.ProcessId);
        sb.AppendLine("version: " + AppInfo.Version);
        sb.AppendLine("os: " + Environment.OSVersion.VersionString +
                      " (64-bit=" + Environment.Is64BitOperatingSystem + ")");
        sb.AppendLine("net: " + Environment.Version);
        sb.AppendLine("---");
        sb.AppendLine(ex.ToString());
        return sb.ToString();
    }

    private static readonly object LifecycleGate = new();
    private static readonly object CrashGate = new();

    internal static void LogLifecycle(string message, Exception? ex = null)
    {
        try
        {
            var dir = LogDirectory;
            Directory.CreateDirectory(dir);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} LIFECYCLE pid={Environment.ProcessId} " +
                       $"thread={Environment.CurrentManagedThreadId} {message}";
            if (ex is not null)
                line += $" | {ex.GetType().Name}: {ex.Message}\n{ex}";
            lock (LifecycleGate)
            {
                // A previous process may still be flushing the same file during an
                // update restart: retry long enough to lose nothing.
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        File.AppendAllText(Path.Combine(dir, $"bridge-{DateTime.Now:yyyyMMdd}.log"),
                            line + Environment.NewLine, System.Text.Encoding.UTF8);
                        return;
                    }
                    catch (IOException) when (attempt < 4)
                    {
                        Thread.Sleep(200);
                    }
                }
            }
        }
        catch { /* diagnostics must never crash the app */ }
    }

    private static void TryLogCrash(Exception? ex)
    {
        if (ex is null)
            return;

        var stamp = DateTimeOffset.Now;
        string record;
        try
        {
            record = BuildCrashRecord(ex, stamp);
        }
        catch
        {
            record = $"{stamp:O} pid={Environment.ProcessId}\n{ex}\n\n";
        }

        lock (CrashGate)
        {
            var dir = LogDirectory;
            var fileName = $"crash-{stamp:yyyyMMdd}.log";
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, fileName), record + Environment.NewLine,
                        System.Text.Encoding.UTF8);
                    LogLifecycle("Crash recorded: " + fileName);
                    return;
                }
                catch (Exception writeError) when (attempt < 4)
                {
                    _ = writeError;
                    Thread.Sleep(200);
                }
                catch { break; }
            }

            // The AppData log may be locked by the exiting instance: keep a copy in %TEMP%.
            try
            {
                var fallback = Path.Combine(Path.GetTempPath(),
                    $"ZnakScanBridge-crash-{Environment.ProcessId}-{stamp:yyyyMMdd-HHmmss}.log");
                File.AppendAllText(fallback, record + Environment.NewLine, System.Text.Encoding.UTF8);
                LogLifecycle("Crash recorded (fallback): " + fallback);
            }
            catch { /* nothing else we can do */ }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private static void AttachToParentConsole()
    {
        try
        {
            if (AttachConsole(-1))
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                Console.SetOut(stdout);
                var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                Console.SetError(stderr);
            }
        }
        catch { /* no console */ }
    }
}
