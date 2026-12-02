using System.Globalization;

namespace ZnakScanBridge.Core;

/// <summary>
/// Relay traffic of one session. Cheap counters: all-time totals plus 60 one-minute
/// and 60 one-second buckets, so the "last hour"/"last minute" numbers cost O(60).
/// </summary>
public readonly record struct RelayTrafficStats(
    long TotalRequests,
    long TotalBytes,
    long HourRequests,
    long HourBytes,
    long MinuteRequests,
    long MinuteBytes)
{
    public bool IsEmpty => TotalRequests == 0;
}

public sealed class RelayTrafficMeter
{
    private const int HourBuckets = 60;
    private const int MinuteBuckets = 60;

    private struct Bucket
    {
        public long Key;
        public long Requests;
        public long Bytes;
    }

    private readonly object _gate = new();
    private readonly Bucket[] _minutes = new Bucket[HourBuckets];
    private readonly Bucket[] _seconds = new Bucket[MinuteBuckets];
    private long _totalRequests;
    private long _totalBytes;

    /// <summary>Records one HTTP request and its (estimated) bytes.</summary>
    public void Record(long requestBytes, long responseBytes, DateTimeOffset now)
    {
        var bytes = Math.Max(0, requestBytes) + Math.Max(0, responseBytes);
        var seconds = now.ToUnixTimeSeconds();
        lock (_gate)
        {
            _totalRequests++;
            _totalBytes += bytes;

            Add(_seconds, seconds, bytes);
            Add(_minutes, seconds / 60, bytes);
        }
    }

    public RelayTrafficStats Snapshot(DateTimeOffset now)
    {
        var seconds = now.ToUnixTimeSeconds();
        var minuteKey = seconds / 60;
        long hourRequests = 0, hourBytes = 0, minuteRequests = 0, minuteBytes = 0;

        lock (_gate)
        {
            foreach (var bucket in _minutes)
            {
                if (bucket.Key > minuteKey - HourBuckets && bucket.Key <= minuteKey)
                {
                    hourRequests += bucket.Requests;
                    hourBytes += bucket.Bytes;
                }
            }

            foreach (var bucket in _seconds)
            {
                if (bucket.Key > seconds - MinuteBuckets && bucket.Key <= seconds)
                {
                    minuteRequests += bucket.Requests;
                    minuteBytes += bucket.Bytes;
                }
            }

            return new RelayTrafficStats(
                _totalRequests, _totalBytes,
                hourRequests, hourBytes,
                minuteRequests, minuteBytes);
        }
    }

    private static void Add(Bucket[] buckets, long key, long bytes)
    {
        var index = (int)(((key % buckets.Length) + buckets.Length) % buckets.Length);
        ref var bucket = ref buckets[index];
        if (bucket.Key != key)
        {
            bucket.Key = key;
            bucket.Requests = 0;
            bucket.Bytes = 0;
        }

        bucket.Requests++;
        bucket.Bytes += bytes;
    }
}

/// <summary>Compact human text for the phone list and its tooltip.</summary>
public static class RelayTrafficText
{
    public static string Short(RelayTrafficStats stats)
    {
        if (stats.IsEmpty)
            return "—";

        return $"{stats.TotalRequests:N0} · ~{Bytes(stats.TotalBytes)} · {stats.MinuteRequests}/мин";
    }

    public static string Detail(RelayTrafficStats stats)
    {
        return $"Запросов: {stats.TotalRequests:N0}, ~{Bytes(stats.TotalBytes)}\n" +
               $"За час: {stats.HourRequests:N0}, ~{Bytes(stats.HourBytes)}\n" +
               $"За минуту: {stats.MinuteRequests:N0}, ~{Bytes(stats.MinuteBytes)}";
    }

    public static string Bytes(long bytes)
    {
        if (bytes < 1024)
            return bytes.ToString(CultureInfo.InvariantCulture) + " Б";
        if (bytes < 1024 * 1024)
            return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " КБ";
        return (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " МБ";
    }
}
