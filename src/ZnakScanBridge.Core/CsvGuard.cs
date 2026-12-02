using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>Hard limits for a phone CSV result (defence against memory/CPU abuse).</summary>
public sealed record CsvLimits(int MaxHeaderBytes, int MaxColumns, int MaxRows, int MaxFieldBytes)
{
    public static CsvLimits Default { get; } = new(
        MaxHeaderBytes: 4 * 1024,
        MaxColumns: 64,
        MaxRows: 100_000,
        MaxFieldBytes: 4 * 1024);
}

public readonly record struct CsvCheck(bool Ok, string? Error = null)
{
    public static CsvCheck Success { get; } = new(true);
    public static CsvCheck Fail(string error) => new(false, error);
}

/// <summary>
/// Linear, allocation-light CSV validator. Never throws: a malformed or hostile file
/// is reported as <see cref="CsvCheck"/> with a short reason that may be shown to the
/// operator. Invalid UTF-8 is replaced, NUL bytes are just data.
/// </summary>
public static class CsvGuard
{
    public static CsvCheck Validate(byte[] data, CsvLimits? limits = null)
    {
        var l = limits ?? CsvLimits.Default;
        if (data.Length == 0)
            return CsvCheck.Success;

        try
        {
            return ValidateText(Encoding.UTF8.GetString(data), l);
        }
        catch
        {
            return CsvCheck.Fail("csv_parse_failed");
        }
    }

    private static CsvCheck ValidateText(string text, CsvLimits l)
    {
        // Header: the first physical line (comments are prepended by ResultContract,
        // the column row follows them, so every line is checked for the byte cap).
        var headerEnd = text.IndexOfAny(new[] { '\r', '\n' });
        var header = headerEnd < 0 ? text : text[..headerEnd];
        if (Encoding.UTF8.GetByteCount(header) > l.MaxHeaderBytes)
            return CsvCheck.Fail("csv_header_too_long");

        var quoted = false;
        var field = 0;
        var columns = 1;
        var rows = 0;
        var rowHasData = header.Length > 0;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        i++;
                        field++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else if (ch is '\r' or '\n')
                {
                    // A quoted field may contain line breaks; they count as fields, not rows.
                    field++;
                }
                else
                {
                    field++;
                }

                if (field > l.MaxFieldBytes)
                    return CsvCheck.Fail("csv_field_too_long");
                continue;
            }

            switch (ch)
            {
                case '"':
                    quoted = true;
                    field++;
                    rowHasData = true;
                    break;

                case ',':
                    if (field > l.MaxFieldBytes)
                        return CsvCheck.Fail("csv_field_too_long");
                    field = 0;
                    columns++;
                    if (columns > l.MaxColumns)
                        return CsvCheck.Fail("csv_too_many_columns");
                    break;

                case '\r':
                    break;

                case '\n':
                    if (field > l.MaxFieldBytes)
                        return CsvCheck.Fail("csv_field_too_long");
                    if (rowHasData)
                    {
                        rows++;
                        if (rows > l.MaxRows)
                            return CsvCheck.Fail("csv_too_many_rows");
                    }

                    field = 0;
                    columns = 1;
                    rowHasData = false;
                    break;

                default:
                    field++;
                    rowHasData = true;
                    if (field > l.MaxFieldBytes)
                        return CsvCheck.Fail("csv_field_too_long");
                    break;
            }
        }

        if (field > l.MaxFieldBytes)
            return CsvCheck.Fail("csv_field_too_long");
        if (rowHasData)
        {
            rows++;
            if (rows > l.MaxRows)
                return CsvCheck.Fail("csv_too_many_rows");
        }

        return CsvCheck.Success;
    }
}
