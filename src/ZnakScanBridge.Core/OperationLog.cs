namespace ZnakScanBridge.Core;

public sealed record OperationEntry(
    DateTimeOffset Time,
    string Kind,
    string Detail,
    string? Ip,
    bool Ok,
    string? Device = null,
    string? Path = null);

/// <summary>In-memory ring of recent operations, shown in /status and the tray window.</summary>
public sealed class OperationLog
{
    private readonly object _gate = new();
    private readonly Queue<OperationEntry> _items = new();
    private readonly int _limit;
    private readonly TimeProvider _time;

    public OperationLog(int limit = 100, TimeProvider? time = null)
    {
        _limit = Math.Max(10, limit);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised for each new entry, after it is stored. UI subscribers marshal to their thread.</summary>
    public event Action<OperationEntry>? Added;

    public void Add(string kind, string detail, string? ip = null, bool ok = true,
        string? device = null, string? path = null)
    {
        var entry = new OperationEntry(_time.GetUtcNow(), kind, detail, ip, ok, device, path);
        lock (_gate)
        {
            _items.Enqueue(entry);
            while (_items.Count > _limit)
                _items.Dequeue();
        }

        try { Added?.Invoke(entry); } catch { /* subscriber must not break logging */ }
    }

    public IReadOnlyList<OperationEntry> Snapshot(int count = 30)
    {
        lock (_gate)
        {
            return _items
                .Skip(Math.Max(0, _items.Count - Math.Max(1, count)))
                .Reverse()
                .ToArray();
        }
    }
}
