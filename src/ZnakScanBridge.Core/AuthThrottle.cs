using System.Collections.Concurrent;

namespace ZnakScanBridge.Core;

/// <summary>
/// Simple per-IP brute-force throttle for token/pairing attempts.
/// In-memory only; resets when the bridge restarts.
/// </summary>
public sealed class AuthThrottle
{
    private sealed class Entry
    {
        public int Failures;
        public DateTimeOffset WindowStart;
        public DateTimeOffset? BlockedUntil;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _limit;
    private readonly TimeSpan _window;
    private readonly TimeSpan _block;
    private readonly TimeProvider _time;

    public AuthThrottle(int limit = 20, TimeSpan? window = null, TimeSpan? block = null, TimeProvider? time = null)
    {
        _limit = Math.Max(1, limit);
        _window = window ?? TimeSpan.FromMinutes(5);
        _block = block ?? TimeSpan.FromMinutes(1);
        _time = time ?? TimeProvider.System;
    }

    public bool IsBlocked(string key)
    {
        var now = _time.GetUtcNow();
        if (!_entries.TryGetValue(key, out var e) || e.BlockedUntil is null)
            return false;

        if (e.BlockedUntil > now)
            return true;

        _entries.TryRemove(key, out _);
        return false;
    }

    public void RegisterFailure(string key)
    {
        var now = _time.GetUtcNow();
        var entry = _entries.GetOrAdd(key, _ => new Entry { WindowStart = now });

        lock (entry)
        {
            if (now - entry.WindowStart > _window)
            {
                entry.WindowStart = now;
                entry.Failures = 0;
            }

            entry.Failures++;
            if (entry.Failures >= _limit)
                entry.BlockedUntil = now + _block;
        }
    }

    public void Reset(string key) => _entries.TryRemove(key, out _);

    public void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var pair in _entries)
        {
            if (pair.Value.BlockedUntil is { } until && until <= now)
                _entries.TryRemove(pair.Key, out _);
            else if (now - pair.Value.WindowStart > _window && pair.Value.BlockedUntil is null)
                _entries.TryRemove(pair.Key, out _);
        }
    }
}
