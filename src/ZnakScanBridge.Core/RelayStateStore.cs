using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// Durable relay cursor/outbox for every internet-mode phone, kept in one
/// <c>relay-state.json</c> as <c>{ sid: state }</c>. Contains ids and file names,
/// never tokens, keys or file contents.
/// </summary>
public sealed class RelayStateFile
{
    private sealed class Model
    {
        public int Version { get; set; } = 2;
        public Dictionary<string, RelayRuntimeState> Sessions { get; set; } = new(StringComparer.Ordinal);
    }

    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, RelayRuntimeState> _sessions = new(StringComparer.Ordinal);

    public RelayStateFile(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
        Load();
    }

    public string Path => _path;

    /// <summary>True when the file was in the ≤1.3.1 flat format and was rewritten.</summary>
    public bool MigratedFromLegacy { get; private set; }

    /// <summary>Handle for one relay session (phone).</summary>
    public RelayStateStore ForSession(string sid) => new(this, SessionKey(sid));

    public RelayRuntimeState Current(string sid)
    {
        var key = SessionKey(sid);
        lock (_gate)
        {
            return _sessions.TryGetValue(key, out var state) ? state.Clone() : new RelayRuntimeState { Sid = sid };
        }
    }

    public void Update(string sid, Action<RelayRuntimeState> mutate)
    {
        var key = SessionKey(sid);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out var state))
            {
                state = new RelayRuntimeState { Sid = sid };
                _sessions[key] = state;
            }

            mutate(state);
            Trim(state);
            SaveLocked();
        }
    }

    public void RemoveSession(string sid)
    {
        var key = SessionKey(sid);
        lock (_gate)
        {
            if (_sessions.Remove(key))
                SaveLocked();
        }
    }

    private static string SessionKey(string? sid) =>
        string.IsNullOrWhiteSpace(sid) ? "" : sid.Trim().ToLowerInvariant();

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path))
                    return;

                var json = File.ReadAllText(_path);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new JsonException("relay state must be an object");

                if (root.TryGetProperty("sessions", out var sessions) &&
                    sessions.ValueKind == JsonValueKind.Object)
                {
                    var model = JsonSerializer.Deserialize<Model>(json, JsonDefaults.Config);
                    if (model?.Sessions is null)
                        return;

                    _sessions = new Dictionary<string, RelayRuntimeState>(StringComparer.Ordinal);
                    foreach (var (sid, state) in model.Sessions)
                    {
                        if (state is null)
                            continue;
                        state.Sid ??= sid;
                        Trim(state);
                        _sessions[SessionKey(sid.Length > 0 ? sid : state.Sid)] = state;
                    }
                    return;
                }

                // ≤1.3.0 kept one session per file: migrate it to { sid: state }.
                var legacy = JsonSerializer.Deserialize<RelayRuntimeState>(json, JsonDefaults.Config);
                if (legacy is null)
                    return;

                Trim(legacy);
                _sessions = new Dictionary<string, RelayRuntimeState>(StringComparer.Ordinal)
                {
                    [SessionKey(legacy.Sid)] = legacy,
                };
                MigratedFromLegacy = true;
                SaveLocked();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _sessions = new Dictionary<string, RelayRuntimeState>(StringComparer.Ordinal);
                TryDeleteBadFile();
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

            var model = new Model { Sessions = _sessions };
            var json = JsonSerializer.Serialize(model, JsonDefaults.Config);
            var tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Runtime state is best effort; the next loop will retry.
        }
    }

    private void TryDeleteBadFile()
    {
        try
        {
            if (File.Exists(_path))
                File.Move(_path, _path + $".bad-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
        }
        catch { /* ignore */ }
    }

    private static void Trim(RelayRuntimeState state)
    {
        state.Queue ??= new List<string>();
        state.Sent ??= new List<string>();
        state.PendingAcks ??= new List<string>();
        state.Processed ??= new List<string>();

        state.Queue = state.Queue.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).Take(1000).ToList();
        state.Sent = state.Sent.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).TakeLast(2000).ToList();
        state.PendingAcks = state.PendingAcks.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).TakeLast(200).ToList();
        state.Processed = state.Processed.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).TakeLast(500).ToList();
        // The timestamp marks the oldest protocol ack still waiting for delivery.
        // Without pending acks it carries no meaning and must not survive forever.
        if (state.PendingAcks.Count == 0)
            state.PendingAcksSince = null;
    }
}

/// <summary>Typed handle for one relay session's runtime state inside <see cref="RelayStateFile"/>.</summary>
public sealed class RelayStateStore
{
    private readonly RelayStateFile _file;
    private readonly string _sid;

    internal RelayStateStore(RelayStateFile file, string sid)
    {
        _file = file;
        _sid = sid;
    }

    public string Path => _file.Path;
    public string Sid => _sid;

    public RelayRuntimeState Current => _file.Current(_sid);

    public void Update(Action<RelayRuntimeState> mutate) => _file.Update(_sid, mutate);
}

public sealed class RelayRuntimeState
{
    public string? Sid { get; set; }
    public string? After { get; set; }
    public string? PhonePublicKey { get; set; }
    /// <summary>Stable per-installation hash reported by the relay (hmac:…).</summary>
    public string? PhoneDeviceId { get; set; }
    /// <summary>
    /// Operator-visible name the phone reported inside its encrypted messages
    /// («Приёмка Иван»). Null until the first message from a new build; the
    /// session label remains the fallback for older phones.
    /// </summary>
    public string? PhoneDisplayName { get; set; }
    public List<string> Queue { get; set; } = new();
    public List<string> Sent { get; set; } = new();
    public List<string> PendingAcks { get; set; } = new();
    /// <summary>
    /// When the oldest entry in <see cref="PendingAcks"/> was queued. Protocol acks
    /// are not user work: after <c>PendingAckMaxAge</c> they are dropped instead of
    /// blocking the idle/update path and spamming the relay forever.
    /// </summary>
    public DateTimeOffset? PendingAcksSince { get; set; }
    public List<string> Processed { get; set; } = new();
    public DateTimeOffset? LastTransferAt { get; set; }
    public string? LastTransferName { get; set; }
    public string? LastTransferDirection { get; set; }

    /// <summary>Last license status reported by the phone; informational only.</summary>
    public RelayLicenseReport? License { get; set; }

    /// <summary>True once a phone ever joined this session (never returns to the 4 s QR window).</summary>
    public bool EverConnected { get; set; }

    /// <summary>
    /// Phone asked to stop internet task delivery (<c>progress kind="pause"</c>);
    /// cleared by <c>resume</c>. Persisted so a Bridge restart does not reset it.
    /// </summary>
    public bool Paused { get; set; }

    public RelayRuntimeState Clone() => new()
    {
        Sid = Sid,
        After = After,
        PhonePublicKey = PhonePublicKey,
        PhoneDeviceId = PhoneDeviceId,
        PhoneDisplayName = PhoneDisplayName,
        Queue = Queue.ToList(),
        Sent = Sent.ToList(),
        PendingAcks = PendingAcks.ToList(),
        PendingAcksSince = PendingAcksSince,
        Processed = Processed.ToList(),
        LastTransferAt = LastTransferAt,
        LastTransferName = LastTransferName,
        LastTransferDirection = LastTransferDirection,
        License = License,
        EverConnected = EverConnected,
        Paused = Paused,
    };
}
