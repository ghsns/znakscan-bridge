using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ZnakScanBridge.App;

/// <summary>
/// Hidden mode of the freshly installed exe: it is started by the old process
/// before that process exits, waits for its PID to disappear, and then starts the
/// real instance.
///
/// Unlike the .cmd / PowerShell helpers this path uses the new exe itself, so it
/// cannot fail because <c>cmd.exe</c>, <c>tasklist</c>, <c>find</c> or PowerShell
/// are missing or blocked (field report: the update landed, the old window closed
/// and nothing started). The mode is handled before the single-instance guard and
/// never touches config, logs or the mutex.
/// </summary>
internal static class RestartWatchdog
{
    private const string PidFlag = "--restart-watchdog";
    private const string ArgsFlag = "--restart-args";
    private const uint Synchronize = 0x00100000;
    private const uint Infinite = 0xFFFFFFFF;
    private const int SwShowNormal = 1;
    private const int WaitTimeoutMs = 120_000;
    private const int StartAttempts = 3;
    private const int AliveCheckMs = 4_000;
    private const int ExitGraceMs = 700;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ShellExecuteW(
        IntPtr hwnd, string? operation, string file, string? parameters, string? directory, int show);

    /// <summary>
    /// Returns true when the command line is the watchdog mode; the caller must
    /// return <paramref name="exitCode"/> without any UI or config work.
    /// </summary>
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        var flagIndex = Array.FindIndex(args, a => string.Equals(a, PidFlag, StringComparison.OrdinalIgnoreCase));
        if (flagIndex < 0)
            return false;

        if (flagIndex + 1 >= args.Length || !int.TryParse(args[flagIndex + 1], out var waitPid) || waitPid <= 0)
        {
            exitCode = 2;
            return true;
        }

        string? forwarded = null;
        var argsIndex = Array.FindIndex(args, a => string.Equals(a, ArgsFlag, StringComparison.OrdinalIgnoreCase));
        if (argsIndex >= 0 && argsIndex + 1 < args.Length)
        {
            try { forwarded = Encoding.UTF8.GetString(Convert.FromBase64String(args[argsIndex + 1])); }
            catch { forwarded = null; }
        }

        exitCode = Run(waitPid, forwarded);
        return true;
    }

    private static int Run(int waitPid, string? arguments)
    {
        Log($"watchdog: start, waiting for pid {waitPid}");
        if (!WaitExit(waitPid, WaitTimeoutMs))
            Log($"watchdog: pid {waitPid} did not exit within {WaitTimeoutMs / 1000} s, starting anyway");

        Thread.Sleep(ExitGraceMs);

        var exe = Environment.ProcessPath ?? Application.ExecutablePath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            Log("watchdog: exe path is unknown");
            return 1;
        }

        var directory = Path.GetDirectoryName(exe);
        var parameters = string.IsNullOrWhiteSpace(arguments) ? null : arguments;

        for (var attempt = 1; attempt <= StartAttempts; attempt++)
        {
            Log($"watchdog: start attempt {attempt}: {exe}");
            var result = (long)ShellExecuteW(IntPtr.Zero, "open", exe, parameters, directory, SwShowNormal);
            if (result <= 32)
                Log($"watchdog: ShellExecuteW failed ({result})");

            Thread.Sleep(AliveCheckMs);
            if (IsRunning(exe))
            {
                Log("watchdog: new instance is running");
                return 0;
            }

            Log("watchdog: new instance is not running yet");
        }

        Log("watchdog: all attempts failed");
        return 1;
    }

    private static bool WaitExit(int processId, int timeoutMs)
    {
        var handle = OpenProcess(Synchronize, false, processId);
        if (handle == IntPtr.Zero)
            return true; // already gone

        try
        {
            return WaitForSingleObject(handle, (uint)timeoutMs) != 0x00000102; // WAIT_TIMEOUT
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool IsRunning(string exePath)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(exePath);
            var current = Environment.ProcessId;
            return Process.GetProcessesByName(name).Any(p =>
            {
                try { return p.Id != current; }
                catch { return false; }
            });
        }
        catch (Exception ex)
        {
            // The bundled Process API can be unavailable on exotic setups: never
            // pile up retries, the exe was launched and that is the best check.
            Log("watchdog: process check failed: " + ex.GetType().Name + ": " + ex.Message);
            return true;
        }
    }

    private static void Log(string message)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "znakscan-restart-watchdog.log");
            File.AppendAllText(path,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                Encoding.UTF8);
        }
        catch
        {
            // Diagnostics only: never fail the restart because of the log.
        }
    }
}
