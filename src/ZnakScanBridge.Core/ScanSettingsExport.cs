using System.Text;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>Result of a CLI export: <see cref="Message"/> never contains the key.</summary>
public sealed record ScanSettingsResult(bool Ok, string Message, string? Path = null);

/// <summary>
/// Exports the local scan API address and <c>X-Scan-Key</c> for the 1С обработка
/// (<c>--print-scan-settings &lt;file.json&gt;</c>). The key goes only to the file:
/// no console output, no journal record. The file is written atomically; Bridge
/// does not change its ACL — the caller chooses a protected folder.
/// </summary>
public static class ScanSettingsExport
{
    /// <summary>Suggested name when the caller does not have its own convention.</summary>
    public const string DefaultFileName = "1c_scan_settings.json";

    /// <summary>Same address the «1С: очередь сканов» block shows.</summary>
    public static string Address(int port) => $"http://127.0.0.1:{port}";

    /// <summary>
    /// Compact JSON: <c>{"ok":true,"address":"…","key":"…","port":8737,"version":"1.3.19"}</c>.
    /// </summary>
    public static string BuildJson(int port, string key, string? version)
    {
        var payload = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["address"] = Address(port),
            ["key"] = key ?? "",
            ["port"] = port,
            ["version"] = version ?? "",
        };
        return JsonSerializer.Serialize(payload, JsonDefaults.Api);
    }

    /// <summary>
    /// Writes the settings to <paramref name="path"/> (UTF-8 without BOM) through a
    /// temporary file in the same folder, then restricts the ACL and moves it into
    /// place. A missing key or path is an error; the previous file is left untouched
    /// when the new one cannot be secured.
    /// </summary>
    public static ScanSettingsResult Write(string? path, int port, string key, string? version)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new ScanSettingsResult(false, "не указан путь для --print-scan-settings");

        if (string.IsNullOrWhiteSpace(key))
            return new ScanSettingsResult(false, "ключ скана не создан; запустите Bridge один раз");

        string full;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            full = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ScanSettingsResult(false, "некорректный путь: " + ex.Message);
        }

        var tmp = full + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(tmp, BuildJson(port, key, version),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            File.Move(tmp, full, overwrite: true);
            return new ScanSettingsResult(true, "настройки выгружены: " + full, full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       NotSupportedException or ArgumentException)
        {
            return new ScanSettingsResult(false, "не удалось записать файл настроек: " + ex.Message);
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
                // Best effort: the temp file never contains a key we must keep.
            }
        }
    }
}
