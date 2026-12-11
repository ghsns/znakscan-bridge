using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>Кнопка окна: установить службу или удалить её.</summary>
internal enum BridgeServiceAction
{
    Install,
    Uninstall,
}

/// <summary>
/// Установка и удаление службы Windows. Обычный (трей) процесс только показывает
/// подтверждение и запускает этот же exe через ShellExecuteW("runas",
/// "--install-service ..."); elevated-помощник создаёт папку данных с ACL, вызывает
/// <c>sc.exe</c>, <c>schtasks.exe</c> и показывает результат. MessageBox здесь
/// допустим: помощник работает в интерактивном сеансе пользователя.
/// </summary>
internal static class ServiceInstaller
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(60);
    private const int SwShowNormal = 1;

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceRunning = 0x00000004;

    static ServiceInstaller()
    {
        // sc.exe пишет вывод в OEM-кодировке консоли; без провайдера кириллица
        // в отчёте об ошибке превращается в «?».
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { /* не критично */ }
    }

    /// <summary>Процесс запущен с повышенными правами (UAC).</summary>
    internal static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Понятный отказ, если помощник запустили без UAC (консоль/ярлык).</summary>
    internal static string BuildElevationRequiredMessage(string flag) =>
        $"Для параметра {flag} нужны права администратора.\n\n" +
        "Установка и удаление службы меняет системные настройки (диспетчер служб, " +
        "задачу ночного перезапуска). Запустите программу от имени администратора " +
        "или используйте кнопку в окне «Настройки» — она сама показывает запрос UAC.\n\n" +
        "Ничего не изменено.";

    /// <summary>
    /// Запускает elevated-помощник из обычного процесса. UAC-запрос неизбежен;
    /// при отказе пользователя возвращается false и понятная причина.
    /// </summary>
    internal static bool LaunchElevated(BridgeServiceAction action, out string? error)
    {
        error = null;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            error = "не удалось определить путь к exe";
            return false;
        }

        var arguments = action == BridgeServiceAction.Install
            ? ServiceLayout.BuildInstallHelperArguments(ServiceLayout.DefaultConfigPath)
            : ServiceLayout.UninstallHelperArguments;

        var result = (long)ShellExecuteW(
            IntPtr.Zero, "runas", exe, arguments,
            Path.GetDirectoryName(exe), SwShowNormal);
        if (result > 32)
            return true;

        error = result == 1223
            ? "запрос UAC отменён"
            : $"Windows не запустила помощник (код {result})";
        return false;
    }

    /// <summary>Elevated-помощник: создать службу, ночную задачу и запустить её.</summary>
    internal static int RunInstall(CliOptions cli)
    {
        if (!IsElevated)
            return RefuseElevation("--install-service");

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return ShowFailure("не удалось определить путь к exe", "", null, rolledBack: false);

        var configPath = ResolveServiceConfig(cli);
        var dataDir = Path.GetDirectoryName(configPath) ?? ServiceLayout.DefaultDataDirectory;

        var directory = ServiceLayout.EnsureDataDirectory(dataDir);
        if (!directory.Ok)
            return ShowFailure("папка данных службы", directory.Message, null, rolledBack: false);

        var log = new StringBuilder();
        log.AppendLine("ZnakScan Bridge — установка службы");
        log.AppendLine("exe: " + exe);
        log.AppendLine("config: " + configPath);
        log.AppendLine(directory.Message);
        log.AppendLine();

        // Повторная установка поверх рабочей службы не должна её удалять.
        var query = RunTool("sc.exe", ServiceLayout.BuildQueryArguments());
        if (query.ExitCode == 0)
        {
            MessageBox.Show(
                "Служба уже установлена.\n\n" +
                "Чтобы переустановить её, сначала нажмите «Удалить службу…», затем установите заново.",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        if (!RunScStep("создание службы", ServiceLayout.BuildCreateArguments(exe, configPath), log) ||
            !RunScStep("описание службы", ServiceLayout.BuildDescriptionArguments(), log) ||
            !RunScStep("перезапуск при сбое", ServiceLayout.BuildFailureArguments(), log))
        {
            Rollback(log);
            return ShowFailure("sc.exe", log.ToString(), WriteLogFile(log), rolledBack: true);
        }

        // Ночной перезапуск — часть установки: без него служба не применит
        // обновление без участия пользователя. Ошибка задачи тоже откатывает службу.
        var task = RunTool("schtasks.exe", ServiceLayout.BuildRestartTaskCreateArguments());
        log.AppendLine($"> schtasks.exe {ServiceLayout.BuildRestartTaskCreateArguments()}");
        log.AppendLine(task.Output.TrimEnd());
        if (task.ExitCode != 0)
        {
            log.AppendLine($"ОШИБКА (задача ночного перезапуска): код {task.ExitCode}.");
            Rollback(log);
            return ShowFailure("задача ночного перезапуска", log.ToString(),
                WriteLogFile(log), rolledBack: true);
        }

        if (!RunScStep("запуск службы", ServiceLayout.BuildStartArguments(), log))
        {
            Rollback(log);
            return ShowFailure("sc.exe", log.ToString(), WriteLogFile(log), rolledBack: true);
        }

        // sc start может вернуть 0, а служба тут же упадёт (например, порт занят).
        if (!WaitForServiceState(ServiceRunning, TimeSpan.FromSeconds(30)))
        {
            log.AppendLine("ОШИБКА: служба не перешла в состояние RUNNING за 30 с.");
            Rollback(log);
            return ShowFailure("запуск службы", log.ToString(), WriteLogFile(log), rolledBack: true);
        }

        // В службе нет окна, поэтому ссылка на страницу сопряжения нужна на виду:
        // ярлык на рабочем столе пользователя, который установил службу.
        var shortcutCreated = TryCreateDesktopShortcut(dataDir, log);

        var logPath = WriteLogFile(log);
        var message =
            "Служба установлена и запущена.\n\n" +
            "• Работает от имени LocalSystem до входа в Windows, без окна и трея.\n" +
            "• Папка данных: " + dataDir + "\n" +
            "• Код сопряжения: " + Path.Combine(dataDir, "pairing-code.txt") + "\n" +
            "• QR-код для интернет-режима: дважды щёлкните файл «" + PairingShortcut.FileName + "» в папке данных " + dataDir +
            " (откроется локальная страница с кнопками «Добавить телефон», «Новый код», «Удалить»). " +
            "Ссылка также записана в pairing-url.txt.\n" +
            (shortcutCreated
                ? "• Ярлык «ZnakScan Bridge — сопряжение» добавлен на рабочий стол.\n"
                : "• Ярлык на рабочий стол добавить не удалось — используйте файл из папки данных.\n") +
            "• Телефоны нужно сопрячь заново: у службы отдельный config.json и новая " +
            "конфигурация, старые сопряжения из трея не переносятся.\n" +
            "• Ночной перезапуск для обновлений: ежедневно в " + ServiceLayout.RestartTaskTime + ".\n" +
            "\nПолный вывод команд: " + logPath;

        MessageBox.Show(message, AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }

    /// <summary>
    /// Elevated-помощник: остановить и удалить службу. Отдельно спрашивает,
    /// оставить ли папку данных (в ней config.json и журналы).
    /// </summary>
    internal static int RunUninstall(CliOptions cli)
    {
        if (!IsElevated)
            return RefuseElevation("--uninstall-service");

        var dataDir = ServiceLayout.DefaultDataDirectory;
        var choice = MessageBox.Show(
            "Удалить службу?\n\n" +
            "Служба будет остановлена и удалена, ночная задача перезапуска — тоже.\n\n" +
            "Сохранить папку данных " + dataDir + "?\n" +
            "• «Да» — оставить config.json, журналы и очередь.\n" +
            "• «Нет» — удалить папку данных вместе с настройками.\n" +
            "• «Отмена» — ничего не менять.",
            AppInfo.Title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button1);

        if (choice == DialogResult.Cancel)
            return 0;

        var keepData = choice == DialogResult.Yes;
        var log = new StringBuilder();
        log.AppendLine("ZnakScan Bridge — удаление службы");
        log.AppendLine();

        var query = RunTool("sc.exe", ServiceLayout.BuildQueryArguments());
        var exists = query.ExitCode == 0;
        var stopped = true;
        if (exists)
        {
            RunScStep("остановка службы", ServiceLayout.BuildStopArguments(), log);
            stopped = WaitForServiceStopped(StopTimeout);
            if (!stopped)
                log.AppendLine("ПРЕДУПРЕЖДЕНИЕ: служба не остановилась за " +
                               $"{StopTimeout.TotalSeconds:0} с; удаляем принудительно.");
            RunScStep("удаление службы", ServiceLayout.BuildDeleteArguments(), log);
        }
        else
        {
            log.AppendLine("Служба не найдена (возможно, уже удалена).");
        }

        var task = RunTool("schtasks.exe", ServiceLayout.BuildRestartTaskDeleteArguments());
        log.AppendLine($"> schtasks.exe {ServiceLayout.BuildRestartTaskDeleteArguments()}");
        log.AppendLine(task.Output.TrimEnd());

        DeleteDesktopShortcut(log);

        string dataNote;
        if (!keepData)
        {
            try
            {
                if (Directory.Exists(dataDir))
                {
                    Directory.Delete(dataDir, recursive: true);
                    dataNote = "Папка данных удалена: " + dataDir;
                }
                else
                {
                    dataNote = "Папки данных уже не было: " + dataDir;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                dataNote = "Не удалось удалить папку данных (" + ex.Message + "): " + dataDir;
            }
        }
        else
        {
            dataNote = "Папка данных сохранена: " + dataDir;
        }

        var logPath = WriteLogFile(log);
        MessageBox.Show(
            "Служба удалена" + (exists ? "." : " (служба не была установлена).") + "\n\n" +
            dataNote + "\n\n" +
            "Чтобы снова работать в обычном режиме, запустите МОСТ из меню «Пуск» " +
            "или ярлыка: он займёт порт 8737.\n\n" +
            "Полный вывод команд: " + logPath,
            AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return stopped ? 0 : 1;
    }

    private static int RefuseElevation(string flag)
    {
        var message = BuildElevationRequiredMessage(flag);
        try { Console.Error.WriteLine(message); } catch { /* нет консоли у WinExe */ }
        MessageBox.Show(message, AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return 5;
    }

    private static string ResolveServiceConfig(CliOptions cli)
    {
        if (string.IsNullOrWhiteSpace(cli.ConfigPath))
            return ServiceLayout.DefaultConfigPath;

        var expanded = Environment.ExpandEnvironmentVariables(cli.ConfigPath.Trim().Trim('"'));
        return Path.GetFullPath(expanded);
    }

    /// <summary>
    /// Ярлык на рабочем столе пользователя, установившего службу. Токен и порт
    /// служба пишет при первом старте; ждём их недолго. Если создать не удалось,
    /// установка всё равно успешна: файл «Сопряжение телефона.url» остаётся в
    /// папке данных.
    /// </summary>
    private static bool TryCreateDesktopShortcut(string dataDir, StringBuilder log)
    {
        try
        {
            var tokenPath = Path.Combine(dataDir, "pairing-token.txt");
            string? token = null;
            for (var attempt = 0; attempt < 30 && string.IsNullOrWhiteSpace(token); attempt++)
            {
                if (File.Exists(tokenPath))
                    token = File.ReadAllText(tokenPath).Trim();
                if (string.IsNullOrWhiteSpace(token))
                    Thread.Sleep(500);
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                log.AppendLine("ПРЕДУПРЕЖДЕНИЕ: служба ещё не создала токен страницы сопряжения; ярлык не создан.");
                return false;
            }

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop))
            {
                log.AppendLine("ПРЕДУПРЕЖДЕНИЕ: рабочий стол пользователя не найден; ярлык не создан.");
                return false;
            }

            var port = ReadServicePort(Path.Combine(dataDir, "config.json"));
            var path = Path.Combine(desktop, PairingShortcut.DesktopFileName);
            File.WriteAllText(
                path,
                PairingShortcut.Body($"http://127.0.0.1:{port}/pairing?t={token}"),
                new UTF8Encoding(false));
            log.AppendLine("Ярлык сопряжения на рабочем столе: " + path);
            return true;
        }
        catch (Exception ex)
        {
            log.AppendLine("ПРЕДУПРЕЖДЕНИЕ: не удалось создать ярлык сопряжения: " + ex.Message);
            return false;
        }
    }

    private static int ReadServicePort(string configPath)
    {
        try
        {
            if (File.Exists(configPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(configPath));
                if (document.RootElement.TryGetProperty("port", out var port) &&
                    port.TryGetInt32(out var value) && value is > 0 and < 65536)
                    return value;
            }
        }
        catch
        {
            // Ниже — порт по умолчанию.
        }

        return 8737;
    }

    private static void DeleteDesktopShortcut(StringBuilder log)
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop))
                return;

            var path = Path.Combine(desktop, PairingShortcut.DesktopFileName);
            if (File.Exists(path))
            {
                File.Delete(path);
                log.AppendLine("Ярлык сопряжения удалён с рабочего стола.");
            }
        }
        catch (Exception ex)
        {
            log.AppendLine("ПРЕДУПРЕЖДЕНИЕ: не удалось удалить ярлык с рабочего стола: " + ex.Message);
        }
    }

    private static bool RunScStep(string title, string arguments, StringBuilder log)
    {
        var result = RunTool("sc.exe", arguments);
        log.AppendLine($"> sc.exe {arguments}");
        log.AppendLine(result.Output.TrimEnd());
        if (result.ExitCode == 0)
            return true;

        log.AppendLine($"ОШИБКА ({title}): код {result.ExitCode}.");
        return false;
    }

    /// <summary>Откат: остановить (если успела запуститься), удалить службу и задачу.</summary>
    private static void Rollback(StringBuilder log)
    {
        log.AppendLine();
        log.AppendLine("Откат изменений:");

        var stop = RunTool("sc.exe", ServiceLayout.BuildStopArguments());
        log.AppendLine($"> sc.exe {ServiceLayout.BuildStopArguments()}");
        log.AppendLine(stop.Output.TrimEnd());
        WaitForServiceStopped(TimeSpan.FromSeconds(20));

        var delete = RunTool("sc.exe", ServiceLayout.BuildDeleteArguments());
        log.AppendLine($"> sc.exe {ServiceLayout.BuildDeleteArguments()}");
        log.AppendLine(delete.Output.TrimEnd());

        var task = RunTool("schtasks.exe", ServiceLayout.BuildRestartTaskDeleteArguments());
        log.AppendLine($"> schtasks.exe {ServiceLayout.BuildRestartTaskDeleteArguments()}");
        log.AppendLine(task.Output.TrimEnd());
    }

    private static int ShowFailure(string stage, string output, string? logPath, bool rolledBack)
    {
        var message =
            "Не удалось установить службу: " + stage + ".\n\n" +
            (string.IsNullOrWhiteSpace(output) ? "" : "Вывод команд:\n" + output.Trim() + "\n\n") +
            (rolledBack
                ? "Созданная служба остановлена и удалена; изменений не осталось.\n"
                : "Служба не создавалась; системные настройки не изменены.\n") +
            (string.IsNullOrWhiteSpace(logPath) ? "" : "Полный журнал: " + logPath);

        MessageBox.Show(message, AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        return 1;
    }

    private static string WriteLogFile(StringBuilder log)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(),
                $"ZnakScanBridge-service-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(path, log.ToString(), Encoding.UTF8);
            return path;
        }
        catch
        {
            return "";
        }
    }

    private sealed record ToolResult(int ExitCode, string Output);

    private static ToolResult RunTool(string fileName, string arguments)
    {
        try
        {
            var encoding = OemEncoding();
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
            };
            psi.Arguments = arguments;

            using var process = Process.Start(psi);
            if (process is null)
                return new ToolResult(-1, "не удалось запустить " + fileName);

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)ToolTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return new ToolResult(-1, $"{fileName} не ответил за {ToolTimeout.TotalSeconds:0} с");
            }

            return new ToolResult(process.ExitCode,
                stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new ToolResult(-1, $"не удалось запустить {fileName}: {ex.Message}");
        }
    }

    private static Encoding OemEncoding()
    {
        try
        {
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>Ждёт SERVICE_STOPPED через SCM (без разбора локализованного sc.exe).</summary>
    private static bool WaitForServiceStopped(TimeSpan timeout) =>
        WaitForServiceState(ServiceStopped, timeout, missingIsSuccess: true);

    /// <summary>Ждёт нужного состояния службы через SCM.</summary>
    private static bool WaitForServiceState(uint expected, TimeSpan timeout, bool missingIsSuccess = false)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!TryGetServiceState(out var state))
                return missingIsSuccess;
            if (state == expected)
                return true;
            Thread.Sleep(500);
        }

        return false;
    }

    private static bool TryGetServiceState(out uint state)
    {
        state = 0;
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return false;

        try
        {
            var service = OpenServiceW(scm, ServiceLayout.ServiceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
                return false;

            try
            {
                var size = Marshal.SizeOf<ServiceStatusProcess>();
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, buffer, size, out _))
                        return false;

                    var status = Marshal.PtrToStructure<ServiceStatusProcess>(buffer);
                    state = status.dwCurrentState;
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ShellExecuteW(
        IntPtr hwnd, string operation, string file, string? parameters, string? directory, int showCmd);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(
        IntPtr service, int infoLevel, IntPtr buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
