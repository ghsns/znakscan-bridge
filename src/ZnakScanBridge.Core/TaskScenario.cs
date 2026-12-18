using System.Text;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// HTTP task contract (<c>POST /scan/task</c>, <c>type=task</c>): the five
/// warehouse scenarios, their canonical file prefixes and validation helpers.
/// The file written to In stays a normal task file so the file exchange, the
/// watcher and the relay all see the same package.
/// </summary>
public static class TaskScenario
{
    public const string Receiving = "receiving";
    public const string Shipping = "shipping";
    public const string Inventory = "inventory";
    public const string Returns = "returns";
    public const string Pick = "pick";

    public static readonly string[] All =
    {
        Receiving, Shipping, Inventory, Returns, Pick,
    };

    /// <summary>Maximum length of the normalized In file name.</summary>
    public const int MaxFileName = 128;

    private static readonly (string Prefix, string Scenario)[] Prefixes =
    {
        ("accept_", Receiving),
        ("приемка_", Receiving),
        ("приёмка_", Receiving),
        ("ship_", Shipping),
        ("отгрузка_", Shipping),
        ("invent_", Inventory),
        ("инвентаризация_", Inventory),
        ("returns_", Returns),
        ("возвраты_", Returns),
        ("pick_", Pick),
    };

    /// <summary>Normalizes a scenario name: case-insensitive, trimmed, one of the five.</summary>
    public static bool TryNormalize(string? raw, out string? scenario, out string? error)
    {
        scenario = null;
        error = null;

        var text = (raw ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            error = "не указан scenario";
            return false;
        }

        if (!All.Contains(text, StringComparer.Ordinal))
        {
            error = $"неизвестный scenario «{text}»; допустимо: {string.Join(", ", All)}";
            return false;
        }

        scenario = text;
        return true;
    }

    public static string CanonicalPrefix(string scenario) => scenario switch
    {
        Receiving => "accept_",
        Shipping => "ship_",
        Inventory => "invent_",
        Returns => "returns_",
        Pick => "pick_",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
    };

    /// <summary>
    /// Validates a client-supplied <c>file_name</c> and makes sure it is a task
    /// file for the selected scenario. A missing scenario prefix is added
    /// (<c>УПД-1.csv</c> + <c>receiving</c> → <c>accept_УПД-1.csv</c>) so older
    /// Android builds can still route by the name; a conflicting prefix is rejected.
    /// </summary>
    public static bool TryNormalizeFileName(
        string? raw,
        string scenario,
        out string? fileName,
        out string? error)
    {
        fileName = null;
        error = null;

        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            error = "не указан file_name";
            return false;
        }

        if (text.Length > MaxFileName)
        {
            error = $"file_name длиннее {MaxFileName} символов";
            return false;
        }

        if (text.Contains('/') || text.Contains('\\') ||
            !string.Equals(Path.GetFileName(text), text, StringComparison.Ordinal))
        {
            error = "file_name не должен содержать путь";
            return false;
        }

        foreach (var ch in text)
        {
            if (char.IsControl(ch) || ch is '<' or '>' or ':' or '"' or '|' or '?' or '*')
            {
                error = "file_name содержит недопустимые символы";
                return false;
            }
        }

        if (text is "." or ".." || text.StartsWith('.') || text.StartsWith('~'))
        {
            error = "недопустимое file_name";
            return false;
        }

        if (!FileNames.HasAllowedExtension(text))
        {
            error = "file_name должен заканчиваться на .csv или .json";
            return false;
        }

        string normalized;
        if (TryDetectScenario(text, out var prefixScenario))
        {
            if (!string.Equals(prefixScenario, scenario, StringComparison.Ordinal))
            {
                error = $"file_name относится к сценарию «{prefixScenario}», а указан «{scenario}»";
                return false;
            }

            normalized = text;
        }
        else
        {
            normalized = CanonicalPrefix(scenario) + text;
        }

        if (normalized.Length > MaxFileName)
        {
            error = $"file_name длиннее {MaxFileName} символов";
            return false;
        }

        if (!FileNames.IsTaskFile(normalized))
        {
            error = "недопустимое имя файла задания";
            return false;
        }

        fileName = normalized;
        return true;
    }

    /// <summary>Scenario encoded in a task file prefix, or null when the name has none.</summary>
    public static bool TryDetectScenario(string? fileName, out string? scenario)
    {
        scenario = null;
        var name = Path.GetFileName(fileName ?? "").Trim();
        if (name.Length == 0)
            return false;

        foreach (var (prefix, value) in Prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                scenario = value;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Content type must be the media type of the declared task file. Parameters
    /// such as <c>; charset=utf-8</c> are accepted and ignored.
    /// </summary>
    public static bool IsAllowedContentType(string fileName, string? contentType)
    {
        var media = (contentType ?? "").Split(';', 2)[0].Trim().ToLowerInvariant();
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".csv" => media is "text/csv" or "application/csv",
            ".json" => media is "application/json" or "text/json",
            _ => false,
        };
    }

    /// <summary>
    /// A JSON task file must be valid JSON and must not be a meta-only collect
    /// request or a file with an unknown <c>type</c>: the watcher would reject or
    /// re-classify it. Arrays/scalars and objects without <c>type</c> are ordinary tasks.
    /// </summary>
    public static bool TryValidateJsonContent(string content, out string? error)
    {
        error = null;
        var text = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            error = "content не является корректным JSON";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return true;

            if (!root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return true;

            if (typeElement.ValueKind != JsonValueKind.String)
            {
                error = "некорректный type в JSON content";
                return false;
            }

            var type = typeElement.GetString();
            if (string.IsNullOrWhiteSpace(type) ||
                string.Equals(type.Trim(), TaskKind.Task, StringComparison.OrdinalIgnoreCase))
                return true;

            error = string.Equals(type.Trim(), CollectTask.TypeName, StringComparison.OrdinalIgnoreCase)
                ? "content — запрос сбора; для него используйте type=collect"
                : "неизвестный type в JSON content";
            return false;
        }
    }

    /// <summary>
    /// A CSV whose only content is <c># request;…</c> comments is a collect
    /// request for the file watcher. HTTP <c>type=task</c> must not silently
    /// turn into a collect package after the next scan.
    /// </summary>
    public static bool LooksLikeCollectCsv(string content)
    {
        var lines = content.Split('\n');
        string? first = null;
        var firstIndex = -1;
        for (var i = 0; i < lines.Length && i < 16; i++)
        {
            var line = lines[i].Trim('\r', ' ', '\t');
            if (line.Length == 0)
                continue;
            first = line;
            firstIndex = i;
            break;
        }

        if (first is null || !first.StartsWith('#'))
            return false;

        var body = first[1..];
        var sep = body.IndexOf(';');
        var name = sep < 0 ? body : body[..sep];
        name = new string(name.Where(ch => !char.IsWhiteSpace(ch) && ch != '_' && ch != '-')
            .ToArray()).ToLowerInvariant();
        if (name is not ("request" or "requestid" or "запрос"))
            return false;

        for (var i = firstIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim('\r', ' ', '\t');
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            return false;
        }

        return true;
    }

    /// <summary>Strict UTF-8 encoder: lone surrogates and other invalid text are rejected.</summary>
    public static bool TryEncodeUtf8(string content, out byte[] bytes, out string? error)
    {
        error = null;
        try
        {
            bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetBytes(content);
            return true;
        }
        catch (EncoderFallbackException)
        {
            bytes = Array.Empty<byte>();
            error = "content содержит некорректные символы Unicode";
            return false;
        }
    }
}
