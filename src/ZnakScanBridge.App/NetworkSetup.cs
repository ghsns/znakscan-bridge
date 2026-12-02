using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace ZnakScanBridge.App;

internal sealed record NetworkSetupResult(bool Ok, string Message);

/// <summary>
/// One-time elevated setup: HTTP.sys URL ACL for the wildcard prefix and an inbound
/// firewall rule for the private/domain profiles. The app itself always runs asInvoker.
/// </summary>
internal static class NetworkSetup
{
    public static bool IsAdministrator
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    public static NetworkSetupResult EnsureLanAccess(int port)
    {
        var script = Path.Combine(Path.GetTempPath(), $"ZnakScanBridge-net-{Guid.NewGuid():N}.ps1");
        var log = Path.Combine(Path.GetTempPath(), $"ZnakScanBridge-net-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllText(script, BuildScript(port, log), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            if (!IsAdministrator)
                psi.Verb = "runas";

            using var process = Process.Start(psi);
            if (process is null)
                return new NetworkSetupResult(false, "Не удалось запустить настройку сети.");

            if (!process.WaitForExit(120_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return new NetworkSetupResult(false, "Настройка сети не завершилась за 2 минуты.");
            }

            var details = ReadLogTail(log);
            if (process.ExitCode == 0)
            {
                return new NetworkSetupResult(true,
                    $"Разрешён приём подключений на порту {port} из локальной сети.\n\n" +
                    "Если телефон всё равно не подключается, проверьте, что сеть Wi-Fi отмечена как «Частная», " +
                    "а точка доступа не изолирует клиентов.");
            }

            var hint = process.ExitCode switch
            {
                11 => "Windows не разрешила регистрацию URL (HTTP.sys).",
                12 => "Windows не создала правило брандмауэра.",
                _ => "Настройка прервана или завершилась ошибкой.",
            };

            return new NetworkSetupResult(false,
                $"{hint}\n\nКод: {process.ExitCode}\n{details}\n\n" +
                $"Можно выполнить вручную в PowerShell от администратора:\n" +
                $"netsh http add urlacl url=http://+:{port}/ \"sddl=D:(A;;GX;;;WD)\"\n" +
                $"netsh advfirewall firewall add rule name=\"ZnakScan Bridge ({port})\" dir=in action=allow protocol=TCP localport={port} profile=private,domain");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new NetworkSetupResult(false,
                "Запрос прав администратора отменён. Без него программа работает только на этом компьютере " +
                "(телефон не подключится).");
        }
        catch (Exception ex)
        {
            return new NetworkSetupResult(false, $"Ошибка настройки сети: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(script)) File.Delete(script); } catch { /* ignore */ }
            try { if (File.Exists(log)) File.Delete(log); } catch { /* ignore */ }
        }
    }

    private static string BuildScript(int port, string log)
    {
        var logPath = log.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
            $ErrorActionPreference = 'Continue'
            $log = '{{logPath}}'
            function Write-Log([object]$value) {
                try { Add-Content -LiteralPath $log -Value ([string]$value) -Encoding UTF8 } catch { }
            }
            $ruleName = 'ZnakScan Bridge ({{port}})'
            try {
                Write-Log "port={{port}} admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"

                & netsh http delete urlacl "url=http://+:{{port}}/" 2>&1 | ForEach-Object { Write-Log $_ }
                & netsh http add urlacl "url=http://+:{{port}}/" "sddl=D:(A;;GX;;;WD)" 2>&1 | ForEach-Object { Write-Log $_ }
                if ($LASTEXITCODE -ne 0) { Write-Log "urlacl exit=$LASTEXITCODE"; exit 11 }

                & netsh advfirewall firewall delete rule "name=$ruleName" 2>&1 | ForEach-Object { Write-Log $_ }
                & netsh advfirewall firewall add rule "name=$ruleName" dir=in action=allow protocol=TCP localport={{port}} profile=private,domain 2>&1 | ForEach-Object { Write-Log $_ }
                if ($LASTEXITCODE -ne 0) { Write-Log "firewall exit=$LASTEXITCODE"; exit 12 }

                Write-Log 'ok'
                exit 0
            } catch {
                Write-Log $_
                exit 99
            }
            """;
    }

    private static string ReadLogTail(string path)
    {
        try
        {
            if (!File.Exists(path))
                return "";
            var lines = File.ReadAllLines(path);
            return string.Join("\n", lines.TakeLast(8));
        }
        catch
        {
            return "";
        }
    }
}
