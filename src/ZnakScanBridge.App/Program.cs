using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var cli = CliOptions.Parse(args);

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
            var config = new ConfigStore(location.ConfigPath).Load();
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

    private static int ShowScanKey(CliOptions cli)
    {        try
        {
            var config = new ConfigStore(cli.ConfigPath).Load();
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
        AppConfig config;
        try
        {
            config = new ConfigStore(cli.ConfigPath).Load();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось прочитать настройки " + AppInfo.Title + ":\n\n" + ex.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        var added = 0;
        var problems = new List<string>();
        foreach (var file in cli.TaskFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var result = TaskInbox.Send(file, config.InDir);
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

        if (!IsInstanceRunning())
            StartBridge(cli);

        return 0;
    }

    private static bool IsInstanceRunning()
    {
        try
        {
            using var existing = Mutex.OpenExisting(AppInfo.MutexName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void StartBridge(CliOptions cli)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
                return;

            var arguments = string.IsNullOrWhiteSpace(cli.ConfigPath)
                ? null
                : $"--config \"{cli.ConfigPath}\"";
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
            Console.WriteLine($"{AppInfo.Title} {AppInfo.Version} — headless");
            using var app = new AppBootstrap(cli);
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
        using var mutex = new Mutex(true, AppInfo.MutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(AppInfo.ShowEventName);
                existing.Set();
            }
            catch
            {
                // First instance may still be starting; nothing else to do.
            }
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetDefaultFont(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont);

        LogLifecycle("RunGui: enter");
        Application.ApplicationExit += (_, _) => LogLifecycle("ApplicationExit: message loop ended");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => LogLifecycle("ProcessExit: process is exiting");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        try
        {
            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppInfo.ShowEventName);
            using var app = new AppBootstrap(cli);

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
    /// The exe was replaced on exit (or a portable switch asks for a restart). The new
    /// build is started by a hidden helper that waits for this PID to exit. The new exe
    /// is never started from the live process: it would hit the single-instance mutex
    /// (<c>createdNew=false</c>), exit silently, and the log would still claim success —
    /// that is the field report «не запускается после обновления». When no helper can be
    /// scheduled the user is told to start the exe manually and the reason goes to the
    /// journal and crash log.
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
            SafeProcessLauncher.TryStartAfterExit,
            SafeProcessLauncher.TryStartAfterExitFallback);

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

        try
        {
            MessageBox.Show(
                (result.UserMessage ?? UpdateRestart.ManualMessage(exe, result.Error, afterUpdate)) +
                "\n\nЖурнал: " + Path.Combine(LogDirectory, "bridge-*.log") +
                "\nЖурнал сбоев: " + Path.Combine(LogDirectory, "crash-*.log"),
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch { /* exiting anyway */ }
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

    private static void LogLifecycle(string message, Exception? ex = null)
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
