using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// Durable relay cursor/outbox. Contains ids and file names, never tokens,
/// keys or file contents.
/// </summary>
public sealed class RelayStateStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private RelayRuntimeState _state = new();

    public RelayStateStore(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
        Load();
    }

    public string Path => _path;

    public RelayRuntimeState Current { get { lock (_gate) return _state.Clone(); } }

    public void ResetForSession(string? sid, bool keepQueue)
    {
        lock (_gate)
        {
            var queue = keepQueue ? _state.Queue.Distinct(StringComparer.Ordinal).ToList() : new List<string>();
            _state = new RelayRuntimeState
            {
                Sid = sid,
                Queue = queue,
            };
            SaveLocked();
        }
    }

    public void Update(Action<RelayRuntimeState> mutate)
    {
        lock (_gate)
        {
            mutate(_state);
            Trim(_state);
            SaveLocked();
        }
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
                var loaded = JsonSerializer.Deserialize<RelayRuntimeState>(json, JsonDefaults.Config);
                if (loaded is not null)
                    _state = loaded;
                Trim(_state);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _state = new RelayRuntimeState();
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
            var json = JsonSerializer.Serialize(_state, JsonDefaults.Config);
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
    }
}

public sealed class RelayRuntimeState
{
    public string? Sid { get; set; }
    public string? After { get; set; }
    public string? PhonePublicKey { get; set; }
    public List<string> Queue { get; set; } = new();
    public List<string> Sent { get; set; } = new();
    public List<string> PendingAcks { get; set; } = new();
    public List<string> Processed { get; set; } = new();
    public DateTimeOffset? LastTransferAt { get; set; }
    public string? LastTransferName { get; set; }
    public string? LastTransferDirection { get; set; }

    public RelayRuntimeState Clone() => new()
    {
        Sid = Sid,
        After = After,
        PhonePublicKey = PhonePublicKey,
        Queue = Queue.ToList(),
        Sent = Sent.ToList(),
        PendingAcks = PendingAcks.ToList(),
        Processed = Processed.ToList(),
        LastTransferAt = LastTransferAt,
        LastTransferName = LastTransferName,
        LastTransferDirection = LastTransferDirection,
    };
}
