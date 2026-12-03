using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>
/// Result of one <see cref="OneCSettingsWriter.Write"/> call. <see cref="Message"/>
/// never contains the scan key.
/// </summary>
public sealed record OneCSettingsResult(bool Ok, bool Changed, string Path, string Message);

/// <summary>
/// Maintains the settings file read by the 1С processing. The file lives next to
/// <c>ZnakScanBridge.exe</c> in the portable layout, so 1С can read it from that
/// folder locally or through a UNC share to that folder.
///
/// Line 1 is the loopback address, line 2 is <c>X-Scan-Key</c>; every following
/// line (interval, cursor, optional exe path) is preserved. Writes are atomic
/// (temp file + move) and UTF-8 without BOM. Bridge does **not** change the ACL:
/// the administrator gives the 1С service account read access to the Bridge folder.
/// </summary>
public static class OneCSettingsWriter
{
    public const string FileName = "1c_scan_settings.txt";

    /// <summary>Directory that holds <c>ZnakScanBridge.exe</c> (portable layout).</summary>
    public static string ExecutableDirectory =>
        Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)
        ?? AppContext.BaseDirectory;

    /// <summary><c>1c_scan_settings.txt</c> next to the executable.</summary>
    public static string DefaultPath => Path.Combine(ExecutableDirectory, FileName);

    /// <summary>
    /// Writes the file. When the content is already up to date the file is not
    /// replaced (1С may hold it open). A read-only folder or a missing path is
    /// reported to the caller; no permissions are changed.
    /// </summary>
    public static OneCSettingsResult Write(string? path, int port, string key)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new OneCSettingsResult(false, false, path ?? "",
                "не задан путь к 1c_scan_settings.txt");
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            return new OneCSettingsResult(false, false, path,
                "ключ скана не создан; запустите Bridge один раз");
        }

        string full;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            full = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new OneCSettingsResult(false, false, path, "некорректный путь: " + ex.Message);
        }

        string[] tail;
        try
        {
            tail = File.Exists(full) ? ReadTail(full) : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Do not silently drop the interval/cursor: leave the old file intact.
            return new OneCSettingsResult(false, false, full,
                "не удалось прочитать существующий файл: " + ex.Message);
        }

        var address = $"http://127.0.0.1:{port}";
        var lines = new List<string> { address, key };
        lines.AddRange(tail);
        var content = string.Join("\n", lines);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);

        var same = false;
        try
        {
            if (File.Exists(full))
                same = File.ReadAllBytes(full).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cannot compare: replace through the temp file instead of risking a torn write.
            same = false;
        }

        if (!same)
        {
            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
            {
                try
                {
                    Directory.CreateDirectory(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                               NotSupportedException or ArgumentException)
                {
                    return new OneCSettingsResult(false, false, full,
                        "не удалось открыть папку: " + ex.Message);
                }
            }

            var tmp = full + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(tmp, bytes);
                Replace(tmp, full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                           NotSupportedException or ArgumentException)
            {
                return new OneCSettingsResult(false, false, full,
                    "не удалось записать файл: " + ex.Message);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                }
                catch
                {
                    // Best effort; the temp file is harmless.
                }
            }
        }

        return new OneCSettingsResult(true, !same, full,
            same ? "1С: файл настроек уже актуален: " + full : "1С: настройки обновлены: " + full);
    }

    /// <summary>
    /// Lines from the third one onward (interval, cursor, optional exe path).
    /// A trailing newline does not create a phantom line.
    /// </summary>
    internal static string[] ReadTail(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        if (text.Length == 0)
            return Array.Empty<string>();

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (text.EndsWith('\n') && lines.Length > 0 && lines[^1].Length == 0)
            lines = lines[..^1];

        return lines.Length > 2 ? lines[2..] : Array.Empty<string>();
    }

    /// <summary>
    /// 1С may be reading the file; retry the atomic replace briefly instead of
    /// requiring the operator to restart Bridge.
    /// </summary>
    private static void Replace(string tmp, string full)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, full, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(150);
            }
        }
    }
}
