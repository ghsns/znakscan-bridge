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

    private static int ShowScanKey(CliOptions cli)
    {
        try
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
                MessageBox.Show("Непредвиденная ошибка:\n\n" + e.Exception.Message +
                                "\n\nПодробности записаны в журнал.",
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
                RestartAfterUpdate(mutex, tray.RestartArguments ?? RestartArguments(), app.Errors);

            return 0;
        }
        catch (Exception ex)
        {
            LogLifecycle("RunGui: fatal", ex);
            TryLogCrash(ex);
            MessageBox.Show("Не удалось запустить " + AppInfo.Title + ":\n\n" + ex.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }

    /// <summary>
    /// The exe was replaced on exit: release the single-instance mutex and start the
    /// new build. Waits for the file to settle, falls back to ShellExecuteW, and never
    /// throws — the update is already applied, so the user can start the app manually.
    /// </summary>
    private static void RestartAfterUpdate(Mutex mutex, string[] arguments, ErrorReporter? reporter)
    {
        try { mutex.ReleaseMutex(); } catch { /* not owned */ }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            LogLifecycle("Не удалось перезапустить: неизвестен путь к exe.");
            reporter?.ReportMessage("Не удалось перезапустить: неизвестен путь к exe.",
                null, "update", "restart");
            return;
        }

        var argString = arguments.Length == 0
            ? null
            : string.Join(' ', arguments.Select(QuoteArgument));

        if (SafeProcessLauncher.TryStart(
                exe, argString, Path.GetDirectoryName(exe), TimeSpan.FromSeconds(20), out var error))
        {
            LogLifecycle("Обновление применено: запущена новая версия.");
            return;
        }

        LogLifecycle($"Не удалось перезапустить Bridge после обновления: {error}");
        reporter?.ReportMessage("Не удалось перезапустить Bridge после обновления: " + error,
            null, "update", "restart");
        try
        {
            MessageBox.Show(
                "Обновление установлено, но не удалось запустить новую версию автоматически.\n\n" +
                "Запустите " + AppInfo.Title + " вручную.\n\n" + error,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch { /* exiting anyway */ }
    }

    private static string QuoteArgument(string value) =>
        value.Contains(' ') || value.Contains('"')
            ? $"\"{value.Replace("\"", "")}\""
            : value;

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

    private static readonly object LifecycleGate = new();

    private static void LogLifecycle(string message, Exception? ex = null)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ZnakScanBridge",
                "logs");
            Directory.CreateDirectory(dir);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} LIFECYCLE pid={Environment.ProcessId} " +
                       $"thread={Environment.CurrentManagedThreadId} {message}";
            if (ex is not null)
                line += $" | {ex.GetType().Name}: {ex.Message}\n{ex}";
            lock (LifecycleGate)
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        File.AppendAllText(Path.Combine(dir, $"bridge-{DateTime.Now:yyyyMMdd}.log"),
                            line + Environment.NewLine, System.Text.Encoding.UTF8);
                        return;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        Thread.Sleep(20);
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
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ZnakScanBridge",
                "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:O} {ex}\n\n");
            LogLifecycle("Crash recorded", ex);
        }
        catch { /* ignore */ }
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
