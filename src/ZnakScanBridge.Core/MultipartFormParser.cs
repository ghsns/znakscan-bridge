using System.Text;

namespace ZnakScanBridge.Core;

public class MultipartFormatException : Exception
{
    public MultipartFormatException(string message) : base(message) { }
}

public sealed class MultipartLimitException : MultipartFormatException
{
    public MultipartLimitException(string message) : base(message) { }
}

public sealed record MultipartFilePart(string Name, string? FileName, string? ContentType, byte[] Data);

public sealed class MultipartFormData
{
    public MultipartFormData(IReadOnlyDictionary<string, string> fields, IReadOnlyList<MultipartFilePart> files)
    {
        Fields = fields;
        Files = files;
    }

    public IReadOnlyDictionary<string, string> Fields { get; }
    public IReadOnlyList<MultipartFilePart> Files { get; }
}

/// <summary>
/// Minimal, allocation-bounded multipart/form-data parser. The request body is read into
/// memory (20 MB hard limit), then parsed. No external dependencies; strict about limits.
/// </summary>
public static class MultipartFormParser
{
    private static readonly byte[] CrLf = { 13, 10 };
    private static readonly byte[] CrLfCrLf = { 13, 10, 13, 10 };

    public static async Task<byte[]> ReadBodyAsync(
        Stream stream,
        long? contentLength,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (contentLength is { } length && length > maxBytes)
            throw new MultipartLimitException($"request body exceeds {maxBytes} bytes");

        using var buffer = new MemoryStream(contentLength is > 0 and < int.MaxValue ? (int)Math.Min(contentLength.Value, 128 * 1024) : 32 * 1024);
        var chunk = new byte[64 * 1024];
        long total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new MultipartLimitException($"request body exceeds {maxBytes} bytes");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    public static string GetBoundary(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType) ||
            !contentType.TrimStart().StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new MultipartFormatException("Content-Type must be multipart/form-data");

        var parameters = ParseParameters(contentType);
        if (!parameters.TryGetValue("boundary", out var boundary) || string.IsNullOrEmpty(boundary))
            throw new MultipartFormatException("multipart boundary is missing");

        if (boundary.Length > 70)
            throw new MultipartFormatException("multipart boundary is too long");
        if (boundary.EndsWith(' '))
            throw new MultipartFormatException("multipart boundary must not end with a space");

        foreach (var c in boundary)
        {
            if (c is < ' ' or > '~' or '"')
                throw new MultipartFormatException("multipart boundary contains invalid characters");
        }

        return boundary;
    }

    public static MultipartFormData Parse(
        byte[] body,
        string boundary,
        long maxFileBytes,
        int maxFieldBytes = 64 * 1024,
        int maxParts = 50)
    {
        if (body is null || body.Length == 0)
            throw new MultipartFormatException("empty multipart body");
        if (string.IsNullOrEmpty(boundary))
            throw new MultipartFormatException("empty multipart boundary");

        var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        var crlfDelimiter = Encoding.ASCII.GetBytes("\r\n--" + boundary);

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<MultipartFilePart>();

        var pos = IndexOf(body, delimiter, 0);
        if (pos < 0)
            throw new MultipartFormatException("multipart boundary not found");
        if (pos > 0)
        {
            // Allow a preamble, but it must end with CRLF.
            if (!(pos >= 2 && body[pos - 2] == 13 && body[pos - 1] == 10))
                throw new MultipartFormatException("malformed multipart preamble");
        }

        pos += delimiter.Length;
        var parts = 0;
        var finished = false;

        while (!finished)
        {
            if (pos + 1 < body.Length && body[pos] == '-' && body[pos + 1] == '-')
            {
                finished = true;
                break;
            }

            if (pos + 1 >= body.Length || body[pos] != 13 || body[pos + 1] != 10)
                throw new MultipartFormatException("expected CRLF after multipart boundary");
            pos += 2;

            if (++parts > maxParts)
                throw new MultipartLimitException("too many multipart parts");

            var headerEnd = IndexOf(body, CrLfCrLf, pos);
            if (headerEnd < 0 || headerEnd - pos > 16 * 1024)
                throw new MultipartFormatException("invalid multipart part headers");

            var headers = ParseHeaders(body.AsSpan(pos, headerEnd - pos));
            pos = headerEnd + 4;

            var boundaryStart = FindNextBoundary(body, crlfDelimiter, pos);
            if (boundaryStart < 0)
                throw new MultipartFormatException("closing multipart boundary not found");

            var contentLength = boundaryStart - pos;
            if (contentLength < 0)
                throw new MultipartFormatException("invalid multipart part length");

            var content = body.AsSpan(pos, contentLength);
            var disposition = headers.TryGetValue("content-disposition", out var cd) ? cd : "";
            var dispositionParams = ParseParameters(disposition);
            dispositionParams.TryGetValue("name", out var partName);
            partName ??= "";
            dispositionParams.TryGetValue("filename", out var fileName);

            var isFile = !string.IsNullOrEmpty(fileName) ||
                         (headers.TryGetValue("content-type", out var ct) &&
                          !ct.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase) &&
                          !string.IsNullOrEmpty(disposition) &&
                          disposition.Contains("filename", StringComparison.OrdinalIgnoreCase));

            if (isFile)
            {
                if (content.Length > maxFileBytes)
                    throw new MultipartLimitException($"file part '{partName}' exceeds {maxFileBytes} bytes");
                headers.TryGetValue("content-type", out var contentType);
                files.Add(new MultipartFilePart(partName, fileName, contentType, content.ToArray()));
            }
            else
            {
                if (content.Length > maxFieldBytes)
                    throw new MultipartLimitException($"field '{partName}' is too large");
                var text = Encoding.UTF8.GetString(content);
                if (text.Length > 0 && text[0] == '\uFEFF')
                    text = text[1..];
                fields[partName] = text;
            }

            pos = boundaryStart + crlfDelimiter.Length;
        }

        if (!finished)
            throw new MultipartFormatException("multipart body is incomplete");

        return new MultipartFormData(fields, files);
    }

    private static int FindNextBoundary(byte[] body, byte[] crlfDelimiter, int start)
    {
        var search = start;
        while (search <= body.Length - crlfDelimiter.Length)
        {
            var idx = IndexOf(body, crlfDelimiter, search);
            if (idx < 0)
                return -1;

            var after = idx + crlfDelimiter.Length;
            var isEnd = after + 1 < body.Length && body[after] == '-' && body[after + 1] == '-';
            var isNext = after + 1 < body.Length && body[after] == 13 && body[after + 1] == 10;
            if (isEnd || isNext)
                return idx;

            search = idx + 1;
        }

        return -1;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        if (start < 0 || start > haystack.Length - needle.Length)
            return -1;
        var idx = haystack.AsSpan(start).IndexOf(needle);
        return idx < 0 ? -1 : start + idx;
    }

    private static Dictionary<string, string> ParseHeaders(ReadOnlySpan<byte> headerBytes)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = Encoding.UTF8.GetString(headerBytes);

        foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
                throw new MultipartFormatException("malformed multipart header");
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            result[name] = value;
        }

        return result;
    }

    /// <summary>
    /// Parses header parameters such as: form-data; name="file"; filename="a.csv".
    /// Supports quoted strings, escaped quotes/backslashes and RFC 5987 filename*.
    /// </summary>
    private static Dictionary<string, string> ParseParameters(string headerValue)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(headerValue))
            return result;

        var segments = SplitSemicolons(headerValue);
        if (segments.Count == 0)
            return result;

        // First segment is the disposition/type itself; skip it when it has no '='.
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i].Trim();
            if (segment.Length == 0)
                continue;

            var eq = segment.IndexOf('=');
            if (eq <= 0)
                continue;

            var name = segment[..eq].Trim();
            var value = segment[(eq + 1)..].Trim();

            if (name.EndsWith('*'))
            {
                var starName = name[..^1];
                if (TryDecodeExtendedValue(value, out var decoded))
                    result[starName] = decoded;
                continue;
            }

            result[name] = Unquote(value);
        }

        return result;
    }

    private static List<string> SplitSemicolons(string value)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '"' && (i == 0 || value[i - 1] != '\\'))
                quoted = !quoted;

            if (c == ';' && !quoted)
            {
                result.Add(sb.ToString());
                sb.Clear();
                continue;
            }

            sb.Append(c);
        }

        result.Add(sb.ToString());
        return result;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var inner = value[1..^1];
            var sb = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length &&
                    (inner[i + 1] == '"' || inner[i + 1] == '\\'))
                {
                    sb.Append(inner[i + 1]);
                    i++;
                }
                else
                {
                    sb.Append(inner[i]);
                }
            }
            return sb.ToString();
        }

        return value;
    }

    private static bool TryDecodeExtendedValue(string value, out string decoded)
    {
        decoded = "";
        value = Unquote(value);
        var first = value.IndexOf('\'');
        var second = first < 0 ? -1 : value.IndexOf('\'', first + 1);
        if (second < 0)
            return false;

        var encoded = value[(second + 1)..];
        try
        {
            decoded = Uri.UnescapeDataString(encoded);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
