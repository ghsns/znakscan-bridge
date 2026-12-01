using System.Text;
using System.Text.RegularExpressions;

namespace ZnakScanBridge.Core;

/// <summary>
/// Document identity of a task. 1С writes <c>task_&lt;doc&gt;_&lt;yyyyMMdd-HHmmss&gt;.csv</c>
/// and, when it can, a <c>doc</c> column in the header. The value travels through
/// the queue, the phone and the result header, so two documents can never be
/// mixed up.
/// </summary>
public static class TaskDocument
{
    /// <summary>Header names accepted as the document number (normalized, lower case).</summary>
    private static readonly string[] ColumnNames =
    {
        "doc", "document", "docnumber", "docno",
        "номер", "номердокумента", "документ", "док",
    };

    private static readonly Regex FileNamePattern = new(
        @"^(?<doc>.+?)[_-](?<y>\d{8})[-_](?<t>\d{6})(?:-\d+)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Document number encoded in a task file name: <c>task_doc42_20261201-120000.csv</c>
    /// → <c>doc42</c>. Returns null for legacy names such as <c>task.csv</c>/<c>task001.csv</c>
    /// that do not carry a timestamp.
    /// </summary>
    public static string? FromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName.Trim()));
        if (!stem.StartsWith("task", StringComparison.OrdinalIgnoreCase))
            return null;

        var rest = stem[4..].TrimStart('_', '-', ' ');
        if (rest.Length == 0)
            return null;

        var match = FileNamePattern.Match(rest);
        if (!match.Success)
            return null;

        return Clean(match.Groups["doc"].Value);
    }

    /// <summary>
    /// Reads the document number from the <c>doc</c>/<c>document</c>/<c>номер</c> column
    /// of a task CSV. Only the first 64 KB are read: the value lives in the header row
    /// and the first data row.
    /// </summary>
    public static string? ReadFromTaskFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16 * 1024, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return ReadFromReader(reader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? ReadFromReader(TextReader reader)
    {
        var budget = 64 * 1024;
        string? header = null;

        for (var i = 0; i < 8 && budget > 0; i++)
        {
            var line = reader.ReadLine();
            if (line is null)
                break;

            budget -= line.Length + 1;
            if (line.Length == 0 || line[0] == '#')
                continue;

            if (header is null)
            {
                header = line.TrimStart('\uFEFF');
                continue;
            }

            var index = FindColumn(header);
            if (index < 0)
                return null;

            var fields = SplitCsvLine(line);
            return index < fields.Count ? Clean(fields[index]) : null;
        }

        // Header only (or no header at all): nothing to read.
        return null;
    }

    /// <summary>Index of the document column in a task header, or -1.</summary>
    public static int FindColumn(string? headerLine)
    {
        if (string.IsNullOrWhiteSpace(headerLine))
            return -1;

        var fields = SplitCsvLine(headerLine.TrimStart('\uFEFF'));
        for (var i = 0; i < fields.Count; i++)
        {
            var name = NormalizeColumn(fields[i]);
            if (name.Length == 0)
                continue;
            foreach (var alias in ColumnNames)
            {
                if (string.Equals(name, alias, StringComparison.Ordinal))
                    return i;
            }
        }

        return -1;
    }

    /// <summary>True when the header line of a task CSV contains a document column.</summary>
    public static bool HasDocColumn(string? headerLine) => FindColumn(headerLine) >= 0;

    /// <summary>Strips control characters, surrounding spaces and CSV separators.</summary>
    public static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(ch))
                continue;
            sb.Append(ch == ';' ? '_' : ch);
        }

        var text = sb.ToString().Trim();
        if (text.Length == 0)
            return null;
        return text.Length > 64 ? text[..64].Trim() : text;
    }

    private static string NormalizeColumn(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim().TrimStart('\uFEFF').ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
        }

        return sb.ToString();
    }

    internal static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    sb.Append(ch);
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    quoted = true;
                    break;
                case ';':
                    fields.Add(sb.ToString());
                    sb.Clear();
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        fields.Add(sb.ToString());
        return fields;
    }
}

/// <summary>
/// The result contract between the phone and 1С: every CSV result starts with
/// <c># task;&lt;task file&gt;</c> and, when the task has a document number,
/// <c># doc;&lt;number&gt;</c>.
/// </summary>
public static class ResultContract
{
    public const string TaskLinePrefix = "# task;";
    public const string DocLinePrefix = "# doc;";

    /// <summary>
    /// Rewrites the leading comment block of a CSV result so the task name and the
    /// document number are always present. Data rows are left byte-for-byte intact;
    /// JSON results and non-CSV files are returned unchanged.
    /// </summary>
    public static byte[] ApplyHeader(byte[] data, string? taskFileName, string? doc, string? extension)
    {
        if (data.Length == 0)
            return data;
        if (!string.Equals(extension ?? "", ".csv", StringComparison.OrdinalIgnoreCase))
            return data;

        var hasBom = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;
        var text = Encoding.UTF8.GetString(hasBom ? data[3..] : data);
        var rewritten = EnsureHeaderText(text, taskFileName, doc);
        if (string.Equals(rewritten, text, StringComparison.Ordinal))
            return data;

        var body = Encoding.UTF8.GetBytes(rewritten);
        if (!hasBom)
            return body;

        var withBom = new byte[body.Length + 3];
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        body.CopyTo(withBom, 3);
        return withBom;
    }

    /// <summary>Text form of <see cref="ApplyHeader"/>.</summary>
    public static string EnsureHeaderText(string text, string? taskFileName, string? doc)
    {
        if (text.Length == 0)
            return text;

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var endsWithNewline = normalized.EndsWith('\n');
        var lines = normalized.Split('\n').ToList();
        if (endsWithNewline && lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var commentCount = 0;
        while (commentCount < lines.Count && lines[commentCount].TrimStart('\uFEFF').StartsWith('#'))
            commentCount++;

        var existing = new List<string>();
        for (var i = 0; i < commentCount; i++)
        {
            var line = lines[i].TrimStart('\uFEFF');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith(TaskLinePrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (trimmed.StartsWith(DocLinePrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            existing.Add(line);
        }

        var taskName = TaskLinePrefix + (taskFileName ?? "").Replace(';', '_');
        var rebuilt = new List<string> { taskName };
        if (!string.IsNullOrWhiteSpace(doc))
            rebuilt.Add(DocLinePrefix + doc!.Replace(';', '_'));
        rebuilt.AddRange(existing);
        rebuilt.AddRange(lines.Skip(commentCount));

        var result = string.Join(newline, rebuilt);
        if (endsWithNewline)
            result += newline;
        return result;
    }

    /// <summary>Reads the <c># doc;</c> value from a result file, if present.</summary>
    public static string? ReadDocFromResult(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16 * 1024, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            for (var i = 0; i < 32; i++)
            {
                var line = reader.ReadLine();
                if (line is null)
                    return null;
                var trimmed = line.TrimStart('\uFEFF', ' ', '\t');
                if (trimmed.Length == 0)
                    continue;
                if (!trimmed.StartsWith('#'))
                    return null;
                if (trimmed.StartsWith(DocLinePrefix, StringComparison.OrdinalIgnoreCase))
                    return TaskDocument.Clean(trimmed[DocLinePrefix.Length..]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }
}
