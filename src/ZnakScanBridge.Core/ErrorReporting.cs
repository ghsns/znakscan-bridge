using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZnakScanBridge.Core;

/// <summary>Settings snapshot for the error reporter (reads config each time).</summary>
public sealed record ErrorReportSettings(
    bool Enabled,
    string Endpoint,
    string Key,
    string Version,
    string Os);

/// <summary>One queued error report. Content is already sanitized before it is stored.</summary>
public sealed class ErrorReportEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public string Kind { get; set; } = "error";
    public string Message { get; set; } = "";
    public string Stack { get; set; } = "";
    public string Context { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public int Count { get; set; } = 1;
    public int Attempts { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }

    public ErrorReportEntry Clone() => (ErrorReportEntry)MemberwiseClone();
}

/// <summary>
/// Durable queue of error reports (max 100, duplicates coalesced, 14-day retention).
/// Contains only sanitized text: no tokens, codes, device names or user paths.
/// </summary>
public sealed class ErrorReportQueue
{
    public const int MaxEntries = 100;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    private sealed class Model
    {
        public int Version { get; set; } = 1;
        public List<ErrorReportEntry> Entries { get; set; } = new();
    }

    private readonly object _gate = new();
    private readonly string _path;
    private List<ErrorReportEntry> _entries = new();

    public ErrorReportQueue(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
        Load();
    }

    public string Path => _path;

    public int Count { get { lock (_gate) return _entries.Count; } }

    public IReadOnlyList<ErrorReportEntry> Snapshot()
    {
        lock (_gate)
            return _entries.Select(e => e.Clone()).ToArray();
    }

    /// <summary>Adds a sanitized report; an identical fingerprint is coalesced.</summary>
    public void Enqueue(string kind, string message, string stack, string context, DateTimeOffset now)
    {
        var fingerprint = FingerprintOf(kind, message, stack);
        lock (_gate)
        {
            var existing = _entries.FirstOrDefault(e =>
                string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.LastSeen = now;
                existing.Count++;
                existing.Context = context;
            }
            else
            {
                _entries.Add(new ErrorReportEntry
                {
                    FirstSeen = now,
                    LastSeen = now,
                    Kind = kind,
                    Message = message,
                    Stack = stack,
                    Context = context,
                    Fingerprint = fingerprint,
                });
            }

            PurgeLocked(now);
            TrimLocked();
            SaveLocked();
        }
    }

    public void MarkAttempts(IEnumerable<string> ids, DateTimeOffset now)
    {
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var entry in _entries.Where(e => set.Contains(e.Id)))
            {
                entry.Attempts++;
                entry.LastAttemptAt = now;
            }

            SaveLocked();
        }
    }

    public void Remove(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        lock (_gate)
        {
            if (_entries.RemoveAll(e => set.Contains(e.Id)) == 0)
                return;
            SaveLocked();
        }
    }

    /// <summary>Drops reports older than 14 days; called on load and every flush.</summary>
    public void Purge(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!PurgeLocked(now))
                return;
            SaveLocked();
        }
    }

    private static string FingerprintOf(string kind, string message, string stack)
    {
        var head = stack.Length > 400 ? stack[..400] : stack;
        var raw = Encoding.UTF8.GetBytes(kind + "\n" + message + "\n" + head);
        return Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    }

    private bool PurgeLocked(DateTimeOffset now)
    {
        var cutoff = now - Retention;
        return _entries.RemoveAll(e => e.LastSeen < cutoff) > 0;
    }

    private void TrimLocked()
    {
        if (_entries.Count <= MaxEntries)
            return;
        _entries = _entries
            .OrderByDescending(e => e.LastSeen)
            .Take(MaxEntries)
            .OrderBy(e => e.FirstSeen)
            .ToList();
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path))
                    return;

                var json = File.ReadAllText(_path);
                var model = JsonSerializer.Deserialize<Model>(json, JsonDefaults.Config);
                _entries = model?.Entries?.Where(e => e is not null).ToList() ?? new List<ErrorReportEntry>();
                PurgeLocked(DateTimeOffset.UtcNow);
                TrimLocked();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _entries = new List<ErrorReportEntry>();
                TryMoveBadFile();
            }
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new Model { Entries = _entries }, JsonDefaults.Config);
            var tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: reports are not critical.
        }
    }

    private void TryMoveBadFile()
    {
        try
        {
            if (File.Exists(_path))
                File.Move(_path, _path + $".bad-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
        }
        catch { /* ignore */ }
    }
}

/// <summary>
/// Collects fatal/unhandled errors, sanitizes them, keeps them in a local queue and
/// posts batches to the relay error endpoint. Never blocks or crashes the app when
/// the server is unreachable; content is never written to the log.
/// </summary>
public sealed class ErrorReporter : IDisposable
{
    public const string DefaultEndpoint = "https://relay.znakscan.vip/v1/errors";
    public const int MaxPayloadBytes = 64 * 1024;
    private const int BatchSize = 10;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(5);

    private readonly ErrorReportQueue _queue;
    private readonly BridgeLog? _log;
    private readonly Func<ErrorReportSettings> _settings;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _started;
    private bool _disposed;
    private bool _failureLogged;

    public ErrorReporter(
        string queuePath,
        BridgeLog? log,
        Func<ErrorReportSettings> settings,
        HttpMessageHandler? handler = null,
        TimeProvider? time = null)
    {
        _queue = new ErrorReportQueue(queuePath);
        _log = log;
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public int PendingCount => _queue.Count;

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
                return;
            _started = true;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(async () =>
        {
            // Initial attempt after startup, then every five minutes.
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await FlushAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Never let the reporter break the app.
                }

                try { await Task.Delay(FlushInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, CancellationToken.None);
    }

    /// <summary>Adds an exception report (no-op when reporting is disabled).</summary>
    public void Report(Exception? ex, string kind, string? context = null)
    {
        if (ex is null)
            return;
        ReportMessage(ex.Message, ex.ToString(), kind, context);
    }

    public void ReportMessage(string message, string? stack, string kind, string? context = null)
    {
        try
        {
            var settings = _settings();
            if (!settings.Enabled)
                return;

            var now = _time.GetUtcNow();
            _queue.Enqueue(
                NormalizeKind(kind),
                Sanitize(message, 500),
                Sanitize(stack, 8_000),
                Sanitize(context, 1_000),
                now);
        }
        catch
        {
            // Reporting must never throw.
        }
    }

    public async Task<ErrorFlushResult> FlushAsync(CancellationToken ct = default)
    {
        var settings = _settings();
        var now = _time.GetUtcNow();
        _queue.Purge(now);
        if (!settings.Enabled)
            return new ErrorFlushResult(0, _queue.Count, false);

        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var batch = _queue.Snapshot()
                .OrderBy(e => e.LastSeen)
                .Take(BatchSize)
                .ToArray();
            if (batch.Length == 0)
                return new ErrorFlushResult(0, _queue.Count, true);

            var sent = 0;
            var failed = new List<string>();
            foreach (var entry in batch)
            {
                ct.ThrowIfCancellationRequested();
                var body = BuildPayload(entry, settings);
                if (body is null)
                {
                    failed.Add(entry.Id);
                    continue;
                }

                try
                {
                    using var request = new HttpRequestMessage(
                        HttpMethod.Post, settings.Endpoint)
                    {
                        Content = new ByteArrayContent(body),
                    };
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
                    {
                        CharSet = "utf-8",
                    };
                    if (!string.IsNullOrWhiteSpace(settings.Key))
                        request.Headers.TryAddWithoutValidation("X-Error-Key", settings.Key);
                    request.Headers.TryAddWithoutValidation("User-Agent", "ZnakScanBridge/" + settings.Version);

                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        failed.Add(entry.Id);
                        continue;
                    }

                    _queue.Remove(new[] { entry.Id });
                    sent++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(entry.Id);
                    if (!_failureLogged)
                    {
                        _failureLogged = true;
                        _log?.Warn($"Отчёты об ошибках: сервер недоступен ({ex.GetType().Name}); попробую позже.");
                    }
                    break;
                }
            }

            if (failed.Count > 0)
            {
                _queue.MarkAttempts(failed, now);
            }
            else if (sent > 0)
            {
                _failureLogged = false;
            }

            if (sent > 0)
                _log?.Info($"Отчёты об ошибках: отправлено {sent}, в очереди {_queue.Count}.");

            return new ErrorFlushResult(sent, _queue.Count, failed.Count == 0);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <summary>Payload is capped at 64 KB; long stack/context are truncated first.</summary>
    private static byte[]? BuildPayload(ErrorReportEntry entry, ErrorReportSettings settings)
    {
        var stack = entry.Stack;
        var context = entry.Context;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var payload = new
            {
                app = "bridge",
                version = settings.Version,
                os = settings.Os,
                ts = entry.LastSeen,
                kind = entry.Kind,
                message = entry.Message,
                stack,
                context,
            };
            var body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api);
            if (body.Length <= MaxPayloadBytes)
                return body;

            stack = Truncate(stack, Math.Max(1_000, stack.Length / 2));
            context = Truncate(context, Math.Max(200, context.Length / 2));
            if (stack.Length == 0 && context.Length == 0)
                break;
        }

        return null;
    }

    /// <summary>
    /// Removes secrets, marking codes, device names and user-profile paths. Keeps
    /// version/OS/message/stack structure so the report stays useful.
    /// </summary>
    public static string Sanitize(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var value = text;
        value = Regex.Replace(value, @"v2\.[0-9a-fA-F]{32}\.[A-Za-z0-9._-]{10,}", "<token>");
        value = Regex.Replace(value, @"(?i)(bearer\s+)[A-Za-z0-9._~+/=-]+", "$1<token>");
        value = Regex.Replace(value, @"hmac:[0-9a-fA-F]{8,}", "hmac:<redacted>");
        value = Regex.Replace(value,
            @"(?i)((?:token|secret|password|pwd|api[_-]?key|x-scan-key|x-error-key|authorization)\s*[=:]\s*)[^\s,;""]+",
            "$1<redacted>");
        value = Regex.Replace(value, @"\b\d{20,31}\b", "<code>");
        value = Regex.Replace(value, @"(?i)([A-Z]:\\Users\\)[^\\\s]+", "$1<user>");
        value = Regex.Replace(value, @"(?i)(/home/)[^/\s]+", "$1<user>");
        value = Regex.Replace(value, @"(?i)(x-device-name\s*[:=]\s*)[^\r\n]+", "$1<device>");
        value = Regex.Replace(value, @"(?i)(device_name\s*[=:]\s*)[^\s,;&]+", "$1<device>");

        return Truncate(value, maxLength);
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value ?? "";
        return value[..Math.Max(0, maxLength)] + "…";
    }

    private static string NormalizeKind(string? kind) => kind switch
    {
        "crash" => "crash",
        "update" => "update",
        _ => "error",
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try { _cts?.Cancel(); } catch { /* ignore */ }
        try
        {
            if (_loop is not null)
                _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* best effort */ }
        _cts?.Dispose();
        _flushGate.Dispose();
        _http.Dispose();
    }
}

public readonly record struct ErrorFlushResult(int Sent, int Pending, bool Ok);
