namespace ZnakScanBridge.App;

/// <summary>
/// Тексты блока «1С: очередь сканов» на вкладке «Настройки»: адрес локального API
/// и маска ключа <c>X-Scan-Key</c>. Маска никогда не содержит сам ключ, поэтому её
/// безопасно показывать в подсказках, тестах и отчётах.
/// </summary>
internal static class ScanKeyUi
{
    /// <summary>Показывается вместо ключа, пока он ещё не создан.</summary>
    public const string EmptyKey = "Ключ не создан";

    /// <summary>Адрес, который вставляется в обработку 1С (только этот компьютер).</summary>
    public static string Address(int port) => $"http://127.0.0.1:{port}";

    /// <summary>Маска ключа фиксированной длины: не раскрывает ни ключ, ни его длину.</summary>
    public static string Masked(string? key) =>
        string.IsNullOrWhiteSpace(key) ? EmptyKey : "••••••••••••";
}
