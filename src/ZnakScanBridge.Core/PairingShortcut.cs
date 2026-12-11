namespace ZnakScanBridge.Core;

/// <summary>
/// Ярлык Windows (<c>.url</c>) на локальную страницу сопряжения. В режиме службы
/// окна нет, поэтому администратору проще дважды щёлкнуть по файлу в папке данных,
/// чем копировать ссылку из текстового файла.
/// </summary>
public static class PairingShortcut
{
    /// <summary>Имя файла в папке данных службы.</summary>
    public const string FileName = "Сопряжение телефона.url";

    /// <summary>Имя ярлыка на рабочем столе (создаёт установщик службы).</summary>
    public const string DesktopFileName = "ZnakScan Bridge — сопряжение.url";

    /// <summary>Содержимое Internet Shortcut. Ссылка — обычный ASCII-адрес 127.0.0.1.</summary>
    public static string Body(string url) => "[InternetShortcut]\r\nURL=" + url + "\r\n";
}
