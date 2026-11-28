using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ZnakScanBridge.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var cli = CliOptions.Parse(args);

        if (cli.ShowHelp)
        {
            MessageBox.Show(CliOptions.HelpText, "ZnakScan Bridge — параметры",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        if (cli.Error is not null)
        {
            MessageBox.Show(cli.Error + "\n\n" + CliOptions.HelpText, "ZnakScan Bridge",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        if (cli.Headless)
            return RunHeadless(cli);

        return RunGui(cli);
    }

    private static int RunHeadless(CliOptions cli)
    {
        AttachToParentConsole();
        try
        {
            Console.WriteLine($"ZnakScan Bridge {AppInfo.Version} — headless");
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

        ApplicationConfiguration.Initialize();

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            TryLogCrash(e.Exception);
            MessageBox.Show("Непредвиденная ошибка:\n\n" + e.Exception.Message +
                            "\n\nПодробности записаны в журнал.",
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            TryLogCrash(e.ExceptionObject as Exception);

        try
        {
            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppInfo.ShowEventName);
            using var app = new AppBootstrap(cli);
            using var tray = new TrayAppContext(app, cli, showEvent);
            Application.Run(tray);
            return 0;
        }
        catch (Exception ex)
        {
            TryLogCrash(ex);
            MessageBox.Show("Не удалось запустить ZnakScan Bridge:\n\n" + ex.Message,
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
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
