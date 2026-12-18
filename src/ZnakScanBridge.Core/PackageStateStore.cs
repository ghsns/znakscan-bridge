namespace ZnakScanBridge.Core;

public static class PackageStatus
{
    public const string Pending = "pending";
    public const string Claimed = "claimed";
    public const string Done = "done";
    public const string Missing = "missing";
}

public sealed class PackageState
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public string Status { get; set; } = PackageStatus.Pending;
    public string? ClaimedBy { get; set; }
    public string? ClaimedByName { get; set; }
    public DateTimeOffset? ClaimedAt { get; set; }
    public DateTimeOffset? ClaimExpiresAt { get; set; }
    /// <summary>Relay send-in-progress marker: cleared/confirmed after a successful POST.</summary>
    public DateTimeOffset? RelaySendStartedAt { get; set; }
    public DateTimeOffset? ResultReceivedAt { get; set; }
    public string? ResultName { get; set; }
    public string? ResultPath { get; set; }
    public string? ResultSha256 { get; set; }
    public long? ResultSize { get; set; }
    /// <summary>Document number from the task (`doc` column or `task_&lt;doc&gt;_&lt;ts&gt;` name).</summary>
    public string? Doc { get; set; }
    /// <summary><see cref="TaskKind.Task"/> or <see cref="TaskKind.Collect"/> (meta-only request).</summary>
    public string Kind { get; set; } = TaskKind.Task;
    /// <summary>Request id (collect or HTTP <c>type=task</c>), unique among active packages.</summary>
    public string? RequestId { get; set; }
    /// <summary>Optional human title of a request.</summary>
    public string? Title { get; set; }
    /// <summary>Warehouse scenario of an HTTP <c>type=task</c> package (receiving, shipping, …).</summary>
    public string? Scenario { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
    public string? ProcessedPath { get; set; }
    public bool DeletedAfterProcess { get; set; }
    /// <summary>
    /// When 1С picked the collect result up through <c>DELETE /scan/task</c>.
    /// The package itself stays in state.json (history and idempotent deletes);
    /// only the result file in Out is removed. Null in older state.json files.
    /// </summary>
    public DateTimeOffset? ConsumedAt { get; set; }
    /// <summary>Device id that sent the result (same form as ClaimedBy). Null in old state.json.</summary>
    public string? ResultById { get; set; }
    /// <summary>Operator-visible phone name that sent the result.</summary>
    public string? ResultByName { get; set; }
    /// <summary>When the result was saved (equal to ResultReceivedAt for new results).</summary>
    public DateTimeOffset? ResultAt { get; set; }

    public PackageState Clone() => (PackageState)MemberwiseClone();
}

public sealed class PackageStateFile
{
    public int Version { get; set; } = 1;
    public Dictionary<string, PackageState> Tasks { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Thrown when state.json cannot be persisted; the in-memory state has been rolled back.</summary>
public sealed class PackageStateSaveException : IOException
{
    public PackageStateSaveException(string message, Exception inner) : base(message, inner) { }
}

public sealed class PackageStateStore : IDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private PackageStateFile _data = new();
    private PackageStateFile _persisted = new();
    private bool _dirty;
    private bool _loaded;

    public PackageStateStore(string path)
    {
        _path = path;
    }

    public string? LoadWarning { get; private set; }
    public string? LastSaveError { get; private set; }

    public PackageState? Get(string id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _data.Tasks.TryGetValue(id, out var state) ? state.Clone() : null;
        }
    }

    public IReadOnlyList<PackageState> All()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _data.Tasks.Values.Select(s => s.Clone()).ToArray();
        }
    }

    public void Put(PackageState state)
    {
        lock (_gate)
        {
            EnsureLoaded();
            _data.Tasks[state.Id] = state.Clone();
            _dirty = true;
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_data.Tasks.Remove(id))
                _dirty = true;
        }
    }

    public void MarkDirty()
    {
        lock (_gate) _dirty = true;
    }

    public void SaveIfDirty()
    {
        lock (_gate)
        {
            if (!_dirty)
                return;
            EnsureLoaded();
            SaveLocked();
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            EnsureLoaded();
            SaveLocked();
        }
    }

    public void Flush() => SaveIfDirty();

    private void SaveLocked()
    {
        var tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = System.Text.Json.JsonSerializer.Serialize(_data, JsonDefaults.Config);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
            _persisted = CloneFile(_data);
            _dirty = false;
            LastSaveError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            // Roll back all in-memory mutations since the last successful save so
            // callers never report success for a state that was not persisted.
            _data = CloneFile(_persisted);
            _dirty = false;
            LastSaveError = $"Не удалось сохранить state.json: {ex.Message}";
            throw new PackageStateSaveException(LastSaveError, ex);
        }
    }

    private static PackageStateFile CloneFile(PackageStateFile source)
    {
        var clone = new PackageStateFile { Version = source.Version };
        foreach (var pair in source.Tasks)
            clone.Tasks[pair.Key] = pair.Value.Clone();
        return clone;
    }

    private void EnsureLoaded()
    {
        if (_loaded)
            return;
        _loaded = true;

        if (!File.Exists(_path))
        {
            _persisted = CloneFile(_data);
            return;
        }

        try
        {
            var json = File.ReadAllText(_path);
            var data = System.Text.Json.JsonSerializer.Deserialize<PackageStateFile>(json, JsonDefaults.Config);
            if (data?.Tasks is not null)
            {
                _data = data;
                _data.Tasks = new Dictionary<string, PackageState>(data.Tasks, StringComparer.Ordinal);
            }
        }
        catch (Exception ex)
        {
            LoadWarning = $"state.json повреждён ({ex.Message}); очередь восстановлена по папке In.";
            try
            {
                File.Move(_path, _path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), overwrite: true);
            }
            catch { /* ignore */ }
        }

        _persisted = CloneFile(_data);
    }

    public void Dispose()
    {
        try { SaveIfDirty(); } catch { /* owner logs on Flush; dispose must not throw */ }
    }

    public void Prune(DateTimeOffset now, int doneRetentionDays = 30, int maxEntries = 2000)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var cutoff = now.AddDays(-doneRetentionDays);
            foreach (var pair in _data.Tasks.ToArray())
            {
                var s = pair.Value;
                if (s.Status == PackageStatus.Done && s.DoneAt is { } done && done < cutoff)
                {
                    _data.Tasks.Remove(pair.Key);
                    _dirty = true;
                }
                else if (s.Status == PackageStatus.Missing && s.FirstSeenAt < cutoff)
                {
                    _data.Tasks.Remove(pair.Key);
                    _dirty = true;
                }
            }

            if (_data.Tasks.Count > maxEntries)
            {
                var remove = _data.Tasks.Values
                    .Where(s => s.Status is PackageStatus.Done or PackageStatus.Missing)
                    .OrderBy(s => s.FirstSeenAt)
                    .Take(_data.Tasks.Count - maxEntries)
                    .Select(s => s.Id)
                    .ToArray();
                foreach (var id in remove)
                {
                    _data.Tasks.Remove(id);
                    _dirty = true;
                }
            }

            SaveIfDirty();
        }
    }
}
