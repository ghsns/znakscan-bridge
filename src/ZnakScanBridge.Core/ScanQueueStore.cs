using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>Один «сырой» скан, попавший в очередь для 1С.</summary>
public sealed class ScanCode
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public DateTimeOffset Ts { get; set; }
    public string? Device { get; set; }

    public ScanCode Clone() => new()
    {
        Id = Id,
        Code = Code,
        Ts = Ts,
        Device = Device,
    };
}

public sealed record ScanBatch(
    IReadOnlyList<ScanCode> Codes,
    long NextAfter,
    bool Lost,
    long EarliestId,
    long LatestId);

public sealed record ScanQueueState(int Count, long EarliestId, long LatestId, long NextId);

public sealed class ScanQueueOptions
{
    /// <summary>Сколько последних кодов хранить (окно ротации).</summary>
    public int Capacity { get; init; } = 5000;
    /// <summary>Сколько живёт код. По умолчанию сутки.</summary>
    public TimeSpan Ttl { get; init; } = TimeSpan.FromHours(24);
    /// <summary>Шаг long-poll: 200–500 мс по требованию прототипа.</summary>
    public TimeSpan PollStep { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>Максимальная длина принимаемого кода маркировки.</summary>
    public int MaxCodeLength { get; init; } = 4096;
}

/// <summary>
/// Durable-очередь сканов для 1С: монотонный id, окно N, TTL, ротация и
/// long-poll. Состояние хранится одним JSON-файлом в %APPDATA%\ZnakScanBridge
/// (путь задаётся снаружи), запись атомарная (temp + move).
/// Очередь переживает рестарт: next_id и сами коды сохраняются на диск.
/// </summary>
public sealed class ScanQueueStore
{
    private sealed class QueueFile
    {
        public long NextId { get; set; } = 1;
        public List<ScanCode> Codes { get; set; } = new();
    }

    private readonly object _gate = new();
    private readonly string _path;
    private readonly ScanQueueOptions _options;
    private readonly TimeProvider _time;
    private readonly List<ScanCode> _codes = new();
    private long _nextId = 1;
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public ScanQueueStore(string? path = null, ScanQueueOptions? options = null, TimeProvider? time = null)
    {
        _path = System.IO.Path.GetFullPath(string.IsNullOrWhiteSpace(path)
            ? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ZnakScanBridge",
                "scan-queue.json")
            : path);
        _options = options ?? new ScanQueueOptions();
        _options = new ScanQueueOptions
        {
            Capacity = Math.Max(1, _options.Capacity),
            Ttl = _options.Ttl <= TimeSpan.Zero ? TimeSpan.FromHours(24) : _options.Ttl,
            PollStep = _options.PollStep <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(250) : _options.PollStep,
            MaxCodeLength = Math.Max(1, _options.MaxCodeLength),
        };
        _time = time ?? TimeProvider.System;

        LoadWarning = Load();
        Prune(_time.GetUtcNow());
    }

    public string FilePath => _path;
    /// <summary>Непусто, если файл очереди был повреждён и создан заново.</summary>
    public string? LoadWarning { get; }

    public ScanQueueOptions Options => _options;

    /// <summary>Добавляет скан и возвращает сохранённую запись с id.</summary>
    public ScanCode Append(string code, DateTimeOffset? ts = null, string? device = null)
    {
        var cleaned = CleanCode(code);
        if (cleaned.Length == 0)
            throw new ArgumentException("Код пуст.", nameof(code));

        var now = _time.GetUtcNow();
        var deviceName = CleanDevice(device);
        ScanCode saved;
        lock (_gate)
        {
            PruneLocked(now);

            var nextIdBefore = _nextId;
            var removed = new List<ScanCode>();
            saved = new ScanCode
            {
                Id = _nextId++,
                Code = cleaned,
                Ts = ts ?? now,
                Device = deviceName,
            };
            _codes.Add(saved);

            while (_codes.Count > _options.Capacity)
            {
                removed.Add(_codes[0]);
                _codes.RemoveAt(0);
            }

            try
            {
                SaveLocked();
            }
            catch
            {
                // Roll back so a failed save returns an error without leaving a
                // phantom scan in memory that a retry would duplicate.
                if (_codes.Count > 0 && ReferenceEquals(_codes[^1], saved))
                    _codes.RemoveAt(_codes.Count - 1);
                if (removed.Count > 0)
                    _codes.InsertRange(0, removed);
                _nextId = nextIdBefore;
                throw;
            }
        }

        return saved.Clone();
    }

    /// <summary>Читает коды после курсора; при потере окна возвращает lost и earliest_id.</summary>
    public ScanBatch ReadAfter(long afterId, int limit)
    {
        if (afterId < 0)
            throw new ArgumentOutOfRangeException(nameof(afterId));
        limit = Math.Clamp(limit, 1, 100);

        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return ReadAfterLocked(afterId, limit);
        }
    }

    /// <summary>
    /// Long-poll: сразу возвращает накопленное, иначе опрашивает очередь с шагом
    /// <see cref="ScanQueueOptions.PollStep"/> до истечения wait.
    /// </summary>
    public async Task<ScanBatch> WaitForCodesAsync(
        long afterId,
        int limit,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        var batch = ReadAfter(afterId, limit);
        if (batch.Codes.Count > 0 || wait <= TimeSpan.Zero)
            return batch;

        var deadline = DateTimeOffset.UtcNow + wait;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return batch;

            var step = remaining < _options.PollStep ? remaining : _options.PollStep;
            await Task.Delay(step, cancellationToken).ConfigureAwait(false);

            batch = ReadAfter(afterId, limit);
            if (batch.Codes.Count > 0)
                return batch;
        }
    }

    public ScanQueueState GetState()
    {
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return StateLocked();
        }
    }

    private ScanBatch ReadAfterLocked(long afterId, int limit)
    {
        var earliest = _codes.Count > 0 ? _codes[0].Id : 0;
        var latest = _codes.Count > 0 ? _codes[^1].Id : 0;

        // after=0 — первый запуск: отдаём всё доступное без «потери». Потеря
        // фиксируется только когда клиент уже имел курсор, а часть окна уехала.
        var lost = afterId > 0 && earliest > 0 && afterId < earliest - 1;

        var selected = new List<ScanCode>();
        foreach (var item in _codes)
        {
            if (item.Id <= afterId)
                continue;
            selected.Add(item.Clone());
            if (selected.Count >= limit)
                break;
        }

        var nextAfter = selected.Count > 0 ? selected[^1].Id : afterId;
        return new ScanBatch(selected, nextAfter, lost, earliest, latest);
    }

    private ScanQueueState StateLocked() => new(
        _codes.Count,
        _codes.Count > 0 ? _codes[0].Id : 0,
        _codes.Count > 0 ? _codes[^1].Id : 0,
        _nextId);

    private void Prune(DateTimeOffset now)
    {
        lock (_gate)
            PruneLocked(now);
    }

    private void PruneLocked(DateTimeOffset now)
    {
        // Не пересчитываем TTL на каждый long-poll тик чаще раза в секунду.
        if (_lastPrune != DateTimeOffset.MinValue && now - _lastPrune < TimeSpan.FromSeconds(1))
            return;

        _lastPrune = now;
        var cutoff = now - _options.Ttl;
        var removed = _codes.RemoveAll(c => c.Ts < cutoff);
        while (_codes.Count > _options.Capacity)
        {
            _codes.RemoveAt(0);
            removed++;
        }

        if (removed > 0)
        {
            try { SaveLocked(); } catch { /* запись — best effort, очередь живёт в памяти */ }
        }
    }

    private string? Load()
    {
        if (!File.Exists(_path))
            return null;

        try
        {
            var json = File.ReadAllText(_path);
            var file = JsonSerializer.Deserialize<QueueFile>(json, JsonDefaults.Config);
            if (file?.Codes is null)
                return null;

            _nextId = Math.Max(1, file.NextId);
            _codes.Clear();
            foreach (var code in file.Codes
                         .Where(c => c is not null && c.Id > 0 && !string.IsNullOrWhiteSpace(c.Code))
                         .OrderBy(c => c.Id))
            {
                _codes.Add(code);
                if (code.Id >= _nextId)
                    _nextId = code.Id + 1;
            }

            while (_codes.Count > _options.Capacity)
                _codes.RemoveAt(0);

            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var bad = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(_path) ?? ".",
                $"scan-queue.bad-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            try { File.Move(_path, bad, overwrite: true); } catch { /* best effort */ }
            _codes.Clear();
            _nextId = 1;
            return $"Файл очереди сканов повреждён ({ex.Message}); создан новый. Старый сохранён как {System.IO.Path.GetFileName(bad)}.";
        }
    }

    private void SaveLocked()
    {
        var dir = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var file = new QueueFile { NextId = _nextId, Codes = _codes };
        var json = JsonSerializer.Serialize(file, JsonDefaults.Config);
        var tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    private string CleanCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "";
        var cleaned = new string(code.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > _options.MaxCodeLength
            ? cleaned[.._options.MaxCodeLength]
            : cleaned;
    }

    private static string? CleanDevice(string? device)
    {
        if (string.IsNullOrWhiteSpace(device))
            return null;
        var cleaned = new string(device.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
            return null;
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }
}
