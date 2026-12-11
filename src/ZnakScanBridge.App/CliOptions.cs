namespace ZnakScanBridge.App;

internal sealed class CliOptions
{
    public string? ConfigPath { get; private set; }
    public string? InDir { get; private set; }
    public string? OutDir { get; private set; }
    public string? ProcessedDir { get; private set; }
    public int? Port { get; private set; }
    public bool? DeleteAfterProcess { get; private set; }
    public bool Headless { get; private set; }
    public bool Minimized { get; private set; }
    public bool ResetToken { get; private set; }
    public bool ShowScanKey { get; private set; }
    /// <summary>Export the scan API address/key for 1С to a JSON file and exit.</summary>
    public bool PrintScanSettings { get; private set; }
    public string? PrintScanSettingsPath { get; private set; }
    public int? RunSeconds { get; private set; }
    public bool ShowHelp { get; private set; }
    public bool Health { get; private set; }
    /// <summary>Запуск в режиме службы Windows (--service; P/Invoke, без UI).</summary>
    public bool Service { get; private set; }
    /// <summary>Elevated-помощник: установить службу и выйти.</summary>
    public bool InstallService { get; private set; }
    /// <summary>Elevated-помощник: остановить и удалить службу.</summary>
    public bool UninstallService { get; private set; }
    /// <summary>Force the data folder next to the exe.</summary>
    public bool Portable { get; private set; }
    /// <summary>Data folder (config/state/logs); config path is derived from it.</summary>
    public string? DataDir { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Files passed by «Отправить → ZnakScan» (one or many selected).</summary>
    public List<string> TaskFiles { get; } = new();

    /// <summary>
    /// Минимальные параметры режима службы. Разбор <c>--service</c> и <c>--config</c>
    /// выполняется до <see cref="Parse"/> (<c>ServiceCommandLine</c>), чтобы служба
    /// не показывала MessageBox и не зависела от UI-настроек.
    /// </summary>
    internal static CliOptions ForService(string? configPath)
    {
        var result = new CliOptions { Service = true };
        if (!string.IsNullOrWhiteSpace(configPath))
            result.ConfigPath = configPath;
        return result;
    }

    public static CliOptions Parse(string[] args)
    {
        var result = new CliOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? value = null;
            var eq = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 0)
            {
                value = arg[(eq + 1)..];
                arg = arg[..eq];
            }

            string? NextValue()
            {
                if (value is not null)
                    return value;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return args[++i];
                return null;
            }

            switch (arg.ToLowerInvariant())
            {
                case "--config":
                    result.ConfigPath = NextValue();
                    break;
                case "--data-dir":
                    result.DataDir = NextValue();
                    if (string.IsNullOrWhiteSpace(result.DataDir))
                        result.Error ??= "Не указана папка для --data-dir";
                    break;
                case "--health":
                    result.Health = true;
                    break;
                case "--portable":
                    result.Portable = true;
                    break;
                case "--in":
                    result.InDir = NextValue();
                    break;
                case "--out":
                    result.OutDir = NextValue();
                    break;
                case "--processed":
                    result.ProcessedDir = NextValue();
                    break;
                case "--port":
                    if (int.TryParse(NextValue(), out var port))
                        result.Port = port;
                    else
                        result.Error = "Некорректный --port";
                    break;
                case "--delete-after-process":
                    result.DeleteAfterProcess = true;
                    break;
                case "--keep-processed":
                    result.DeleteAfterProcess = false;
                    break;
                case "--headless":
                    result.Headless = true;
                    break;
                case "--service":
                    result.Service = true;
                    break;
                case "--install-service":
                    result.InstallService = true;
                    break;
                case "--uninstall-service":
                    result.UninstallService = true;
                    break;
                case "--minimized":
                    result.Minimized = true;
                    break;
                case "--reset-token":
                    result.ResetToken = true;
                    break;
                case "--show-scan-key":
                    result.ShowScanKey = true;
                    break;
                case "--print-scan-settings":
                    result.PrintScanSettings = true;
                    result.PrintScanSettingsPath = NextValue();
                    break;
                case "--run-seconds":
                    if (int.TryParse(NextValue(), out var seconds) && seconds > 0)
                        result.RunSeconds = seconds;
                    else
                        result.Error = "Некорректный --run-seconds";
                    break;
                case "--send-task":
                    var first = NextValue();
                    if (string.IsNullOrWhiteSpace(first))
                    {
                        result.Error ??= "Не указан файл для --send-task";
                        break;
                    }
                    result.TaskFiles.Add(first);
                    // Explorer appends every selected file after the flag.
                    while (i + 1 < args.Length &&
                           !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        result.TaskFiles.Add(args[++i]);
                    break;
                case "--help":
                case "-h":
                case "/?":
                    result.ShowHelp = true;
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                        result.Error ??= $"Неизвестный параметр: {arg}";
                    break;
            }
        }

        return result;
    }

    public static string HelpText =>
        $"""
        {AppInfo.Title} — локальный мост заданий для 1С/Excel и телефона.

        Параметры:
          --config <путь>        путь к config.json (по умолчанию %APPDATA%\ZnakScanBridge\config.json)
          --data-dir <папка>     папка данных: config.json, state.json, relay-state.json, logs
          --health               проверить, что exe запускается, и выйти (код 0)
          --portable             хранить данные рядом с exe (даже если есть AppData-конфиг)
          --in <папка>           папка входящих заданий
          --out <папка>          папка результатов
          --processed <папка>    папка обработанных заданий
          --port <число>         порт HTTP (по умолчанию 8737)
          --delete-after-process удалять задание после ack вместо перемещения в Processed
          --keep-processed       перемещать задание в Processed (по умолчанию)
          --headless             запуск без окна и трея (для тестов/сервиса)
          --service              режим службы Windows (вызывается SCM, не вручную)
          --install-service      установить службу и выйти (нужны права администратора)
          --uninstall-service    удалить службу и выйти (нужны права администратора)
          --minimized            запуск свёрнутым в трей
          --run-seconds <число>  выйти автоматически через N секунд (headless и GUI)
          --send-task <файл>     отправить CSV/JSON в очередь заданий и выйти
          --reset-token          отозвать все телефоны и интернет-сессии при запуске
          --show-scan-key        показать X-Scan-Key для обработки 1С и выйти
          --print-scan-settings <файл.json>
                                 записать адрес и ключ скана для 1С в JSON и выйти
          --help                 эта справка
        """;
}
