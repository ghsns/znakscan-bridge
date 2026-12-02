using System.Diagnostics;
using System.Runtime.InteropServices;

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ShellExecuteW(
        IntPtr hwnd, string? lpOperation, string lpFile, string? lpParameters, string? lpDirectory, int nShowCmd);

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
        if (!WaitForReady(exePath, readinessTimeout, out error))
            return false;

        if (TryManaged(exePath, arguments, workingDirectory, out var managedError))
            return true;

        if (TryShellExecute(exePath, arguments, workingDirectory, out var shellError))
            return true;

        error = string.IsNullOrWhiteSpace(shellError) ? managedError : shellError;
        return false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool TryManaged(string exePath, string? arguments, string? workingDirectory, out string? error)
    {
        error = null;
        try
        {
            // If the single-file bundle cannot load System.Diagnostics.Process, skip
            // straight to ShellExecute instead of provoking a FileNotFoundException.
            if (Type.GetType("System.Diagnostics.Process, System.Diagnostics.Process", throwOnError: false) is null)
            {
                error = "System.Diagnostics.Process недоступен";
                return false;
            }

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
}
