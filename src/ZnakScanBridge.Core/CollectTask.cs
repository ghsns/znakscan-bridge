using System.Text;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>Package kinds. Regular tasks carry a code list; collect tasks are meta-only.</summary>
public static class TaskKind
{
    public const string Task = "task";
    public const string Collect = "collect";
}

/// <summary>
/// «Сбор кодов» request: 1С writes a JSON file into In with no code list, only
/// metadata (<c>{"type":"collect","request_id":"…","title":"…"}</c>). The phone then
/// scans arbitrary labels in a free-form mode and returns them for that request.
/// </summary>
public sealed record CollectInfo(
    bool IsCollect,
    string? RequestId,
    string? Title,
    string? Error,
    bool IsJson = false,
    bool JsonBroken = false,
    string? JsonType = null)
{
    public static CollectInfo NotCollect { get; } = new(false, null, null, null);

    public bool IsValid => IsCollect && Error is null;
}

public static class CollectTask
{
    public const string TypeName = "collect";
    public const int MaxRequestId = 64;
    public const int MaxTitle = 128;
    /// <summary>Meta request must stay tiny: 64 KB is the hard cap.</summary>
    public const int MaxBytes = 64 * 1024;
    private const int MaxReadBytes = MaxBytes;

    /// <summary>True when the file name may carry a collect request (any task extension).</summary>
    public static bool IsCollectCandidate(string fileName)
    {
        var name = Path.GetFileName(fileName ?? "");
        return name.StartsWith("collect", StringComparison.OrdinalIgnoreCase) &&
               FileNames.IsTaskFile(name);
    }

    /// <summary>
    /// Reads the head of a task file and detects a collect request in two formats:
    /// JSON (<c>{"type":"collect","request_id":…}</c>) and a CSV header
    /// (<c># request;&lt;id&gt;</c> / <c># title;&lt;title&gt;</c>) with no code rows.
    /// A file that matches neither is <see cref="CollectInfo.NotCollect"/>; a collect
    /// request without a usable <c>request_id</c> is invalid (must be rejected).
    /// Extension does not matter: the content wins.
    /// </summary>
    public static CollectInfo TryRead(string path)
    {
        long length;
        var isJsonFile = string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return CollectInfo.NotCollect;
            length = info.Length;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 8 * 1024, FileOptions.SequentialScan);
            return TryReadFromStream(stream, length, isJsonFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CollectInfo.NotCollect;
        }
    }

    /// <summary>
    /// Reads the head of an already opened stream. Loops until the buffer is full
    /// or EOF: a single Stream.Read may legally return a short chunk (large or
    /// slow files), which used to truncate valid JSON and quarantine the task.
    /// </summary>
    internal static CollectInfo TryReadFromStream(Stream stream, long length, bool isJsonFile)
    {
        var buffer = new byte[MaxReadBytes];
        var read = 0;
        try
        {
            while (read < buffer.Length)
            {
                var chunk = stream.Read(buffer, read, buffer.Length - read);
                if (chunk <= 0)
                    break;
                read += chunk;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CollectInfo.NotCollect;
        }

        if (read <= 0)
            return CollectInfo.NotCollect;

        var text = Encoding.UTF8.GetString(buffer, 0, read).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.Length == 0)
            return CollectInfo.NotCollect;

        // Content wins: a `# request;…` header is a CSV collect request even in a
        // file named .json. Otherwise .json is parsed as JSON.
        var useJson = text[0] == '{' || (isJsonFile && text[0] != '#');

        try
        {
            // The 64 KB cap applies only to meta-only collect requests. Big ordinary
            // tasks (a JSON/CSV code list) are limited by MaxTaskFileBytes instead,
            // so only the head is inspected here — the file is not parsed twice.
            if (length > MaxBytes)
                return DetectOversized(text, useJson);

            return useJson ? TryReadJson(text) : TryReadCsvHeader(text);
        }
        catch
        {
            // A hostile payload must never break the scan loop.
            return useJson
                ? new CollectInfo(false, null, null, "некорректный JSON", IsJson: true, JsonBroken: true)
                : CollectInfo.NotCollect;
        }
    }

    /// <summary>
    /// File is bigger than a collect request may be. Detect a collect shape by its
    /// head; everything else is an ordinary task (validated by the caller's 20 MB cap).
    /// </summary>
    private static CollectInfo DetectOversized(string text, bool useJson)
    {
        if (useJson)
        {
            return MentionsCollectType(text)
                ? new CollectInfo(true, null, null, "запрос сбора больше 64 КБ", IsJson: true)
                : new CollectInfo(false, null, null, null, IsJson: true);
        }

        var first = FirstNonEmptyLine(text);
        if (first is not null && first.StartsWith('#') &&
            TryDirective(first, out var name, out _) && IsRequestDirective(name))
        {
            return new CollectInfo(true, null, null, "запрос сбора больше 64 КБ");
        }

        return CollectInfo.NotCollect;
    }

    /// <summary>
    /// Cheap head check: <c>"type" : "collect"</c> somewhere near the start of a large
    /// JSON file. Ordinary JSON tasks (codes) do not mention it.
    /// </summary>
    private static bool MentionsCollectType(string text)
    {
        var index = 0;
        while ((index = text.IndexOf("\"type\"", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var rest = text.AsSpan(index + 6);
            var colon = rest.IndexOf(':');
            if (colon >= 0)
            {
                var value = rest[(colon + 1)..];
                var open = value.IndexOf('"');
                if (open >= 0)
                {
                    var close = value[(open + 1)..].IndexOf('"');
                    if (close >= 0 &&
                        value.Slice(open + 1, close).Equals("collect", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            index += 6;
        }

        return false;
    }

    private static string? FirstNonEmptyLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim('\r', ' ', '\t');
            if (line.Length > 0)
                return line;
        }

        return null;
    }

    private static CollectInfo TryReadJson(string text)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            // Broken JSON cannot be a usable task either: the caller rejects it.
            return new CollectInfo(false, null, null, "некорректный JSON", IsJson: true, JsonBroken: true);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                // A JSON array/string is a valid ordinary task (not a collect request).
                return new CollectInfo(false, null, null, null, IsJson: true);
            }

            var type = GetString(root, "type");
            if (string.IsNullOrWhiteSpace(type))
            {
                // No `type`: a legacy ordinary JSON task, kept as before.
                return new CollectInfo(false, null, null, null, IsJson: true);
            }

            if (!string.Equals(type, TypeName, StringComparison.OrdinalIgnoreCase))
            {
                // A normal JSON task may declare itself explicitly; anything else is
                // an unknown type and is rejected by the caller.
                if (string.Equals(type, TaskKind.Task, StringComparison.OrdinalIgnoreCase))
                    return new CollectInfo(false, null, null, null, IsJson: true);

                return new CollectInfo(false, null, null, "неизвестный type задания",
                    IsJson: true, JsonType: type);
            }

            if (!TryNormalizeRequestId(GetString(root, "request_id"), out var requestId, out var error))
                return new CollectInfo(true, null, null, error, IsJson: true);

            var title = CleanTitle(GetString(root, "title"));
            return new CollectInfo(true, requestId, title, null, IsJson: true);
        }
    }

    /// <summary>
    /// CSV header format: the first non-empty line must be
    /// <c># request;&lt;id&gt;</c> (also <c># request_id;</c>, <c># запрос;</c>).
    /// Any non-comment row after the header means a real code list, not a request.
    /// </summary>
    private static CollectInfo TryReadCsvHeader(string text)
    {
        var lines = text.Split('\n');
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
            return CollectInfo.NotCollect;

        if (!TryDirective(first, out var name, out var value))
            return CollectInfo.NotCollect;
        if (!IsRequestDirective(name))
            return CollectInfo.NotCollect;

        string? requestId = null;
        string? title = null;
        var hasCodes = false;

        for (var i = firstIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim('\r', ' ', '\t');
            if (line.Length == 0)
                continue;

            if (line.StartsWith('#'))
            {
                if (TryDirective(line, out var nextName, out var nextValue) &&
                    IsTitleDirective(nextName))
                    title = CleanTitle(nextValue) ?? title;
                continue;
            }

            // A code row after the header: this is an ordinary task, not a request.
            hasCodes = true;
            break;
        }

        if (hasCodes)
            return CollectInfo.NotCollect;

        if (!TryNormalizeRequestId(value, out requestId, out var error))
            return new CollectInfo(true, null, title, error);

        return new CollectInfo(true, requestId, title, null);
    }

    /// <summary>
    /// Request ids must be safe for logs, JSON and file names: letters/digits
    /// (Cyrillic is fine — 1С uses «УПД-…»), plus <c>._-</c>. No CR/LF/control
    /// characters, no path separators and no «..» sequences.
    /// Public: <c>POST /scan/task</c> validates the id exactly like a collect file.
    /// </summary>
    public static bool TryNormalizeRequestId(string? raw, out string? requestId, out string? error)
    {
        requestId = null;
        error = null;

        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            error = "не указан request_id";
            return false;
        }

        if (text.Length > MaxRequestId)
        {
            error = "request_id длиннее 64 символов";
            return false;
        }

        if (text.Contains("..", StringComparison.Ordinal))
        {
            error = "request_id содержит «..»";
            return false;
        }

        foreach (var ch in text)
        {
            if (char.IsControl(ch))
            {
                error = "request_id содержит управляющие символы";
                return false;
            }

            if (ch is '/' or '\\')
            {
                error = "request_id содержит путь";
                return false;
            }

            if (!char.IsLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
            {
                error = "request_id содержит недопустимые символы";
                return false;
            }
        }

        requestId = text;
        return true;
    }

    private static bool TryDirective(string line, out string name, out string value)
    {
        name = "";
        value = "";
        var body = line.TrimStart();
        if (!body.StartsWith('#'))
            return false;

        body = body[1..];
        var sep = body.IndexOf(';');
        name = sep < 0 ? body : body[..sep];
        value = sep < 0 ? "" : body[(sep + 1)..];

        name = new string(name.Where(ch => !char.IsWhiteSpace(ch) && ch != '_' && ch != '-')
            .ToArray()).ToLowerInvariant();
        return name.Length > 0;
    }

    private static bool IsRequestDirective(string name) =>
        name is "request" or "requestid" or "запрос";

    private static bool IsTitleDirective(string name) =>
        name is "title" or "заголовок";

    private static string? GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            _ => null,
        };
    }

    private static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(ch))
                continue;
            sb.Append(ch);
        }

        var text = sb.ToString().Trim();
        if (text.Length == 0)
            return null;
        return text.Length > maxLength ? text[..maxLength].Trim() : text;
    }

    /// <summary>
    /// Collect title: control characters are dropped, edges trimmed, the result is
    /// limited by <paramref name="maxLength"/> (128 by default). Null when nothing
    /// printable is left. Public so the HTTP API cleans a title the same way the
    /// file channel does.
    /// </summary>
    public static string? CleanTitle(string? value, int maxLength = MaxTitle) =>
        Clean(value, maxLength);
}
