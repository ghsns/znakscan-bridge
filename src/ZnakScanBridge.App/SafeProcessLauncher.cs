using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ZnakScanBridge.App;

/// <summary>
/// Starts a freshly replaced exe safely: waits until the file is complete and readable,
/// then tries the managed launcher and falls back to a Win32 <c>ShellExecuteW</c> call
/// (which does not depend on System.Diagnostics.Process being loadable in single-file).
/// Never throws.
/// </summary>
internal static class SafeProcessLauncher
{
    private const int SW_SHOWNORMAL = 1;
    private const int SW_HIDE = 0;

    /// <summary>Prefix of the batch files used by the deferred restart helpers.</summary>
    internal const string RestartScriptPrefix = "znakscan-restart-";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ShellExecuteW(
        IntPtr hwnd, string? lpOperation, string lpFile, string? lpParameters, string? lpDirectory, int nShowCmd);

    [DllImport("kernel32.dll")]
    private static extern int GetOEMCP();

    /// <summary>
    /// Waits for a stable, readable PE file: size and mtime unchanged, "MZ" header,
    /// open for read. Covers antivirus scanning/partial replacement.
    /// </summary>
    public static bool WaitForReady(string path, TimeSpan timeout, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "путь к exe не задан";
            return false;
        }

        var deadline = DateTime.UtcNow + timeout;
        var delays = new[] { 500, 1000, 2000, 3000, 5000 };
        foreach (var delay in delays)
        {
            if (IsReady(path, out error))
                return true;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            Thread.Sleep((int)Math.Min(delay, remaining.TotalMilliseconds));
        }

        error ??= "файл не готов к запуску";
        return false;
    }

    private static bool IsReady(string path, out string? error)
    {
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "файл не найден";
                return false;
            }

            if (info.Length < 1024)
            {
                error = "файл ещё не записан";
                return false;
            }

            var length = info.Length;
            var ticks = info.LastWriteTimeUtc.Ticks;

            // Must be readable right now (antivirus may hold an exclusive lock).
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.Read, 4096, FileOptions.SequentialScan))
            {
                var header = new byte[2];
                if (stream.Read(header, 0, 2) < 2 || header[0] != 0x4D || header[1] != 0x5A)
                {
                    error = "файл не является exe (нет заголовка MZ)";
                    return false;
                }
            }

            Thread.Sleep(150);
            info.Refresh();
            if (!info.Exists || info.Length != length || info.LastWriteTimeUtc.Ticks != ticks)
            {
                error = "файл ещё изменяется";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Starts the exe; returns false with a reason instead of throwing.</summary>
    public static bool TryStart(
        string exePath, string? arguments, string? workingDirectory, TimeSpan readinessTimeout, out string? error)
    {
        error = null;
        try
        {
            // Lambdas, not method groups: the reference to TryManaged lives inside the
            // lambda body, so it is resolved when TryStartCore invokes it - within its
            // try/catch - not while building the arguments here.
            return TryStartCore(
                exePath, arguments, workingDirectory, readinessTimeout,
                IsManagedProcessAvailable,
                static (string exe, string? args, string? dir, out string? err) =>
                    TryManaged(exe, args, dir, out err),
                static (string exe, string? args, string? dir, out string? err) =>
                    TryShellExecute(exe, args, dir, out err),
                out error);
        }
        catch (Exception ex)
        {
            // Last line of defence; the file was not confirmed ready here, so do not
            // start it blindly. Report and let the caller show the manual-start text.
            error = DescribeStartFailure(ex);
            return false;
        }
    }

    /// <summary>A start attempt (managed or shell); injectable so tests can simulate a JIT failure.</summary>
    internal delegate bool StartAttempt(
        string exePath, string? arguments, string? workingDirectory, out string? error);

    /// <summary>
    /// Testable core of <see cref="TryStart"/>. The managed attempt is guarded here, at
    /// the call site, because that is where a JIT failure surfaces: when the runtime
    /// compiles <c>TryManaged</c> it resolves every member reference in its body before
    /// executing the first instruction, so a <c>Type.GetType</c> check inside the method
    /// cannot protect it. A missing <c>System.Diagnostics.Process</c> assembly therefore
    /// throws <see cref="FileNotFoundException"/> out of the call itself; catching it
    /// here keeps the fallback to ShellExecute alive.
    /// </summary>
    internal static bool TryStartCore(
        string exePath, string? arguments, string? workingDirectory, TimeSpan readinessTimeout,
        Func<bool> managedAvailable, StartAttempt managed, StartAttempt shell, out string? error)
    {
        error = null;
        bool ready;
        try
        {
            ready = WaitForReady(exePath, readinessTimeout, out error);
        }
        catch (Exception ex)
        {
            // Invalid path characters, a too-long path, etc.: report instead of throwing.
            error = DescribeStartFailure(ex);
            return false;
        }

        if (!ready)
            return false;

        string? managedError;
        try
        {
            if (!managedAvailable())
            {
                managedError = "System.Diagnostics.Process недоступен";
            }
            else if (managed(exePath, arguments, workingDirectory, out var startedError))
            {
                return true;
            }
            else
            {
                managedError = startedError;
            }
        }
        catch (Exception ex)
        {
            // FileNotFoundException / FileLoadException / TypeLoadException from the
            // JIT, plus anything else the managed path may throw. Never propagate: the
            // process is exiting and must still try ShellExecute.
            managedError = DescribeStartFailure(ex);
        }

        string? shellError;
        try
        {
            if (shell(exePath, arguments, workingDirectory, out var startedError))
                return true;
            shellError = startedError;
        }
        catch (Exception ex)
        {
            shellError = DescribeStartFailure(ex);
        }

        error = string.IsNullOrWhiteSpace(shellError) ? managedError : shellError;
        return false;
    }

    /// <summary>
    /// True when the single-file bundle can load <c>System.Diagnostics.Process</c>.
    /// Deliberately kept in its own method that references the assembly only by *name*:
    /// no <c>Process</c>/<c>ProcessStartInfo</c> tokens, so this method always JITs even
    /// when the assembly is missing. Callers must still catch around the actual
    /// <c>TryManaged</c> call - the check narrows the window but cannot close it.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool IsManagedProcessAvailable()
    {
        try
        {
            var process = Type.GetType(
                "System.Diagnostics.Process, System.Diagnostics.Process", throwOnError: false);
            var startInfo = Type.GetType(
                "System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process", throwOnError: false);
            return process is not null && startInfo is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string DescribeStartFailure(Exception ex)
    {
        var text = $"{ex.GetType().Name}: {ex.Message}";
        if (ex is FileNotFoundException notFound && !string.IsNullOrWhiteSpace(notFound.FileName))
            text += $" (не найден: {notFound.FileName})";
        return text;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool TryManaged(string exePath, string? arguments, string? workingDirectory, out string? error)
    {
        error = null;
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
            };
            if (!string.IsNullOrWhiteSpace(arguments))
                info.Arguments = arguments;

            var process = Process.Start(info);
            if (process is null)
            {
                error = "Process.Start вернул null";
                return false;
            }

            process.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool TryShellExecute(string exePath, string? arguments, string? workingDirectory, out string? error)
    {
        error = null;
        try
        {
            var result = (long)ShellExecuteW(
                IntPtr.Zero, null, exePath,
                string.IsNullOrWhiteSpace(arguments) ? null : arguments,
                string.IsNullOrWhiteSpace(workingDirectory) ? Path.GetDirectoryName(exePath) : workingDirectory,
                SW_SHOWNORMAL);
            if (result > 32)
                return true;

            error = $"ShellExecuteW: {result}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Starts <paramref name="exePath"/> only after process <paramref name="waitPid"/>
    /// has exited. The current process is usually that PID: starting the new exe from a
    /// still-shutting-down instance races with its config/log/mutex handles — the new
    /// instance sees <c>createdNew=false</c> and exits without a window, while the
    /// update leaves "*.exe.old" behind.
    ///
    /// A small hidden .cmd helper is written to %TEMP%, started through
    /// <c>cmd.exe /c</c> with <c>SW_HIDE</c> (no console window, no dependency on
    /// System.Diagnostics.Process), waits up to <paramref name="timeout"/> for the PID
    /// to disappear, then runs <c>start "" "&lt;exe&gt;" &lt;args&gt;</c> and deletes itself.
    /// Returns false with a reason instead of throwing; the caller then tries
    /// <see cref="TryStartAfterExitFallback"/> and must not start the exe directly.
    /// </summary>
    public static bool TryStartAfterExit(
        string exePath, string? arguments, string? workingDirectory, int waitPid,
        TimeSpan timeout, out string? error)
    {
        if (!ValidateDeferred(exePath, waitPid, out error))
            return false;

        // The installer has just moved the file into place; make sure it is complete
        // and readable before the helper is created (antivirus may hold it briefly).
        if (!WaitForReady(exePath, TimeSpan.FromSeconds(5), out error))
            return false;

        return StartHelper(exePath, arguments, workingDirectory, waitPid, timeout,
            Path.GetTempPath(), launchThroughCmdExe: true, out error);
    }

    /// <summary>
    /// Second, independent way to schedule the restart when the primary helper could not
    /// be created or started. The same waiting .cmd is written next to the exe (falls
    /// back to %TEMP% when that folder is read-only) and started by <c>ShellExecuteW</c>
    /// with the "open" verb on the script file itself — <c>cmd.exe</c> is not involved,
    /// so a missing or blocked ComSpec does not break this path. Returns false with a
    /// reason instead of throwing; the caller must not start the exe directly.
    /// </summary>
    public static bool TryStartAfterExitFallback(
        string exePath, string? arguments, string? workingDirectory, int waitPid,
        TimeSpan timeout, out string? error)
    {
        if (!ValidateDeferred(exePath, waitPid, out error))
            return false;

        // The program folder is read-only in Program Files: try it first, then %TEMP%.
        var exeDirectory = Path.GetDirectoryName(exePath);
        string? nearError = null;
        if (!string.IsNullOrWhiteSpace(exeDirectory) && Directory.Exists(exeDirectory))
        {
            if (StartHelper(exePath, arguments, workingDirectory, waitPid, timeout,
                    exeDirectory, launchThroughCmdExe: false, out nearError))
            {
                error = null;
                return true;
            }
        }

        if (StartHelper(exePath, arguments, workingDirectory, waitPid, timeout,
                Path.GetTempPath(), launchThroughCmdExe: false, out var tempError))
        {
            error = null;
            return true;
        }

        error = "рядом с exe: " + (nearError ?? "папка недоступна") +
                "; %TEMP%: " + tempError;
        return false;
    }

    /// <summary>
    /// Third, PowerShell-based deferral for locked-down servers. The two .cmd
    /// helpers depend on <c>cmd.exe</c>, <c>tasklist</c> and <c>find</c>; where
    /// they are missing or blocked the update lands but nothing starts. This path
    /// sends an <c>-EncodedCommand</c> script (no quoting, no .cmd file):
    /// <c>Wait-Process</c> for the current PID, then <c>Start-Process</c> the new
    /// exe. Started through <c>ShellExecuteW</c> so the bundled app never needs
    /// <c>System.Diagnostics.Process</c> for it.
    /// </summary>
    public static bool TryStartAfterExitPowerShell(
        string exePath, string? arguments, string? workingDirectory, int waitPid,
        TimeSpan timeout, out string? error)
    {
        if (!ValidateDeferred(exePath, waitPid, out error))
            return false;

        if (!WaitForReady(exePath, TimeSpan.FromSeconds(5), out error))
            return false;

        var directory = string.IsNullOrWhiteSpace(workingDirectory)
            ? Path.GetDirectoryName(exePath)
            : workingDirectory;
        var seconds = Math.Max(1, (int)timeout.TotalSeconds);

        static string Ps(string value) => value.Replace("'", "''");

        var script = new StringBuilder();
        script.Append("$p=").Append(waitPid.ToString(CultureInfo.InvariantCulture)).Append(';');
        script.Append("try{Wait-Process -Id $p -Timeout ")
              .Append(seconds.ToString(CultureInfo.InvariantCulture))
              .Append(" -ErrorAction SilentlyContinue}catch{};");
        // The mutex is released when this process really exits; a short pause
        // also lets the config/log handles close under a slow antivirus scan.
        script.Append("Start-Sleep -Milliseconds 700;");
        script.Append("Start-Process -FilePath '").Append(Ps(exePath)).Append('\'');
        if (!string.IsNullOrWhiteSpace(directory))
            script.Append(" -WorkingDirectory '").Append(Ps(directory)).Append('\'');
        if (!string.IsNullOrWhiteSpace(arguments))
            script.Append(" -ArgumentList '").Append(Ps(arguments)).Append('\'');
        script.Append(';');

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
        var parameters = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encoded;
        var result = (long)ShellExecuteW(IntPtr.Zero, "open", "powershell.exe", parameters, null, SW_HIDE);
        if (result > 32)
        {
            error = null;
            return true;
        }

        error = $"ShellExecuteW(powershell.exe): {result}";
        return false;
    }

    /// <summary>
    /// Preferred restart path: start the freshly installed exe in its hidden
    /// <c>--restart-watchdog &lt;pid&gt;</c> mode. That instance waits for this
    /// process to exit and then starts the real one, so the restart depends on
    /// neither cmd/tasklist/find nor PowerShell. Launched through
    /// <c>ShellExecuteW</c> only; the bundled app never touches
    /// <c>System.Diagnostics.Process</c> here.
    /// </summary>
    public static bool TryStartWatchdog(
        string exePath, string? arguments, string? workingDirectory, int waitPid,
        TimeSpan timeout, out string? error)
    {
        if (!ValidateDeferred(exePath, waitPid, out error))
            return false;

        if (!WaitForReady(exePath, TimeSpan.FromSeconds(5), out error))
            return false;

        var encoded = string.IsNullOrWhiteSpace(arguments)
            ? ""
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(arguments));
        var parameters = "--restart-watchdog " + waitPid.ToString(CultureInfo.InvariantCulture) +
                         (encoded.Length > 0 ? " --restart-args " + encoded : "");
        var directory = string.IsNullOrWhiteSpace(workingDirectory)
            ? Path.GetDirectoryName(exePath)
            : workingDirectory;

        var result = (long)ShellExecuteW(IntPtr.Zero, "open", exePath, parameters, directory, SW_HIDE);
        if (result > 32)
        {
            error = null;
            return true;
        }

        error = $"ShellExecuteW(watchdog): {result}";
        return false;
    }

    private static bool ValidateDeferred(string exePath, int waitPid, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            error = "путь к exe не задан";
            return false;
        }

        if (waitPid <= 0)
        {
            error = "не задан PID процесса, завершения которого нужно ждать";
            return false;
        }

        if (!File.Exists(exePath))
        {
            error = $"файл не найден: {Path.GetFileName(exePath)}";
            return false;
        }

        return true;
    }

    private static bool StartHelper(
        string exePath, string? arguments, string? workingDirectory, int waitPid,
        TimeSpan timeout, string scriptDirectory, bool launchThroughCmdExe, out string? error)
    {
        error = null;
        string? script = null;
        try
        {
            // A previous helper normally deletes itself; remove leftovers if it could not.
            CleanupStaleScripts(scriptDirectory, TimeSpan.FromHours(1));

            script = Path.Combine(scriptDirectory,
                RestartScriptPrefix + waitPid.ToString(CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N") + ".cmd");
            File.WriteAllBytes(script,
                EncodeScript(BuildRestartScript(exePath, arguments, waitPid, timeout)));

            var directory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetDirectoryName(exePath)
                : workingDirectory;

            long result;
            if (launchThroughCmdExe)
            {
                var command = Environment.GetEnvironmentVariable("ComSpec");
                if (string.IsNullOrWhiteSpace(command) || !File.Exists(command))
                    command = Path.Combine(Environment.SystemDirectory, "cmd.exe");

                // cmd /c ""path"" — the doubled quotes are required when the batch path
                // contains spaces (cmd strips the outer pair, the inner pair stays).
                var parameters = $"/c \"\"{script}\"\"";
                result = (long)ShellExecuteW(
                    IntPtr.Zero, null, command, parameters, directory, SW_HIDE);
                if (result > 32)
                    return true;

                error = $"ShellExecuteW(cmd.exe): {result}";
            }
            else
            {
                // Let the shell start the .cmd through its association: a different
                // code path from cmd.exe /c, so the two attempts fail independently.
                result = (long)ShellExecuteW(
                    IntPtr.Zero, "open", script, null, directory, SW_HIDE);
                if (result > 32)
                    return true;

                error = $"ShellExecuteW(open .cmd): {result}";
            }

            TryDelete(script);
            script = null;
            return false;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            if (script is not null)
                TryDelete(script);
            return false;
        }
    }

    /// <summary>
    /// Builds the helper batch file. Pure text (no filesystem access) so it can be
    /// unit-tested: waits for the PID, launches the exe with <c>start</c>, deletes itself.
    /// </summary>
    internal static string BuildRestartScript(string exePath, string? arguments, int waitPid, TimeSpan timeout)
    {
        // One check per second, so the attempt count is the timeout in seconds.
        var maxWait = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
        var startLine = "start \"\" " + QuoteForCmd(exePath);
        if (!string.IsNullOrWhiteSpace(arguments))
            startLine += " " + arguments.Replace("%", "%%", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.Append("@echo off\r\n");
        sb.Append("setlocal\r\n");
        sb.Append("set \"WAIT_PID=").Append(waitPid.ToString(CultureInfo.InvariantCulture)).Append("\"\r\n");
        sb.Append("set /a __waited=0 >nul\r\n");
        sb.Append(":wait\r\n");
        // The /FI filter returns only the exact PID, so a plain substring search cannot
        // confuse 1234 with 11234. The localized "no tasks" message has no digits.
        sb.Append("tasklist /FI \"PID eq %WAIT_PID%\" /NH 2>nul | find \"%WAIT_PID%\" >nul\r\n");
        sb.Append("if errorlevel 1 goto launch\r\n");
        sb.Append("set /a __waited+=1 >nul\r\n");
        sb.Append("if %__waited% GEQ ").Append(maxWait.ToString(CultureInfo.InvariantCulture))
            .Append(" goto launch\r\n");
        sb.Append("ping -n 2 127.0.0.1 >nul\r\n");
        sb.Append("goto wait\r\n");
        sb.Append(":launch\r\n");
        sb.Append(startLine).Append("\r\n");
        // (goto) resets the batch parser and releases the file handle in most cases;
        // the launcher also removes leftovers on the next start if deletion fails.
        sb.Append("(goto) 2>nul & del /f /q \"%~f0\" >nul 2>&1\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Writes the script in the OEM code page cmd.exe reads batch files with (Cyrillic
    /// paths survive on ru-RU). If the text cannot be represented there, falls back to
    /// UTF-8 and switches the console code page on the first line.
    /// </summary>
    private static byte[] EncodeScript(string script)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var oem = Encoding.GetEncoding(GetOEMCP(),
                EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
            var bytes = oem.GetBytes(script);
            if (oem.GetString(bytes) == script)
                return bytes;
        }
        catch
        {
            // Unknown code page or a character outside it: use the UTF-8 variant.
        }

        return new UTF8Encoding(false).GetBytes("@chcp 65001>nul\r\n" + script);
    }

    private static string QuoteForCmd(string value) =>
        "\"" + value.Replace("%", "%%", StringComparison.Ordinal) + "\"";

    private static void CleanupStaleScripts(string directory, TimeSpan olderThan)
    {
        try
        {
            var cutoff = DateTime.UtcNow - olderThan;
            foreach (var file in Directory.EnumerateFiles(directory, RestartScriptPrefix + "*.cmd"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch
                {
                    // In use by a running helper or blocked by antivirus.
                }
            }
        }
        catch
        {
            // Cleanup is best effort only.
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
