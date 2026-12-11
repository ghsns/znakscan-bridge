using System.Diagnostics;

namespace ZnakScanBridge.App;

/// <summary>
/// Pre-flight check before an update replaces the running exe: the downloaded
/// binary must actually start and answer <c>--health</c> (exit code 0), without
/// config, mutex or UI. A broken build, a blocked file or a missing runtime
/// therefore never replaces a working exe — the update stays pending.
/// </summary>
internal static class UpdateProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static bool CanRun(string exePath)
    {
        try
        {
            var info = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("--health");

            using var process = Process.Start(info);
            if (process is null)
                return false;

            if (!process.WaitForExit((int)Timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
