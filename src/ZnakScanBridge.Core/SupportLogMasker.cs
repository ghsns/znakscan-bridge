using System.Text.RegularExpressions;

namespace ZnakScanBridge.Core;

/// <summary>
/// Masks personal and local data in support journals before they are packed into
/// the zip: phone names, Windows user/profile, IP addresses, In/Out/Processed
/// folders and task/result file names. Versions, error codes and technical ids stay
/// readable so the report remains useful.
/// </summary>
public sealed class SupportLogMasker
{
    public const string PhonePlaceholder = "<телефон>";
    public const string UserPlaceholder = "<пользователь>";
    public const string ProfilePlaceholder = "<профиль>";
    public const string IpPlaceholder = "<IP>";
    public const string FilePlaceholder = "<файл>";

    private static readonly Regex Ipv6 = new(
        @"(?i)(?<![\w:.])(?:(?:[0-9a-f]{1,4}:){7}[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,7}:|" +
        @"(?:[0-9a-f]{1,4}:){1,6}:[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,5}(?::[0-9a-f]{1,4}){1,2}|" +
        @"(?:[0-9a-f]{1,4}:){1,4}(?::[0-9a-f]{1,4}){1,3}|(?:[0-9a-f]{1,4}:){1,3}(?::[0-9a-f]{1,4}){1,4}|" +
        @"(?:[0-9a-f]{1,4}:){1,2}(?::[0-9a-f]{1,4}){1,5}|[0-9a-f]{1,4}:(?:(?::[0-9a-f]{1,4}){1,6})|" +
        @":(?:(?::[0-9a-f]{1,4}){1,7}|:))(?:\%[0-9a-z._-]+)?(?![\w:.])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex Ipv4 = new(
        @"(?<![\d.])(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)" +
        @"(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}(?![\d.])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex TaskFile = new(
        @"(?i)(?<![\w.-])(?:task|collect|accept|ship|invent|returns|result|" +
        @"задание|сбор|приемка|приёмка|отгрузка|инвентаризация|возвраты)[^\\/\s]*?\.(?:csv|json)(?![\w])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private readonly IReadOnlyList<(string Needle, string Replacement)> _literals;

    public SupportLogMasker(AppConfig config, string? userName = null, string? userProfile = null)
    {
        var literals = new List<(string, string)>();

        AddPath(literals, config.InDir, "<папка In>");
        AddPath(literals, config.OutDir, "<папка Out>");
        AddPath(literals, config.ProcessedDir, "<папка Processed>");

        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddPath(literals, profile, ProfilePlaceholder);

        var user = userName ?? Environment.UserName;
        // One-character names would destroy unrelated log text; real Windows
        // accounts are longer and paths still lose the profile above.
        if (!string.IsNullOrWhiteSpace(user) && user.Trim().Length >= 2)
            Add(literals, user.Trim(), UserPlaceholder);

        var names = (config.PairedDevices ?? new List<PairedDevice>())
            .Select(d => d?.Name)
            .Concat((config.RelaySessions ?? new List<RelaySession>()).Select(s => s?.Name))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(n => n.Length)
            .ToArray();
        foreach (var name in names)
            Add(literals, name, PhonePlaceholder);

        _literals = literals;
    }

    public string Mask(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";

        var value = text;
        foreach (var (needle, replacement) in _literals)
            value = value.Replace(needle, replacement, StringComparison.OrdinalIgnoreCase);

        // IPv6 first: an IPv4-mapped address would otherwise be partly replaced.
        value = Ipv6.Replace(value, IpPlaceholder);
        value = Ipv4.Replace(value, IpPlaceholder);
        return TaskFile.Replace(value, FilePlaceholder);
    }

    private static void AddPath(List<(string, string)> literals, string? path, string replacement)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        Add(literals, path.Trim(), replacement);
        var alternate = path.Trim().Replace('\\', '/');
        if (!string.Equals(alternate, path.Trim(), StringComparison.Ordinal))
            Add(literals, alternate, replacement);
        var noTrailing = path.Trim().TrimEnd('\\', '/');
        if (!string.IsNullOrWhiteSpace(noTrailing) &&
            !string.Equals(noTrailing, path.Trim(), StringComparison.Ordinal))
            Add(literals, noTrailing, replacement);
    }

    private static void Add(List<(string, string)> literals, string needle, string replacement)
    {
        if (needle.Length == 0 || literals.Any(p =>
                string.Equals(p.Item1, needle, StringComparison.OrdinalIgnoreCase)))
            return;
        literals.Add((needle, replacement));
    }
}
