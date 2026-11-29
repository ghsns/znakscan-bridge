using System.Text;

namespace ZnakScanBridge.Core;

public static class FileNames
{
    public static readonly string[] AllowedExtensions = { ".csv", ".json" };

    public static bool IsTaskFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var name = Path.GetFileName(fileName);
        if (!string.Equals(name, fileName, StringComparison.Ordinal))
            return false;
        if (name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith('.'))
            return false;
        if (!name.StartsWith("task", StringComparison.OrdinalIgnoreCase))
            return false;

        var ext = Path.GetExtension(name);
        return AllowedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    public static bool HasAllowedExtension(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "");
        return AllowedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    public static string ExtensionFor(string? fileName, string? contentType)
    {
        var ext = Path.GetExtension(fileName ?? "");
        if (AllowedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
            return ext.ToLowerInvariant();

        var ct = (contentType ?? "").ToLowerInvariant();
        if (ct.Contains("json")) return ".json";
        return ".csv";
    }

    public static string ContentTypeFor(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
            return "application/json; charset=utf-8";
        if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
            return "text/csv; charset=utf-8";
        return "application/octet-stream";
    }

    public static string TaskStem(string fileName) => Path.GetFileNameWithoutExtension(fileName);

    public static string SafeStem(string value, int maxLength = 64)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
                sb.Append(ch);
            else
                sb.Append('_');
        }

        var s = sb.ToString();
        while (s.Contains("__", StringComparison.Ordinal))
            s = s.Replace("__", "_", StringComparison.Ordinal);

        s = s.Trim(' ', '.', '_');
        if (s.Length > maxLength)
            s = s[..maxLength].TrimEnd(' ', '.', '_');
        return s.Length == 0 ? "task" : s;
    }

    public static string BuildResultBaseName(string taskFileName, DateTimeOffset at)
    {
        var stem = SafeStem(TaskStem(taskFileName));
        return $"result_{stem}_{at.ToLocalTime():yyyyMMdd-HHmmss}";
    }

    /// <summary>
    /// Sanitizes a user-supplied upload name: no paths, only letters/digits/._-,
    /// length up to 80 characters (extension preserved when truncating).
    /// </summary>
    public static string SanitizeUploadName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var name = raw.Trim().Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0)
            name = name[(slash + 1)..];

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-')
                sb.Append(ch);
            else
                sb.Append('_');
        }

        var s = sb.ToString();
        while (s.Contains("__", StringComparison.Ordinal))
            s = s.Replace("__", "_", StringComparison.Ordinal);
        s = s.Trim(' ', '.', '_', '-');
        if (s.Length == 0)
            return "";

        if (s.Length > 80)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length is > 1 and <= 10 && ext.Length < s.Length)
            {
                var stem = s[..^ext.Length];
                var maxStem = 80 - ext.Length;
                s = stem[..Math.Min(stem.Length, maxStem)] + ext;
            }
            else
            {
                s = s[..80];
            }

            s = s.TrimEnd(' ', '.', '_', '-');
        }

        return s;
    }

    /// <summary>
    /// Parses the task stem out of a legacy result file name (result_&lt;stem&gt;_&lt;yyyyMMdd-HHmmss&gt;[-n].csv).
    /// </summary>
    public static bool TryParseResultName(string fileName, out string stem)
    {
        stem = "";
        var name = Path.GetFileName(fileName);
        if (!name.StartsWith("result_", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!HasAllowedExtension(name))
            return false;

        var body = name["result_".Length..];
        body = Path.GetFileNameWithoutExtension(body);

        // Strip the trailing _yyyyMMdd-HHmmss or _yyyyMMdd-HHmmss-n.
        var idx = body.LastIndexOf('_');
        if (idx <= 0)
            return false;

        var stamp = body[(idx + 1)..];
        var dash = stamp.IndexOf('-');
        if (dash != 8 || stamp.Length != 15)
        {
            // allow -N collision suffix: yyyyMMdd-HHmmss-N
            var lastDash = stamp.LastIndexOf('-');
            if (lastDash <= 0)
                return false;
            var maybeNumber = stamp[(lastDash + 1)..];
            if (!maybeNumber.All(char.IsDigit))
                return false;
            stamp = stamp[..lastDash];
            if (stamp.Length != 15 || stamp.IndexOf('-') != 8)
                return false;
        }

        if (!stamp[..8].All(char.IsDigit))
            return false;
        stem = body[..idx];
        return stem.Length > 0;
    }

    public static bool IsTempName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        return name.StartsWith("~$", StringComparison.Ordinal) ||
               name.StartsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("~", StringComparison.Ordinal) ||
               name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase);
    }

    public static string UniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate))
            return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{stem}-{i}{ext}");
            if (!File.Exists(candidate))
                return candidate;
        }

        throw new IOException("Не удалось подобрать уникальное имя файла.");
    }
}
