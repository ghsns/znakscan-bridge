using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ZnakScanBridge.Core;

/// <summary>Состояние запроса «Информация о товаре».</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LookupStatus
{
    Pending,
    Ready,
    NotFound,
    Error,
}

/// <summary>Запрос карточки, который телефон передаёт в Bridge (LAN или relay).</summary>
public sealed record LookupInput(string RequestId, string Code, string Format, DateTimeOffset? Ts = null);

/// <summary>Одно поле карточки: только текст, без HTML.</summary>
public sealed class LookupField
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public string? Group { get; set; }

    public LookupField Clone() => new() { Label = Label, Value = Value, Group = Group };
}

/// <summary>Карточка, которую вернула 1С. Хранится до истечения TTL результата.</summary>
public sealed class LookupResult
{
    public string RequestId { get; set; } = "";
    public LookupStatus Status { get; set; }
    public bool Found { get; set; }
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public int TtlSeconds { get; set; } = LookupValidation.DefaultTtlSeconds;
    public List<LookupField> Fields { get; set; } = new();
    public string? ErrorCode { get; set; }
    public string? ErrorText { get; set; }

    public LookupResult Clone() => new()
    {
        RequestId = RequestId,
        Status = Status,
        Found = Found,
        Title = Title,
        Subtitle = Subtitle,
        UpdatedAt = UpdatedAt,
        TtlSeconds = TtlSeconds,
        Fields = Fields?.Where(f => f is not null).Select(f => f.Clone()).ToList() ?? new List<LookupField>(),
        ErrorCode = ErrorCode,
        ErrorText = ErrorText,
    };
}

/// <summary>Сырой результат от 1С до нормализации/санитизации.</summary>
public sealed record LookupResultInput(
    string RequestId,
    LookupStatus Status,
    bool Found,
    string? Title = null,
    string? Subtitle = null,
    DateTimeOffset? UpdatedAt = null,
    int? TtlSeconds = null,
    IReadOnlyList<LookupField>? Fields = null,
    string? ErrorCode = null,
    string? ErrorText = null);

/// <summary>Запись очереди: запрос + (после ответа 1С) карточка.</summary>
public sealed class LookupEntry
{
    public long Id { get; set; }
    public string RequestId { get; set; } = "";
    public string Code { get; set; } = "";
    public string Format { get; set; } = "";
    public string? Device { get; set; }
    /// <summary>Кому принадлежит запрос: <c>relay:&lt;sid&gt;</c> или <c>local:&lt;device_id&gt;</c>.</summary>
    public string? Owner { get; set; }
    public DateTimeOffset Ts { get; set; }
    public LookupStatus Status { get; set; } = LookupStatus.Pending;
    public LookupResult? Result { get; set; }
    public DateTimeOffset? ResultAt { get; set; }
    /// <summary>Синтетический ответ Bridge (таймаут), а не ответ 1С. Поздний ответ 1С его заменяет.</summary>
    public bool Synthetic { get; set; }
    /// <summary>Сессии relay, которым карточка уже доставлена (повторно не шлём).</summary>
    public List<string> RelayedTo { get; set; } = new();

    [JsonIgnore]
    public DateTimeOffset? ResultExpiresAt =>
        ResultAt is { } at && Result is not null
            ? at.AddSeconds(Math.Max(0, Result.TtlSeconds))
            : null;
    public LookupEntry Clone() => new()
    {
        Id = Id,
        RequestId = RequestId,
        Code = Code,
        Format = Format,
        Device = Device,
        Owner = Owner,
        Ts = Ts,
        Status = Status,
        Result = Result?.Clone(),
        ResultAt = ResultAt,
        Synthetic = Synthetic,
        RelayedTo = RelayedTo is null ? new List<string>() : new List<string>(RelayedTo),
    };
}

public sealed record LookupItem(long Id, string RequestId, string Code, string Format, string? Device, DateTimeOffset Ts);

public sealed record LookupBatch(
    IReadOnlyList<LookupItem> Items,
    long NextAfter,
    bool Lost,
    long EarliestId,
    long LatestId);

public sealed record LookupState(
    int Count,
    int Pending,
    int Ready,
    int NotFound,
    int Error,
    long EarliestId,
    long LatestId,
    long NextId,
    int Capacity);

public sealed record LookupAppendOutcome(
    int Accepted,
    int Duplicates,
    IReadOnlyList<string> Rejected,
    bool QueueFull,
    bool RateLimited);

public sealed record LookupResultsOutcome(int Accepted, IReadOnlyList<string> Unknown);

public sealed record LookupPollOutcome(IReadOnlyList<LookupResult> Results, IReadOnlyList<string> Pending);

public sealed class LookupOptions
{
    /// <summary>Сколько последних запросов хранить (окно ротации).</summary>
    public int Capacity { get; init; } = 1000;
    /// <summary>TTL запроса, пока 1С не ответила (по продуктовому плану — 600 с, 10 минут).</summary>
    public TimeSpan RequestTtl { get; init; } = TimeSpan.FromSeconds(600);
    /// <summary>Сколько ещё держать просроченный запрос для позднего ответа/опроса.</summary>
    public TimeSpan PendingGrace { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>TTL синтетической ошибки «таймаут».</summary>
    public int ExpiredResultTtlSeconds { get; init; } = 300;
    /// <summary>TTL карточки 1С по умолчанию и границы (совпадают с 1С).</summary>
    public int DefaultResultTtlSeconds { get; init; } = LookupValidation.DefaultTtlSeconds;
    /// <summary>Не больше стольких незакрытых запросов от одного устройства.</summary>
    public int MaxPendingPerOwner { get; init; } = 50;
    /// <summary>Не больше стольких новых запросов от одного устройства в минуту.</summary>
    public int MaxRequestsPerMinute { get; init; } = 240;
    /// <summary>Шаг long-poll.</summary>
    public TimeSpan PollStep { get; init; } = TimeSpan.FromMilliseconds(250);
    public int MaxCodeLength { get; init; } = LookupValidation.MaxCodeLength;
}

/// <summary>Нормализация и ограничения карточки: защита от HTML и слишком больших ответов.</summary>
public static class LookupValidation
{
    public const int MaxCodeLength = 4096;
    public const int MaxRequestIdLength = 128;
    public const int MaxFields = 100;
    public const int MaxLabel = 80;
    public const int MaxValue = 2000;
    public const int MaxGroup = 80;
    public const int MaxTitle = 200;
    public const int MaxSubtitle = 300;
    public const int MaxErrorCode = 64;
    public const int MaxErrorText = 300;
    public const int MinTtlSeconds = 30;
    public const int MaxTtlSeconds = 604800;
    public const int DefaultTtlSeconds = 86400;
    /// <summary>Бюджет текста одной карточки (без JSON-обвязки).</summary>
    public const int MaxResultChars = 60_000;

    private static readonly Regex HtmlTag = new("<[^>]*>", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Строка кода: без управляющих символов, длина ограничена; HTML не вырезаем — это данные, не разметка.</summary>
    public static string CleanCode(string? raw, int max = MaxCodeLength)
    {
        var cleaned = StripControls(raw).Trim();
        return Truncate(cleaned, max);
    }

    /// <summary>request_id — ключ идемпотентности; регистр сохраняем.</summary>
    public static string CleanRequestId(string? raw) =>
        Truncate(StripControls(raw).Trim(), MaxRequestIdLength);

    /// <summary>Текст карточки: управляющие символы убираются, HTML-теги вырезаются, длина обрезается.</summary>
    public static string CleanText(string? raw, int max)
    {
        if (string.IsNullOrEmpty(raw))
            return "";

        var text = HtmlTag.Replace(raw, " ");
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
                continue;
            }
            if (char.IsControl(ch))
                continue;
            sb.Append(ch);
        }

        return Truncate(sb.ToString().Trim(), max);
    }

    public static bool TryNormalizeFormat(string? raw, out string format)
    {
        format = "";
        var key = (raw ?? "").Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
        switch (key)
        {
            case "qrcode":
            case "qr":
                format = "QRCode";
                return true;
            case "datamatrix":
            case "dm":
                format = "DataMatrix";
                return true;
            case "ean13":
                format = "EAN13";
                return true;
            case "ean8":
                format = "EAN8";
                return true;
            case "upca":
            case "upc":
                format = "UPCA";
                return true;
            case "code128":
                format = "Code128";
                return true;
            default:
                return false;
        }
    }

    public static bool TryParseStatus(string? raw, out LookupStatus status)
    {
        status = LookupStatus.Error;
        var key = (raw ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        switch (key)
        {
            case "pending":
                status = LookupStatus.Pending;
                return true;
            case "ready":
                status = LookupStatus.Ready;
                return true;
            case "not_found":
            case "notfound":
                status = LookupStatus.NotFound;
                return true;
            case "error":
                status = LookupStatus.Error;
                return true;
            default:
                return false;
        }
    }

    public static string StatusText(LookupStatus status) => status switch
    {
        LookupStatus.Ready => "ready",
        LookupStatus.NotFound => "not_found",
        LookupStatus.Error => "error",
        _ => "pending",
    };

    public static string CleanErrorCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "lookup_error";

        var sb = new StringBuilder(Math.Min(raw.Length, MaxErrorCode));
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= MaxErrorCode)
                break;
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.')
                sb.Append(char.ToLowerInvariant(ch));
            else if (char.IsWhiteSpace(ch))
                sb.Append('_');
        }

        return sb.Length == 0 ? "lookup_error" : sb.ToString();
    }

    /// <summary>Нормализует результат 1С: статус, поля, TTL и общий размер карточки.</summary>
    public static LookupResult NormalizeResult(string requestId, LookupResultInput input, DateTimeOffset now)
    {
        var status = input.Status;
        if (status == LookupStatus.Pending)
            status = LookupStatus.Ready;

        var fields = new List<LookupField>();
        var source = input.Fields ?? Array.Empty<LookupField>();
        foreach (var field in source)
        {
            if (field is null || fields.Count >= MaxFields)
                break;

            var label = CleanText(field.Label, MaxLabel);
            var value = CleanText(field.Value, MaxValue);
            var group = CleanText(field.Group, MaxGroup);
            if (label.Length == 0 && value.Length == 0)
                continue;

            fields.Add(new LookupField
            {
                Label = label,
                Value = value,
                Group = group.Length == 0 ? null : group,
            });
        }

        var title = status == LookupStatus.Ready ? CleanText(input.Title, MaxTitle) : "";
        var subtitle = status == LookupStatus.Ready ? CleanText(input.Subtitle, MaxSubtitle) : "";
        var ttl = Math.Clamp(input.TtlSeconds ?? DefaultTtlSeconds, MinTtlSeconds, MaxTtlSeconds);

        // Бюджет: если 1С прислала 100 длинных полей, обрезаем хвост, а не роняем ответ.
        long total = title.Length + subtitle.Length + fields.Sum(f => (long)f.Label.Length + f.Value.Length);
        while (fields.Count > 0 && total > MaxResultChars)
        {
            var last = fields[^1];
            total -= last.Label.Length + last.Value.Length;
            fields.RemoveAt(fields.Count - 1);
        }

        var result = new LookupResult
        {
            RequestId = requestId,
            Status = status,
            Found = status == LookupStatus.Ready,
            Title = title,
            Subtitle = subtitle,
            UpdatedAt = input.UpdatedAt ?? now,
            TtlSeconds = ttl,
            Fields = fields,
        };

        if (status == LookupStatus.Error)
        {
            result.ErrorCode = CleanErrorCode(input.ErrorCode);
            result.ErrorText = CleanText(input.ErrorText, MaxErrorText);
            if (result.ErrorText.Length == 0)
                result.ErrorText = "Не удалось получить данные из учётной системы";
        }

        return result;
    }

    /// <summary>Строка становится <see cref="Dictionary{TKey,TValue}"/> для JSON-ответа телефону/relay.</summary>
    public static Dictionary<string, object?> ResultToDto(LookupResult result)
    {
        var dto = new Dictionary<string, object?>
        {
            ["request_id"] = result.RequestId,
            ["status"] = StatusText(result.Status),
            ["found"] = result.Found,
            ["updated_at"] = result.UpdatedAt,
            ["ttl_seconds"] = result.TtlSeconds,
        };

        if (result.Title.Length > 0)
            dto["title"] = result.Title;
        if (result.Subtitle.Length > 0)
            dto["subtitle"] = result.Subtitle;
        if (result.Fields.Count > 0)
        {
            dto["fields"] = result.Fields.Select(f =>
            {
                var field = new Dictionary<string, object?>
                {
                    ["label"] = f.Label,
                    ["value"] = f.Value,
                };
                if (!string.IsNullOrEmpty(f.Group))
                    field["group"] = f.Group;
                return field;
            }).ToArray();
        }

        if (result.Status == LookupStatus.Error)
        {
            dto["error"] = new Dictionary<string, object?>
            {
                ["code"] = result.ErrorCode ?? "lookup_error",
                ["text"] = result.ErrorText ?? "",
            };
        }

        return dto;
    }

    internal static string StripControls(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (!char.IsControl(ch))
                sb.Append(ch);
        }

        return sb.ToString();
    }

    internal static string Truncate(string text, int max)
    {
        if (max <= 0 || text.Length == 0)
            return "";
        if (text.Length <= max)
            return text;

        var cut = max;
        // Не разрываем суррогатную пару (эмодзи и т.п.).
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut];
    }
}

/// <summary>
/// Durable-очередь запросов «Информация о товаре» по образцу <see cref="ScanQueueStore"/>:
/// монотонный id, окно N, TTL запроса/карточки, ротация, long-poll и атомарная запись.
/// Ключ идемпотентности — <c>request_id</c>: повтор запроса/результата не создаёт дубль.
/// Коды и карточки в журналы Bridge не пишутся.
/// </summary>
public sealed class LookupStore
{
    private sealed class LookupFile
    {
        public long NextId { get; set; } = 1;
        public List<LookupEntry> Entries { get; set; } = new();
    }

    private sealed class RateWindow
    {
        public DateTimeOffset Start { get; set; }
        public int Count { get; set; }
    }

    private readonly object _gate = new();
    private readonly string _path;
    private readonly LookupOptions _options;
    private readonly TimeProvider _time;
    private readonly List<LookupEntry> _entries = new();
    private readonly Dictionary<string, RateWindow> _rate = new(StringComparer.Ordinal);
    private long _nextId = 1;
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public LookupStore(string? path = null, LookupOptions? options = null, TimeProvider? time = null)
    {
        _path = Path.GetFullPath(string.IsNullOrWhiteSpace(path)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ZnakScanBridge",
                "lookup-queue.json")
            : path);
        _options = Normalize(options ?? new LookupOptions());
        _time = time ?? TimeProvider.System;

        LoadWarning = Load();
        lock (_gate)
            PruneLocked(_time.GetUtcNow());
    }

    public string FilePath => _path;
    /// <summary>Непусто, если файл очереди был повреждён и создан заново.</summary>
    public string? LoadWarning { get; }
    public LookupOptions Options => _options;

    /// <summary>Срабатывает, когда для владельца появился ответ 1С (не синтетический таймаут).</summary>
    public event Action<string>? ResultsReady;

    /// <summary>Добавляет запросы телефона; повторный request_id считается дублем.</summary>
    public LookupAppendOutcome Append(
        IReadOnlyList<LookupInput> inputs,
        string? device = null,
        string? owner = null,
        DateTimeOffset? now = null)
    {
        var at = now ?? _time.GetUtcNow();
        var deviceName = LookupValidation.CleanText(device, 64);
        if (deviceName.Length == 0)
            deviceName = "";
        var ownerKey = (owner ?? "").Trim();
        if (ownerKey.Length == 0)
            ownerKey = "local:" + (deviceName.Length == 0 ? "unknown" : deviceName);

        int accepted = 0, duplicates = 0;
        var rejected = new List<string>();
        var queueFull = false;
        var rateLimited = false;

        lock (_gate)
        {
            PruneLocked(at);
            var pendingOwner = _entries.Count(e =>
                e.Status == LookupStatus.Pending && string.Equals(e.Owner, ownerKey, StringComparison.Ordinal));

            foreach (var input in inputs ?? Array.Empty<LookupInput>())
            {
                var requestId = LookupValidation.CleanRequestId(input.RequestId);
                var code = LookupValidation.CleanCode(input.Code, _options.MaxCodeLength);
                if (requestId.Length == 0 || code.Length == 0 ||
                    !LookupValidation.TryNormalizeFormat(input.Format, out var format))
                {
                    rejected.Add(requestId);
                    continue;
                }

                if (_entries.Any(e => string.Equals(e.RequestId, requestId, StringComparison.Ordinal)))
                {
                    duplicates++;
                    continue;
                }

                if (!TryTakeRateTokenLocked(ownerKey, at))
                {
                    rateLimited = true;
                    rejected.Add(requestId);
                    continue;
                }

                if (pendingOwner >= _options.MaxPendingPerOwner)
                {
                    queueFull = true;
                    rejected.Add(requestId);
                    continue;
                }

                var ts = input.Ts ?? at;
                // Часы телефона могут врать: TTL считается от получения, а не от
                // далёкой даты в запросе.
                if (ts < at - TimeSpan.FromMinutes(10) || ts > at + TimeSpan.FromMinutes(5))
                    ts = at;

                _entries.Add(new LookupEntry
                {
                    Id = _nextId++,
                    RequestId = requestId,
                    Code = code,
                    Format = format,
                    Device = deviceName.Length == 0 ? null : deviceName,
                    Owner = ownerKey,
                    Ts = ts,
                    Status = LookupStatus.Pending,
                });

                accepted++;
                pendingOwner++;
            }

            if (accepted > 0)
            {
                TrimCapacityLocked();
                SaveLocked();
            }
        }

        return new LookupAppendOutcome(accepted, duplicates, rejected, queueFull, rateLimited);
    }

    /// <summary>Принимает пачку результатов 1С. Дубли по request_id игнорируются.</summary>
    public LookupResultsOutcome AcceptResults(IReadOnlyList<LookupResultInput> results, DateTimeOffset? now = null)
    {
        var at = now ?? _time.GetUtcNow();
        var accepted = 0;
        var unknown = new List<string>();
        var owners = new List<string>();

        lock (_gate)
        {
            PruneLocked(at);
            foreach (var input in results ?? Array.Empty<LookupResultInput>())
            {
                var requestId = LookupValidation.CleanRequestId(input.RequestId);
                if (requestId.Length == 0)
                {
                    unknown.Add("");
                    continue;
                }

                var entry = _entries.FirstOrDefault(e =>
                    string.Equals(e.RequestId, requestId, StringComparison.Ordinal));
                if (entry is null)
                {
                    unknown.Add(requestId);
                    continue;
                }

                // Уже есть настоящий ответ 1С: повторная отправка того же
                // request_id не должна перезаписывать карточку.
                if (entry.Result is not null && !entry.Synthetic)
                    continue;

                var result = LookupValidation.NormalizeResult(requestId, input, at);
                entry.Result = result;
                entry.ResultAt = at;
                entry.Status = result.Status;
                entry.Synthetic = false;

                // Поздний ответ после синтетического таймаута — новая карточка:
                // relay-сессии должны получить её заново.
                entry.RelayedTo.Clear();

                accepted++;
                if (!string.IsNullOrEmpty(entry.Owner) && !owners.Contains(entry.Owner))
                    owners.Add(entry.Owner);
            }

            if (accepted > 0)
                SaveLocked();
        }

        foreach (var owner in owners)
        {
            try { ResultsReady?.Invoke(owner); } catch { /* subscriber */ }
        }

        return new LookupResultsOutcome(accepted, unknown);
    }

    /// <summary>Забирает ожидающие запросы после курсора; lost — окно уже уехало.</summary>
    public LookupBatch ReadPendingAfter(long afterId, int limit)
    {
        if (afterId < 0)
            throw new ArgumentOutOfRangeException(nameof(afterId));
        limit = Math.Clamp(limit, 1, _options.Capacity);

        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return ReadPendingAfterLocked(afterId, limit);
        }
    }

    /// <summary>Long-poll: сразу отдаёт накопленное, иначе опрашивает очередь до истечения wait.</summary>
    public async Task<LookupBatch> WaitForRequestsAsync(
        long afterId,
        int limit,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        var batch = ReadPendingAfter(afterId, limit);
        if (batch.Items.Count > 0 || wait <= TimeSpan.Zero)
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

            batch = ReadPendingAfter(afterId, limit);
            if (batch.Items.Count > 0)
                return batch;
        }
    }

    /// <summary>
    /// Опрос телефоном: готовые карточки + ещё ожидающие request_id. Строковые id
    /// ВСЕГДА сравниваются с RequestId (даже если это число): internal row id —
    /// только через явный числовой элемент протокола (<see cref="PollTargets"/>).
    /// </summary>
    public LookupPollOutcome Poll(IReadOnlyList<string> ids, int maxResults = 20) =>
        PollTargets(ids ?? Array.Empty<string>(), Array.Empty<long>(), maxResults);

    internal LookupPollOutcome PollTargets(
        IReadOnlyList<string> requestIds, IReadOnlyList<long> numericIds, int maxResults = 20)
    {
        var results = new List<LookupResult>();
        var pending = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Handle(LookupEntry? entry)
        {
            if (entry is null)
                return;

            if (entry.Status == LookupStatus.Pending || entry.Result is null)
            {
                if (entry.Status == LookupStatus.Pending)
                    pending.Add(entry.RequestId);
                return;
            }

            if (results.Count < Math.Max(1, maxResults) && seen.Add(entry.RequestId))
                results.Add(entry.Result.Clone());
            else
                pending.Add(entry.RequestId);
        }

        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            foreach (var raw in requestIds ?? Array.Empty<string>())
            {
                var key = LookupValidation.CleanRequestId(raw);
                if (key.Length == 0)
                    continue;
                Handle(_entries.FirstOrDefault(e =>
                    string.Equals(e.RequestId, key, StringComparison.Ordinal)));
            }

            foreach (var numeric in numericIds ?? Array.Empty<long>())
            {
                if (numeric <= 0)
                    continue;
                Handle(_entries.FirstOrDefault(e => e.Id == numeric));
            }
        }

        return new LookupPollOutcome(results, pending);
    }

    /// <summary>Long-poll результата для телефона (LAN).</summary>
    public Task<LookupPollOutcome> WaitForResultsAsync(
        IReadOnlyList<string> ids,
        TimeSpan wait,
        CancellationToken cancellationToken = default) =>
        WaitForResultsAsync(ids, Array.Empty<long>(), wait, cancellationToken);

    internal async Task<LookupPollOutcome> WaitForResultsAsync(
        IReadOnlyList<string> requestIds,
        IReadOnlyList<long> numericIds,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        var outcome = PollTargets(requestIds, numericIds);
        if (outcome.Results.Count > 0 || wait <= TimeSpan.Zero)
            return outcome;

        var deadline = DateTimeOffset.UtcNow + wait;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return outcome;

            var step = remaining < _options.PollStep ? remaining : _options.PollStep;
            await Task.Delay(step, cancellationToken).ConfigureAwait(false);

            outcome = PollTargets(requestIds, numericIds);
            if (outcome.Results.Count > 0)
                return outcome;
        }
    }

    /// <summary>
    /// Карточки для relay-сессии: только настоящие ответы 1С, ещё не доставленные
    /// этому владельцу. Пометка ставится после успешной отправки; при обрыве
    /// карточка остаётся в очереди и уходит после reconnect.
    /// </summary>
    public IReadOnlyList<LookupResult> TakeForRelay(string owner, int max = 5)
    {
        if (string.IsNullOrWhiteSpace(owner))
            return Array.Empty<LookupResult>();

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            PruneLocked(now);
            return _entries
                .Where(e => e.Result is not null && !e.Synthetic &&
                            string.Equals(e.Owner, owner, StringComparison.Ordinal) &&
                            !e.RelayedTo.Contains(owner, StringComparer.Ordinal) &&
                            e.ResultExpiresAt is { } expires && expires > now)
                .OrderBy(e => e.Id)
                .Take(Math.Max(1, max))
                .Select(e => e.Result!.Clone())
                .ToArray();
        }
    }

    public void MarkRelayed(string owner, IEnumerable<string> requestIds)
    {
        if (string.IsNullOrWhiteSpace(owner))
            return;

        var changed = false;
        lock (_gate)
        {
            foreach (var raw in requestIds ?? Array.Empty<string>())
            {
                var requestId = LookupValidation.CleanRequestId(raw);
                var entry = _entries.FirstOrDefault(e =>
                    string.Equals(e.RequestId, requestId, StringComparison.Ordinal));
                if (entry is null || entry.RelayedTo.Contains(owner, StringComparer.Ordinal))
                    continue;
                entry.RelayedTo.Add(owner);
                changed = true;
            }

            if (changed)
                SaveLocked();
        }
    }

    public LookupState GetState()
    {
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return StateLocked();
        }
    }

    /// <summary>Копия записи по request_id (диагностика/тесты); наружу не отдаётся.</summary>
    public LookupEntry? Find(string requestId)
    {
        var key = LookupValidation.CleanRequestId(requestId);
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return _entries.FirstOrDefault(e =>
                string.Equals(e.RequestId, key, StringComparison.Ordinal))?.Clone();
        }
    }

    public int CountPendingForOwner(string owner)
    {
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return _entries.Count(e =>
                e.Status == LookupStatus.Pending && string.Equals(e.Owner, owner, StringComparison.Ordinal));
        }
    }

    private static LookupOptions Normalize(LookupOptions options) => new()
    {
        Capacity = Math.Max(1, options.Capacity),
        RequestTtl = options.RequestTtl <= TimeSpan.Zero ? TimeSpan.FromSeconds(600) : options.RequestTtl,
        PendingGrace = options.PendingGrace < TimeSpan.Zero ? TimeSpan.Zero : options.PendingGrace,
        ExpiredResultTtlSeconds = Math.Clamp(options.ExpiredResultTtlSeconds, LookupValidation.MinTtlSeconds,
            LookupValidation.MaxTtlSeconds),
        DefaultResultTtlSeconds = Math.Clamp(options.DefaultResultTtlSeconds, LookupValidation.MinTtlSeconds,
            LookupValidation.MaxTtlSeconds),
        MaxPendingPerOwner = Math.Max(1, options.MaxPendingPerOwner),
        MaxRequestsPerMinute = Math.Max(1, options.MaxRequestsPerMinute),
        PollStep = options.PollStep <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(250) : options.PollStep,
        MaxCodeLength = Math.Clamp(options.MaxCodeLength, 1, LookupValidation.MaxCodeLength),
    };

    private LookupBatch ReadPendingAfterLocked(long afterId, int limit)
    {
        var earliest = _entries.Count > 0 ? _entries[0].Id : 0;
        var latest = _entries.Count > 0 ? _entries[^1].Id : 0;
        var lost = afterId > 0 && earliest > 0 && afterId < earliest - 1;

        var selected = new List<LookupItem>();
        foreach (var entry in _entries)
        {
            if (entry.Id <= afterId || entry.Status != LookupStatus.Pending)
                continue;
            selected.Add(new LookupItem(
                entry.Id, entry.RequestId, entry.Code, entry.Format, entry.Device, entry.Ts));
            if (selected.Count >= limit)
                break;
        }

        long nextAfter;
        if (selected.Count >= limit)
            nextAfter = selected[^1].Id;
        else
            nextAfter = latest > afterId ? latest : afterId;

        return new LookupBatch(selected, nextAfter, lost, earliest, latest);
    }

    private LookupState StateLocked() => new(
        _entries.Count,
        _entries.Count(e => e.Status == LookupStatus.Pending),
        _entries.Count(e => e.Status == LookupStatus.Ready),
        _entries.Count(e => e.Status == LookupStatus.NotFound),
        _entries.Count(e => e.Status == LookupStatus.Error),
        _entries.Count > 0 ? _entries[0].Id : 0,
        _entries.Count > 0 ? _entries[^1].Id : 0,
        _nextId,
        _options.Capacity);

    private bool TryTakeRateTokenLocked(string owner, DateTimeOffset now)
    {
        if (!_rate.TryGetValue(owner, out var window) || now - window.Start >= TimeSpan.FromMinutes(1))
        {
            _rate[owner] = new RateWindow { Start = now, Count = 1 };
            return true;
        }

        if (window.Count >= _options.MaxRequestsPerMinute)
            return false;

        window.Count++;
        return true;
    }

    private void PruneLocked(DateTimeOffset now)
    {
        // Не пересчитываем TTL на каждый long-poll тик чаще раза в секунду.
        if (_lastPrune != DateTimeOffset.MinValue && now - _lastPrune < TimeSpan.FromSeconds(1))
            return;

        _lastPrune = now;
        var changed = false;

        // Просроченный pending превращается в понятную ошибку, а не исчезает молча:
        // телефон увидит таймаут, поздний ответ 1С заменит эту карточку.
        foreach (var entry in _entries)
        {
            if (entry.Status != LookupStatus.Pending || entry.Result is not null)
                continue;
            if (now <= entry.Ts + _options.RequestTtl)
                continue;

            entry.Status = LookupStatus.Error;
            entry.Result = new LookupResult
            {
                RequestId = entry.RequestId,
                Status = LookupStatus.Error,
                Found = false,
                UpdatedAt = now,
                TtlSeconds = _options.ExpiredResultTtlSeconds,
                ErrorCode = "timeout",
                ErrorText = "Учётная система не ответила вовремя",
            };
            entry.ResultAt = now;
            entry.Synthetic = true;
            changed = true;
        }

        var removed = _entries.RemoveAll(e =>
        {
            if (e.Result is not null && e.ResultExpiresAt is { } expires)
                return expires <= now;
            return e.Result is null && now > e.Ts + _options.RequestTtl + _options.PendingGrace;
        });
        if (removed > 0)
            changed = true;

        if (TrimCapacityLocked())
            changed = true;

        if (changed)
        {
            try { SaveLocked(); } catch { /* запись — best effort, очередь живёт в памяти */ }
        }
    }

    private bool TrimCapacityLocked()
    {
        var removed = false;
        while (_entries.Count > _options.Capacity)
        {
            _entries.RemoveAt(0);
            removed = true;
        }

        return removed;
    }

    private string? Load()
    {
        if (!File.Exists(_path))
            return null;

        try
        {
            var json = File.ReadAllText(_path);
            var file = JsonSerializer.Deserialize<LookupFile>(json, JsonDefaults.Config);
            if (file?.Entries is null)
                return null;

            _nextId = Math.Max(1, file.NextId);
            _entries.Clear();
            foreach (var entry in file.Entries
                         .Where(e => e is not null && e.Id > 0 &&
                                     !string.IsNullOrWhiteSpace(e.RequestId) &&
                                     !string.IsNullOrWhiteSpace(e.Code))
                         .OrderBy(e => e.Id))
            {
                entry.RelayedTo ??= new List<string>();
                if (entry.Result is not null)
                    entry.Result.Fields ??= new List<LookupField>();
                _entries.Add(entry);
                if (entry.Id >= _nextId)
                    _nextId = entry.Id + 1;
            }

            TrimCapacityLocked();
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var bad = Path.Combine(
                Path.GetDirectoryName(_path) ?? ".",
                $"lookup-queue.bad-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            try { File.Move(_path, bad, overwrite: true); } catch { /* best effort */ }
            _entries.Clear();
            _nextId = 1;
            return $"Файл очереди информации повреждён ({ex.Message}); создан новый. Старый сохранён как {Path.GetFileName(bad)}.";
        }
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var file = new LookupFile { NextId = _nextId, Entries = _entries };
        var json = JsonSerializer.Serialize(file, JsonDefaults.Config);
        var tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
