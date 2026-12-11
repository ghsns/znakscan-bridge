using System.Security.AccessControl;
using System.Security.Principal;

namespace ZnakScanBridge.Core;

/// <summary>
/// Имена, пути и командные строки службы Windows «ZnakScanBridge». Служба ставится
/// из окна одной кнопкой: elevated-помощник вызывает те же <c>sc.exe</c>, что и
/// ручная установка, поэтому конструкции собраны здесь и покрыты тестами.
/// UI и P/Invoke остаются в приложении: этот класс только данные.
/// </summary>
public static class ServiceLayout
{
    /// <summary>Имя службы для SCM и <c>sc.exe</c> (без пробелов).</summary>
    public const string ServiceName = "ZnakScanBridge";

    /// <summary>Отображаемое имя в «Службах» Windows.</summary>
    public const string DisplayName = "ZnakScan Bridge";

    /// <summary>Ежедневная задача «остановить-запустить», чтобы применить обновление.</summary>
    public const string RestartTaskName = "ZnakScan Bridge restart";

    /// <summary>Время ночного перезапуска (локальное время сервера).</summary>
    public const string RestartTaskTime = "04:00";

    /// <summary>Команда ночного перезапуска; обновление применяется при штатной остановке.</summary>
    public const string RestartTaskCommand =
        "cmd /c sc stop ZnakScanBridge & timeout /t 10 & sc start ZnakScanBridge";

    /// <summary>Описание службы в «Службах».</summary>
    public const string Description =
        "Локальный мост между 1С/Excel и телефоном: задания и результаты сканирования. " +
        "Работает до входа в Windows, без окна и трея.";

    /// <summary>Папка данных службы по умолчанию: config.json, очереди, журналы.</summary>
    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ZnakScanBridge");

    /// <summary>config.json службы по умолчанию (его и передаёт binPath).</summary>
    public static string DefaultConfigPath => Path.Combine(DefaultDataDirectory, "config.json");

    /// <summary>
    /// binPath службы: <c>"exe" --service --config "config.json"</c>. Значение
    /// передаётся в <c>sc create</c> как одна строка, поэтому кавычки внутри
    /// экранируются в <see cref="BuildCreateArguments"/>.
    /// </summary>
    public static string BuildBinPath(string exePath, string configPath) =>
        $"\"{exePath}\" --service --config \"{configPath}\"";

    /// <summary>
    /// Аргументы <c>sc.exe create</c>. <c>sc.exe</c> требует пробел после <c>=</c>
    /// и принимает binPath одной quoted-строкой; внутренние кавычки — <c>\"</c>.
    /// </summary>
    public static string BuildCreateArguments(
        string exePath, string configPath, string? displayName = null)
    {
        var binPath = BuildBinPath(exePath, configPath).Replace("\"", "\\\"");
        var name = string.IsNullOrWhiteSpace(displayName) ? DisplayName : displayName.Trim();
        return $"create {ServiceName} binPath= \"{binPath}\" start= auto obj= LocalSystem " +
               $"DisplayName= \"{name}\"";
    }

    /// <summary>Аргументы <c>sc.exe description</c>.</summary>
    public static string BuildDescriptionArguments(string? description = null)
    {
        var text = string.IsNullOrWhiteSpace(description) ? Description : description.Trim();
        return $"description {ServiceName} \"{text}\"";
    }

    /// <summary>
    /// Аргументы <c>sc.exe failure</c>: сброс счётчика раз в сутки и три попытки
    /// перезапуска через 60 секунд. Отдельная <c>SC_ACTION</c> нужна для каждого
    /// сбоя; SCM ограничивает список тремя действиями.
    /// </summary>
    public static string BuildFailureArguments() =>
        $"failure {ServiceName} reset= 86400 " +
        "actions= restart/60000/restart/60000/restart/60000";

    public static string BuildStartArguments() => $"start {ServiceName}";

    public static string BuildStopArguments() => $"stop {ServiceName}";

    public static string BuildDeleteArguments() => $"delete {ServiceName}";

    public static string BuildQueryArguments() => $"query {ServiceName}";

    /// <summary>Аргументы <c>schtasks.exe /Create</c> для ночного перезапуска.</summary>
    public static string BuildRestartTaskCreateArguments() =>
        "/Create /RU SYSTEM /SC DAILY " +
        $"/ST {RestartTaskTime} " +
        $"/TN \"{RestartTaskName}\" " +
        $"/TR \"{RestartTaskCommand}\"";

    /// <summary>Аргументы <c>schtasks.exe /Delete</c> ночной задачи.</summary>
    public static string BuildRestartTaskDeleteArguments() =>
        $"/Delete /TN \"{RestartTaskName}\" /F";

    /// <summary>Аргументы elevated-помощника установки (то, что видит UAC).</summary>
    public static string BuildInstallHelperArguments(string configPath) =>
        $"--install-service --config \"{configPath}\"";

    /// <summary>Аргументы elevated-помощника удаления службы.</summary>
    public const string UninstallHelperArguments = "--uninstall-service";

    /// <summary>Результат подготовки папки данных службы.</summary>
    public sealed record ServiceDirectoryResult(bool Ok, string Path, string Message);

    /// <summary>
    /// Создаёт папку данных службы и закрывает её ACL: SYSTEM и «Администраторы» —
    /// полный доступ, «Пользователи» — никакого (наследование от ProgramData
    /// отключено). LocalSystem читает config.json и пишет журналы, обычный
    /// пользователь — нет. Вызывается elevated-установщиком и при каждом старте
    /// службы (на случай ручной установки).
    /// </summary>
    public static ServiceDirectoryResult EnsureDataDirectory(string? directory = null)
    {
        var path = string.IsNullOrWhiteSpace(directory)
            ? DefaultDataDirectory
            : Path.GetFullPath(directory.Trim().Trim('"'));

        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new ServiceDirectoryResult(false, path, "не удалось создать папку: " + ex.Message);
        }

        if (!OperatingSystem.IsWindows())
            return new ServiceDirectoryResult(false, path, "ACL поддерживается только в Windows");

        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            AddFullControl(security, WellKnownSidType.LocalSystemSid);
            AddFullControl(security, WellKnownSidType.BuiltinAdministratorsSid);
            new DirectoryInfo(path).SetAccessControl(security);

            return new ServiceDirectoryResult(true, path,
                $"папка данных службы: {path} (SYSTEM и Администраторы — полный доступ, остальные — нет)");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or
                                       IdentityNotMappedException or InvalidOperationException or
                                       PlatformNotSupportedException)
        {
            return new ServiceDirectoryResult(false, path, "не удалось установить ACL: " + ex.Message);
        }
    }

    private static void AddFullControl(DirectorySecurity security, WellKnownSidType sidType)
    {
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(sidType, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
    }
}
