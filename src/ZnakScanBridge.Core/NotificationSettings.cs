namespace ZnakScanBridge.Core;

/// <summary>
/// Types of tray balloons. Only popups are governed by these settings: the
/// operation log, tray counters and the menu always keep working.
/// </summary>
public enum NotificationKind
{
    /// <summary>New task/file in In, a batch uploaded from the phone.</summary>
    NewTasks,

    /// <summary>«Файл сохранён», «Файл с телефона», «Результат из интернета».</summary>
    ResultsAndFiles,

    /// <summary>«Телефон подключён», connection loss/recovery.</summary>
    PhoneConnection,

    /// <summary>«Задание освобождено».</summary>
    Queue,

    /// <summary>«Доступно обновление…».</summary>
    Updates,

    /// <summary>Crash of the previous run, internet-mode errors.</summary>
    Errors,

    /// <summary>«Окно скрыто в область уведомлений…» and other hints.</summary>
    SystemHints,
}

/// <summary>
/// Which tray balloons may pop up. Everything is on by default, so an old
/// config.json without this group keeps the previous behaviour (all popups).
/// </summary>
public sealed class NotificationSettings
{
    /// <summary>Master switch. Off hides every balloon regardless of the types below.</summary>
    public bool Enabled { get; set; } = true;

    public bool NewTasks { get; set; } = true;
    public bool ResultsAndFiles { get; set; } = true;
    public bool PhoneConnection { get; set; } = true;
    public bool Queue { get; set; } = true;
    public bool Updates { get; set; } = true;
    public bool Errors { get; set; } = true;
    public bool SystemHints { get; set; } = true;

    /// <summary>True when this kind of balloon may be shown right now.</summary>
    public bool Allows(NotificationKind kind)
    {
        if (!Enabled)
            return false;

        return kind switch
        {
            NotificationKind.NewTasks => NewTasks,
            NotificationKind.ResultsAndFiles => ResultsAndFiles,
            NotificationKind.PhoneConnection => PhoneConnection,
            NotificationKind.Queue => Queue,
            NotificationKind.Updates => Updates,
            NotificationKind.Errors => Errors,
            NotificationKind.SystemHints => SystemHints,
            // A kind added later must not silently disappear.
            _ => true,
        };
    }

    public NotificationSettings Clone() => new()
    {
        Enabled = Enabled,
        NewTasks = NewTasks,
        ResultsAndFiles = ResultsAndFiles,
        PhoneConnection = PhoneConnection,
        Queue = Queue,
        Updates = Updates,
        Errors = Errors,
        SystemHints = SystemHints,
    };
}
