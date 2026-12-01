using System.Net;
using System.Text;
using System.Text.Json;

namespace ZnakScanBridge.Core;

public sealed class BridgeServerOptions
{
    /// <summary>Tests pass http://127.0.0.1:{port}/ to avoid Windows URL ACL requirements.</summary>
    public string[]? ListenerPrefixes { get; init; }
    public long MaxUploadBytes { get; init; } = 20 * 1024 * 1024;
    public int AuthFailureLimit { get; init; } = 20;
    public TimeSpan AuthFailureWindow { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan AuthBlockDuration { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan DefaultLongPoll { get; init; } = TimeSpan.FromSeconds(25);
    public TimeSpan MaxLongPoll { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Wrong 6-digit code attempts per IP inside the window.</summary>
    public int PairCodeAttemptLimit { get; init; } = 5;
    public TimeSpan PairCodeWindow { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>First delay before the HTTP listener is restarted after a failure.</summary>
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Upper bound for the restart backoff (network change, sleep, port in use).</summary>
    public TimeSpan RestartDelayMax { get; init; } = TimeSpan.FromSeconds(30);
    public string Version { get; init; } = BridgeInfo.DefaultVersion;
}

public sealed class BridgeServer : IDisposable
{
    private readonly object _gate = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly BridgeServerOptions _options;
    private readonly AuthThrottle _auth;
    private readonly AuthThrottle _pairCodeAuth;
    private readonly PairingCode _pairingCode;
    private readonly bool _ownsPairingCode;
    private readonly TransferActivity _activity;

    private HttpListener? _listener;
    private CancellationTokenSource? _shutdown;
    private Task? _acceptTask;
    private string? _prefix;
    private bool _running;
    private bool _disposed;
    private int _restartCount;

    public BridgeServer(
        ConfigStore config,
        TaskStore tasks,
        BridgeLog log,
        OperationLog ops,
        BridgeServerOptions? options = null,
        TransferActivity? activity = null,
        PairingCode? pairingCode = null)
    {
        _config = config;
        _tasks = tasks;
        _log = log;
        _ops = ops;
        _options = options ?? new BridgeServerOptions();
        _activity = activity ?? TransferActivity.Shared;
        _auth = new AuthThrottle(
            _options.AuthFailureLimit,
            _options.AuthFailureWindow,
            _options.AuthBlockDuration);
        _pairCodeAuth = new AuthThrottle(
            _options.PairCodeAttemptLimit,
            _options.PairCodeWindow,
            TimeSpan.FromMinutes(1));
        _pairingCode = pairingCode ?? new PairingCode();
        _ownsPairingCode = pairingCode is null;
    }

    public event Action? StateChanged;

    /// <summary>Six-digit code shown in the window and accepted by POST /pair.</summary>
    public PairingCode PairCode => _pairingCode;

    public bool IsRunning { get { lock (_gate) return _running; } }
    public bool LanMode { get; private set; }
    public string? BoundPrefix { get { lock (_gate) return _prefix; } }
    public string? LastError { get; private set; }
    /// <summary>How many times the listener was restarted by the watchdog.</summary>
    public int RestartCount { get { lock (_gate) return _restartCount; } }

    public IReadOnlyList<string> Urls
    {
        get
        {
            var port = _config.Current.Port;
            if (!LanMode)
                return new[] { $"http://localhost:{port}" };

            var lan = LanAddresses.GetLanAddresses()
                .Select(a => LanAddresses.BaseUrl(a.Address, port))
                .ToList();
            if (lan.Count == 0)
                lan.Add($"http://localhost:{port}");
            return lan;
        }
    }

    public bool Start()
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_running)
                return true;

            LastError = null;
            var port = _config.Current.Port;
            var prefixes = _options.ListenerPrefixes ?? new[] { $"http://+:{port}/" };

            foreach (var prefix in prefixes)
            {
                if (TryStartLocked(new[] { prefix }))
                    return true;
            }

            if (_options.ListenerPrefixes is null)
            {
                var fallback = new[]
                {
                    $"http://localhost:{port}/",
                    $"http://127.0.0.1:{port}/",
                };
                if (TryStartLocked(fallback))
                {
                    LanMode = false;
                    _log.Warn("Нет прав HTTP.sys на приём по локальной сети; Bridge слушает только localhost. " +
                              "Нажмите «Разрешить доступ по сети» в окне Bridge (нужен один раз).");
                    return true;
                }
            }

            LastError ??= "Не удалось запустить HTTP-сервер.";
            _log.Error(LastError);
            return false;
        }
    }

    public void Stop()
    {
        Task? accept;
        lock (_gate)
        {
            _running = false;
            _shutdown?.Cancel();
            try { _listener?.Stop(); } catch { /* ignore */ }
            try { _listener?.Close(); } catch { /* ignore */ }
            _listener = null;
            _prefix = null;
            accept = _acceptTask;
            _acceptTask = null;
        }

        _log.Info("HTTP-сервер остановлен (перепривязка/выход).");
        try { accept?.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
        _shutdown?.Dispose();
        _shutdown = null;
        RaiseStateChanged();
    }

    public bool Restart()
    {
        Stop();
        return Start();
    }

    private bool TryStartLocked(string[] prefixes)
    {
        var listener = new HttpListener();
        try
        {
            foreach (var prefix in prefixes)
                listener.Prefixes.Add(prefix);
            listener.Start();
        }
        catch (Exception ex)
        {
            LastError = $"Не удалось открыть {string.Join(", ", prefixes)}: {ex.Message}";
            try { listener.Close(); } catch { /* ignore */ }
            return false;
        }

        _listener = listener;
        _prefix = string.Join(", ", prefixes);
        _running = true;
        _shutdown = new CancellationTokenSource();
        LanMode = prefixes.Any(IsLanPrefix);
        _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _shutdown.Token));

        _log.Info($"HTTP-сервер слушает {_prefix} ({(LanMode ? "локальная сеть" : "только localhost")}).");
        RaiseStateChanged();
        return true;
    }

    private static bool IsLanPrefix(string prefix)
    {
        if (!prefix.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return true;

        var hostPart = prefix["http://".Length..];
        var slash = hostPart.IndexOf('/');
        if (slash >= 0)
            hostPart = hostPart[..slash];
        var colon = hostPart.LastIndexOf(':');
        if (colon > 0)
            hostPart = hostPart[..colon];

        return hostPart is not ("localhost" or "127.0.0.1" or "::1" or "[::1]");
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        string? failure = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Sleep/Wi-Fi change or a listener abort: the socket dies while
                // _running stays true. Remember the reason and let the watchdog
                // rebind; a normal Stop() cancels the token instead.
                if (!cancellationToken.IsCancellationRequested)
                    failure = ex.Message;
                break;
            }

            _ = Task.Run(() => HandleAsync(context), CancellationToken.None);
        }

        if (failure is not null)
            OnAcceptLoopFailed(listener, failure);
    }

    /// <summary>
    /// The listener died unexpectedly: mark the server as not running, tell the UI
    /// and rebind with exponential backoff until it succeeds or the app stops.
    /// </summary>
    private void OnAcceptLoopFailed(HttpListener listener, string message)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_listener, listener))
                return;
            _running = false;
            LastError = "HTTP-сервер остановился: " + message;
            _restartCount++;
        }

        _log?.Warn(LastError + ". Перезапуск с задержкой.");
        RaiseStateChanged();

        _ = Task.Run(() => RestartLoopAsync(listener));
    }

    private async Task RestartLoopAsync(HttpListener failed)
    {
        var attempt = 0;
        while (true)
        {
            var delay = NextRestartDelay(attempt++);
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var shouldRestart = false;
            lock (_gate)
            {
                // Stop()/Dispose() clears _listener; a successful manual Start()
                // sets _running back without touching _listener identity.
                shouldRestart = !_disposed && ReferenceEquals(_listener, failed) && !_running;
            }

            if (!shouldRestart)
                return;

            bool started;
            try
            {
                Stop();
                started = Start();
            }
            catch (Exception ex)
            {
                _log?.Error("Watchdog: не удалось перезапустить HTTP-сервер", ex);
                started = false;
            }

            if (started)
            {
                _log?.Info($"HTTP-сервер перезапущен (попытка {attempt}).");
                RaiseStateChanged();
                return;
            }
        }
    }

    private TimeSpan NextRestartDelay(int attempt)
    {
        var initial = _options.RestartDelay <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : _options.RestartDelay;
        var max = _options.RestartDelayMax < initial ? initial : _options.RestartDelayMax;
        var shift = Math.Min(attempt, 10);
        var ticks = (long)initial.Ticks << shift;
        return ticks >= max.Ticks || ticks <= 0 ? max : TimeSpan.FromTicks(ticks);
    }

    /// <summary>Test seam: kills the listener as a network change would.</summary>
    internal void AbortListenerForTests()
    {
        lock (_gate)
        {
            try { _listener?.Abort(); } catch { /* ignore */ }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var path = (context.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
        if (path.Length == 0)
            path = "/";
        var method = context.Request.HttpMethod.ToUpperInvariant();
        var remote = NormalizeAddress(context.Request.RemoteEndPoint?.Address);
        var ip = remote?.ToString() ?? "?";

        try
        {
            AddCommonHeaders(context);

            if (!LanAddresses.IsAllowedRemote(context.Request.RemoteEndPoint?.Address, _config.Current.AllowCgnat))
            {
                _ops.Add("deny", "запрос не из локальной сети", ip, false);
                _log.Warn($"Отклонён запрос с нелокального адреса {ip} ({method} {path}).");
                await WriteJsonAsync(context, 403, new
                {
                    ok = false,
                    error = "forbidden",
                    detail = "only LAN clients are allowed",
                }).ConfigureAwait(false);
                return;
            }

            if (path == "/favicon.ico")
            {
                context.Response.StatusCode = 204;
                context.Response.ContentLength64 = 0;
                return;
            }

            if (path == "/health")
            {
                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    name = BridgeInfo.ProductName,
                    version = _options.Version,
                    api = 1,
                    time = DateTimeOffset.UtcNow,
                }).ConfigureAwait(false);
                return;
            }

            if (path == "/")
            {
                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                await WriteHtmlAsync(context, 200, RootPage()).ConfigureAwait(false);
                return;
            }

            if (path == "/pair")
            {
                if (method == "GET")
                {
                    await HandlePairGetAsync(context, ip).ConfigureAwait(false);
                    return;
                }
                if (method == "POST")
                {
                    await HandlePairPostAsync(context, ip).ConfigureAwait(false);
                    return;
                }
                await MethodNotAllowedAsync(context, "GET, POST").ConfigureAwait(false);
                return;
            }

            if (path == "/task" || path == "/task/file" || path == "/result" || path == "/status" ||
                path == "/upload" || path == "/tasks" || path.StartsWith("/tasks/", StringComparison.Ordinal))
            {
                if (!await AuthorizeAsync(context, ip).ConfigureAwait(false))
                    return;
            }

            if (path == "/task")
            {
                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                await HandleLegacyTaskAsync(context, ip).ConfigureAwait(false);
                return;
            }

            if (path == "/task/file")
            {
                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                using var download = _activity.Track("task-download");
                await HandleTaskDownloadAsync(context, ip).ConfigureAwait(false);
                return;
            }

            if (path == "/result")
            {
                if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                using var result = _activity.Track("result-upload");
                await HandleResultAsync(context, ip).ConfigureAwait(false);
                return;
            }

            if (path == "/upload")
            {
                if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                using var upload = _activity.Track("file-upload");
                await HandleUploadAsync(context, ip).ConfigureAwait(false);
                return;
            }

            if (path == "/status")
            {
                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                await HandleStatusAsync(context, ip).ConfigureAwait(false);
                return;
            }

            if (path == "/tasks")
            {
                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                await HandleTaskListAsync(context, ip).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/tasks/", StringComparison.Ordinal))
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 3 && segments[0] == "tasks")
                {
                    var id = Uri.UnescapeDataString(segments[1]);
                    var action = segments[2];
                    if (action == "claim")
                    {
                        if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                        await HandleClaimAsync(context, ip, id).ConfigureAwait(false);
                        return;
                    }
                    if (action == "ack")
                    {
                        if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                        await HandleAckAsync(context, ip, id).ConfigureAwait(false);
                        return;
                    }
                    if (action == "release")
                    {
                        if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                        await HandleReleaseAsync(context, ip, id).ConfigureAwait(false);
                        return;
                    }
                    if (action == "status")
                    {
                        if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                        await HandlePackageStatusAsync(context, id).ConfigureAwait(false);
                        return;
                    }
                }
            }

            await WriteJsonAsync(context, 404, new { ok = false, error = "not_found" }).ConfigureAwait(false);
        }
        catch (MultipartLimitException ex)
        {
            _log.Warn($"Отклонён слишком большой запрос ({ip}, {method} {path}): {ex.Message}");
            await SafeWriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = _options.MaxUploadBytes,
                detail = ex.Message,
            }).ConfigureAwait(false);
        }
        catch (MultipartFormatException ex)
        {
            _log.Warn($"Некорректный multipart-запрос ({ip}, {method} {path}): {ex.Message}");
            await SafeWriteJsonAsync(context, 400, new { ok = false, error = "bad_request", detail = ex.Message }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Server stopping or client gone.
        }
        catch (Exception ex)
        {
            _log.Error($"Ошибка обработки {method} {path}", ex);
            await SafeWriteJsonAsync(context, 500, new { ok = false, error = "internal_error" }).ConfigureAwait(false);
        }
        finally
        {
            try { context.Response.Close(); } catch { /* client disconnected */ }
        }
    }

    private async Task HandlePairGetAsync(HttpListenerContext context, string ip)
    {
        if (_auth.IsBlocked(ip))
        {
            await WriteJsonAsync(context, 429, new { ok = false, error = "rate_limited", detail = "too many failed attempts" }).ConfigureAwait(false);
            return;
        }

        var token = context.Request.QueryString["token"];
        var expected = _config.Current.Token;
        if (!TokenGenerator.FixedTimeEquals(expected, token))
        {
            _auth.RegisterFailure(ip);
            _ops.Add("pair", "неверная ссылка сопряжения", ip, false);
            _log.Warn($"Неудачная попытка сопряжения с {ip}.");

            if (WantsJson(context))
            {
                await WriteJsonAsync(context, 403, new { ok = false, error = "invalid_token" }).ConfigureAwait(false);
            }
            else
            {
                await WriteHtmlAsync(context, 403, PairPage(false, "", 0)).ConfigureAwait(false);
            }
            return;
        }

        _auth.Reset(ip);
        var userAgent = context.Request.UserAgent;
        var device = CleanDeviceName(
            context.Request.QueryString["device"] ??
            (WantsJson(context) ? "Android" : GuessDeviceName(userAgent)));
        var platform = CleanDeviceName(context.Request.QueryString["platform"] ?? GuessPlatform(userAgent), 24);
        _config.AddPair(device, ip, userAgent, platform);
        _ops.Add("pair", $"{device} сопряжено", ip, true, device);
        _log.Info($"Сопряжено устройство «{device}» ({ip}).");

        if (WantsJson(context))
        {
            await WriteJsonAsync(context, 200, new
            {
                ok = true,
                device = new { name = device, ip, platform, paired_at = DateTimeOffset.UtcNow },
                server = new
                {
                    name = BridgeInfo.ProductName,
                    version = _options.Version,
                    port = _config.Current.Port,
                    api = 1,
                },
            }).ConfigureAwait(false);
        }
        else
        {
            await WriteHtmlAsync(context, 200, PairPage(true, device, _config.Current.Port)).ConfigureAwait(false);
        }
    }

    private async Task HandlePairPostAsync(HttpListenerContext context, string ip)
    {
        string? token = context.Request.QueryString["token"];
        string? code = context.Request.QueryString["code"];
        string? device = null;
        string? platform = null;

        if (context.Request.ContentLength64 > 0)
        {
            var body = await MultipartFormParser.ReadBodyAsync(
                context.Request.InputStream,
                context.Request.ContentLength64,
                16 * 1024).ConfigureAwait(false);

            try
            {
                using var doc = JsonDocument.Parse(TrimBom(body));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String)
                        token = t.GetString();
                    if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                        code = c.GetString();
                    if (doc.RootElement.TryGetProperty("device", out var d) && d.ValueKind == JsonValueKind.String)
                        device = d.GetString();
                    if (doc.RootElement.TryGetProperty("platform", out var p) && p.ValueKind == JsonValueKind.String)
                        platform = p.GetString();
                }
            }
            catch (JsonException)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                return;
            }
        }

        // Short 6-digit code (manual pairing). Separate throttle: 5 failures/min/IP.
        if (!string.IsNullOrWhiteSpace(code))
        {
            if (_pairCodeAuth.IsBlocked(ip))
            {
                await WriteJsonAsync(context, 429, new
                {
                    ok = false,
                    error = "rate_limited",
                    detail = "too many failed pairing codes",
                }).ConfigureAwait(false);
                return;
            }

            if (!_pairingCode.Matches(code))
            {
                _pairCodeAuth.RegisterFailure(ip);
                _ops.Add("pair", "неверный код сопряжения", ip, false);
                _log.Warn($"Неудачная попытка сопряжения по коду с {ip}.");
                await WriteJsonAsync(context, 403, new { ok = false, error = "invalid_code" }).ConfigureAwait(false);
                return;
            }

            _pairCodeAuth.Reset(ip);
            _auth.Reset(ip);
            var codeName = CleanDeviceName(device ?? GuessDeviceName(context.Request.UserAgent));
            var codePlatform = CleanDeviceName(platform ?? GuessPlatform(context.Request.UserAgent), 24);
            _config.AddPair(codeName, ip, context.Request.UserAgent, codePlatform);
            _ops.Add("pair", $"{codeName} сопряжено по коду", ip, true, codeName);
            _log.Info($"Сопряжено устройство «{codeName}» по коду ({ip}).");

            await WriteJsonAsync(context, 200, new
            {
                ok = true,
                token = _config.Current.Token,
                device = new
                {
                    name = codeName,
                    ip,
                    platform = codePlatform,
                    paired_at = DateTimeOffset.UtcNow,
                },
                server = new
                {
                    name = BridgeInfo.ProductName,
                    version = _options.Version,
                    port = _config.Current.Port,
                    api = 1,
                },
            }).ConfigureAwait(false);
            return;
        }

        // Legacy token pairing (QR link / Bearer) stays fully compatible.
        if (_auth.IsBlocked(ip))
        {
            await WriteJsonAsync(context, 429, new { ok = false, error = "rate_limited", detail = "too many failed attempts" }).ConfigureAwait(false);
            return;
        }

        if (!TokenGenerator.FixedTimeEquals(_config.Current.Token, token))
        {
            _auth.RegisterFailure(ip);
            _ops.Add("pair", "неверный токен", ip, false);
            _log.Warn($"Неудачная попытка сопряжения с {ip}.");
            await WriteJsonAsync(context, 403, new { ok = false, error = "invalid_token" }).ConfigureAwait(false);
            return;
        }

        _auth.Reset(ip);
        var name = CleanDeviceName(device ?? GuessDeviceName(context.Request.UserAgent));
        var plat = CleanDeviceName(platform ?? GuessPlatform(context.Request.UserAgent), 24);
        _config.AddPair(name, ip, context.Request.UserAgent, plat);
        _ops.Add("pair", $"{name} сопряжено", ip, true, name);
        _log.Info($"Сопряжено устройство «{name}» ({ip}).");

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            device = new
            {
                name,
                ip,
                platform = plat,
                paired_at = DateTimeOffset.UtcNow,
            },
            server = new
            {
                name = BridgeInfo.ProductName,
                version = _options.Version,
                port = _config.Current.Port,
                api = 1,
            },
        }).ConfigureAwait(false);
    }

    private async Task HandleLegacyTaskAsync(HttpListenerContext context, string ip)
    {
        var pending = _tasks.GetTasks(PackageStatus.Pending);
        var task = pending.OrderByDescending(t => t.CreatedAt).FirstOrDefault();
        if (task is null)
        {
            context.Response.StatusCode = 204;
            context.Response.ContentLength64 = 0;
            return;
        }

        var full = Path.Combine(_tasks.InDir, task.File);
        var modified = DateTimeOffset.UtcNow;
        try { modified = new DateTimeOffset(File.GetLastWriteTimeUtc(full), TimeSpan.Zero); } catch { /* ignore */ }

        _ops.Add("task.get", task.File, ip);
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            id = task.Id,
            name = task.File,
            size = task.Size,
            sha256 = task.Sha256,
            created_at = task.CreatedAt,
            modified,
            status = task.Status,
            content_type = FileNames.ContentTypeFor(task.File),
            download = $"/task/file?name={Uri.EscapeDataString(task.File)}",
        }).ConfigureAwait(false);
    }

    private async Task HandleTaskDownloadAsync(HttpListenerContext context, string ip)
    {
        var name = context.Request.QueryString["name"];
        var id = context.Request.QueryString["id"];

        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(id))
        {
            var view = _tasks.GetTaskView(id);
            name = view?.File;
        }

        if (string.IsNullOrWhiteSpace(name) || !FileNames.IsTaskFile(name))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_name" }).ConfigureAwait(false);
            return;
        }

        var path = Path.Combine(_tasks.InDir, name);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "not_found" }).ConfigureAwait(false);
            return;
        }
        catch (IOException ex)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "file_busy", detail = ex.Message }).ConfigureAwait(false);
            return;
        }

        await using (stream)
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = FileNames.ContentTypeFor(name);
            context.Response.ContentLength64 = stream.Length;
            context.Response.Headers["Content-Disposition"] =
                "attachment; filename=\"task.dat\"; filename*=UTF-8''" + Uri.EscapeDataString(name);
            _ops.Add("task.download", name, ip);

            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                await context.Response.OutputStream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleTaskListAsync(HttpListenerContext context, string ip)
    {
        var status = context.Request.QueryString["status"];
        if (!string.IsNullOrWhiteSpace(status) &&
            status is not ("pending" or "claimed" or "all" or "waiting"))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_status" }).ConfigureAwait(false);
            return;
        }

        var waitSeconds = 0.0;
        var waitRaw = context.Request.QueryString["wait"];
        if (!string.IsNullOrWhiteSpace(waitRaw))
        {
            if (!double.TryParse(waitRaw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out waitSeconds) || waitSeconds < 0)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_wait" }).ConfigureAwait(false);
                return;
            }
        }

        var wait = TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, _options.MaxLongPoll.TotalSeconds));
        var cancellation = _shutdown?.Token ?? CancellationToken.None;
        var views = await _tasks.WaitForTasksAsync(wait, status, cancellation).ConfigureAwait(false);

        var pendingCount = views.Count(v => v.Status == PackageStatus.Pending && !v.ResultReceived);
        var claimedCount = views.Count(v => v.Status == PackageStatus.Claimed);

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            count = views.Count,
            pending = pendingCount,
            claimed = claimedCount,
            server_time = DateTimeOffset.UtcNow,
            tasks = views.Select(TaskDto).ToArray(),
        }).ConfigureAwait(false);
    }

    private async Task HandleClaimAsync(HttpListenerContext context, string ip, string id)
    {
        var device = context.Request.Headers["X-Device-Id"];
        var deviceName = DecodeHeaderValue(context.Request.Headers["X-Device-Name"]);
        if (context.Request.ContentLength64 > 0)
        {
            var body = await MultipartFormParser.ReadBodyAsync(
                context.Request.InputStream,
                context.Request.ContentLength64,
                8 * 1024).ConfigureAwait(false);
            if (body.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(TrimBom(body));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("device", out var d) &&
                            d.ValueKind == JsonValueKind.String)
                        {
                            device = d.GetString();
                        }
                        if (doc.RootElement.TryGetProperty("device_name", out var dn) &&
                            dn.ValueKind == JsonValueKind.String)
                        {
                            deviceName = dn.GetString();
                        }
                        else if (doc.RootElement.TryGetProperty("name", out var n) &&
                                 n.ValueKind == JsonValueKind.String)
                        {
                            deviceName = n.GetString();
                        }
                    }
                }
                catch (JsonException)
                {
                    await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                    return;
                }
            }
        }

        device = CleanDeviceName(device ?? ip);
        deviceName = CleanName(deviceName);
        var outcome = _tasks.Claim(id, device, deviceName);
        var task = outcome.Task;
        var who = deviceName ?? device;

        switch (outcome.Status)
        {
            case ClaimStatus.Ok:
                _ops.Add("task.claim", task?.File ?? id, ip, true, who);
                _log.Info($"Задание {task?.File ?? id} закреплено за «{who}» до {task?.ClaimExpiresAt:O}.");
                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    task_id = id,
                    status = PackageStatus.Claimed,
                    claimed_by = task?.ClaimedBy,
                    claimed_by_name = task?.ClaimedByName,
                    claimed_at = task?.ClaimedAt,
                    claim_expires_at = task?.ClaimExpiresAt,
                    ttl_seconds = (int)_tasks.ClaimTtl.TotalSeconds,
                    task = task is null ? null : TaskDto(task),
                }).ConfigureAwait(false);
                return;

            case ClaimStatus.ClaimedByOther:
                _ops.Add("task.claim", task?.File ?? id, ip, false, who);
                await WriteJsonAsync(context, 409, new
                {
                    ok = false,
                    error = "already_claimed",
                    detail = outcome.Message,
                    claim = task is null ? null : new
                    {
                        device = task.ClaimedBy,
                        device_name = task.ClaimedByName,
                        claimed_at = task.ClaimedAt,
                        claim_expires_at = task.ClaimExpiresAt,
                    },
                    task = task is null ? null : TaskDto(task),
                }).ConfigureAwait(false);
                return;

            case ClaimStatus.Done:
                await WriteJsonAsync(context, 409, new { ok = false, error = "already_done", task_id = id }).ConfigureAwait(false);
                return;

            case ClaimStatus.Missing:
                await WriteJsonAsync(context, 410, new { ok = false, error = "file_missing", task_id = id }).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 404, new { ok = false, error = "not_found", task_id = id }).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleAckAsync(HttpListenerContext context, string ip, string id)
    {
        bool? delete = null;
        if (context.Request.ContentLength64 > 0)
        {
            var body = await MultipartFormParser.ReadBodyAsync(
                context.Request.InputStream,
                context.Request.ContentLength64,
                8 * 1024).ConfigureAwait(false);
            if (body.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(TrimBom(body));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("delete", out var d) &&
                        d.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        delete = d.GetBoolean();
                    }
                }
                catch (JsonException)
                {
                    await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                    return;
                }
            }
        }

        var outcome = _tasks.Ack(id, delete);
        switch (outcome.Status)
        {
            case AckStatus.Ok:
            case AckStatus.AlreadyDone:
                _ops.Add("task.ack", outcome.Task?.File ?? id, ip);
                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    status = PackageStatus.Done,
                    task_id = id,
                    already_done = outcome.Status == AckStatus.AlreadyDone,
                    processed_path = outcome.ProcessedPath,
                    deleted = outcome.Deleted,
                    task = outcome.Task is null ? null : TaskDto(outcome.Task),
                }).ConfigureAwait(false);
                return;

            case AckStatus.NotFound:
                await WriteJsonAsync(context, 404, new { ok = false, error = "not_found", task_id = id }).ConfigureAwait(false);
                return;

            case AckStatus.FileBusy:
                await WriteJsonAsync(context, 409, new { ok = false, error = "file_busy", detail = outcome.Message }).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 500, new { ok = false, error = "ack_failed", detail = outcome.Message }).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleReleaseAsync(HttpListenerContext context, string ip, string id)
    {
        var outcome = _tasks.Release(id);
        var task = outcome.Task;

        switch (outcome.Status)
        {
            case ReleaseStatus.Ok:
                _ops.Add("task.release", task?.File ?? id, ip, true, outcome.PreviousClaim ?? "—");
                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    already = false,
                    status = PackageStatus.Pending,
                    task_id = id,
                    released_from = outcome.PreviousClaim,
                    task = task is null ? null : TaskDto(task),
                }).ConfigureAwait(false);
                return;

            case ReleaseStatus.AlreadyPending:
                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    already = true,
                    status = PackageStatus.Pending,
                    task_id = id,
                    task = task is null ? null : TaskDto(task),
                }).ConfigureAwait(false);
                return;

            case ReleaseStatus.ResultReceived:
                await WriteJsonAsync(context, 409, new
                {
                    ok = false,
                    error = "result_received",
                    detail = "result already received; use /ack",
                    task_id = id,
                    task = task is null ? null : TaskDto(task),
                }).ConfigureAwait(false);
                return;

            case ReleaseStatus.Done:
                await WriteJsonAsync(context, 409, new { ok = false, error = "already_done", task_id = id }).ConfigureAwait(false);
                return;

            case ReleaseStatus.Missing:
                await WriteJsonAsync(context, 410, new { ok = false, error = "file_missing", task_id = id }).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 404, new { ok = false, error = "not_found", task_id = id }).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandlePackageStatusAsync(HttpListenerContext context, string id)
    {
        var details = _tasks.GetTaskDetails(id);
        if (details is null)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "not_found", task_id = id }).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            task = TaskDto(details.Task),
            result_received_at = details.ResultReceivedAt,
            result_path = details.ResultPath,
            processed_path = details.ProcessedPath,
            deleted_after_process = details.Deleted,
        }).ConfigureAwait(false);
    }

    private async Task HandleResultAsync(HttpListenerContext context, string ip)
    {
        var maxBody = _options.MaxUploadBytes + 256 * 1024;
        var contentLength = context.Request.ContentLength64;
        if (contentLength > maxBody)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = _options.MaxUploadBytes,
            }).ConfigureAwait(false);
            return;
        }

        var boundary = MultipartFormParser.GetBoundary(context.Request.ContentType);
        var body = await MultipartFormParser.ReadBodyAsync(context.Request.InputStream, contentLength, maxBody).ConfigureAwait(false);
        var form = MultipartFormParser.Parse(body, boundary, _options.MaxUploadBytes);

        var taskId = context.Request.QueryString["task_id"];
        if (string.IsNullOrWhiteSpace(taskId) && form.Fields.TryGetValue("task_id", out var fieldTaskId))
            taskId = fieldTaskId;
        if (string.IsNullOrWhiteSpace(taskId))
            taskId = null;

        string? taskFile = null;
        if (form.Fields.TryGetValue("task", out var tf) && !string.IsNullOrWhiteSpace(tf))
            taskFile = Path.GetFileName(tf.Trim());

        if (taskId is null && taskFile is null)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "task_required", detail = "task_id or task field is required" }).ConfigureAwait(false);
            return;
        }

        var upload = form.Files.FirstOrDefault(f =>
                f.FileName is not null && (f.Name is "file" or "result" or "upload"))
            ?? form.Files.FirstOrDefault(f => f.FileName is not null)
            ?? form.Files.FirstOrDefault();

        if (upload is null)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "file_required", detail = "multipart file part is required" }).ConfigureAwait(false);
            return;
        }

        var uploadExt = Path.GetExtension(upload.FileName ?? "");
        if (uploadExt.Length > 1 && !FileNames.HasAllowedExtension(upload.FileName))
        {
            await WriteJsonAsync(context, 415, new { ok = false, error = "unsupported_media_type", detail = "result must be .csv or .json" }).ConfigureAwait(false);
            return;
        }

        if (uploadExt.Length <= 1)
        {
            var ct = (upload.ContentType ?? "").ToLowerInvariant();
            if (!ct.Contains("csv") && !ct.Contains("json") && !ct.Contains("text/plain"))
            {
                await WriteJsonAsync(context, 415, new { ok = false, error = "unsupported_media_type", detail = "result must be .csv or .json" }).ConfigureAwait(false);
                return;
            }
        }

        var device = context.Request.Headers["X-Device-Id"];
        if (string.IsNullOrWhiteSpace(device) && form.Fields.TryGetValue("device", out var formDevice))
            device = formDevice;
        device = CleanDeviceName(device ?? ip);

        var deviceName = DecodeHeaderValue(context.Request.Headers["X-Device-Name"]);
        if (string.IsNullOrWhiteSpace(deviceName) && form.Fields.TryGetValue("device_name", out var formDeviceName))
            deviceName = formDeviceName;
        deviceName = CleanName(deviceName);

        var outcome = _tasks.SaveResult(taskId, taskFile, upload.Data, upload.FileName, upload.ContentType, device, deviceName);
        switch (outcome.Status)
        {
            case ResultStatus.Ok when outcome.Saved is { } saved:
                _ops.Add("result.save", $"{saved.Name} ({saved.Size} Б)", ip, true,
                    deviceName ?? device, saved.FullPath);
                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    saved = true,
                    path = saved.FullPath,
                    name = saved.Name,
                    size = saved.Size,
                    sha256 = saved.Sha256,
                    task_id = saved.TaskId,
                    task = saved.Task,
                    duplicate = saved.Duplicate,
                }).ConfigureAwait(false);
                return;

            case ResultStatus.NotFound:
                await WriteJsonAsync(context, 404, new { ok = false, error = "task_not_found", detail = outcome.Message }).ConfigureAwait(false);
                return;

            case ResultStatus.Conflict:
                await WriteJsonAsync(context, 409, new { ok = false, error = "conflict", detail = outcome.Message }).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 500, new { ok = false, error = "save_failed", detail = outcome.Message }).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleUploadAsync(HttpListenerContext context, string ip)
    {
        var maxBody = _options.MaxUploadBytes + 256 * 1024;
        var contentLength = context.Request.ContentLength64;
        if (contentLength > maxBody)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = _options.MaxUploadBytes,
            }).ConfigureAwait(false);
            return;
        }

        var body = await MultipartFormParser.ReadBodyAsync(
            context.Request.InputStream, contentLength, maxBody).ConfigureAwait(false);

        var name = context.Request.QueryString["name"];
        byte[] data = body;

        if ((context.Request.ContentType ?? "").StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            var boundary = MultipartFormParser.GetBoundary(context.Request.ContentType);
            var form = MultipartFormParser.Parse(body, boundary, _options.MaxUploadBytes);
            var upload = form.Files.FirstOrDefault(f => f.FileName is not null) ?? form.Files.FirstOrDefault();
            if (upload is null)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "file_required" }).ConfigureAwait(false);
                return;
            }

            data = upload.Data;
            if (string.IsNullOrWhiteSpace(name) && form.Fields.TryGetValue("name", out var formName))
                name = formName;
            if (string.IsNullOrWhiteSpace(name))
                name = upload.FileName;
        }
        else if (data.Length == 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "file_required" }).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "name_required" }).ConfigureAwait(false);
            return;
        }

        if (data.Length > _options.MaxUploadBytes)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = _options.MaxUploadBytes,
            }).ConfigureAwait(false);
            return;
        }

        var safeName = FileNames.SanitizeUploadName(name);
        if (safeName.Length == 0)
            safeName = "file";

        var device = DecodeHeaderValue(context.Request.Headers["X-Device-Name"]);
        if (string.IsNullOrWhiteSpace(device))
            device = context.Request.Headers["X-Device-Id"];
        if (string.IsNullOrWhiteSpace(device))
            device = ip;
        device = CleanDeviceName(device);

        try
        {
            var saved = _tasks.SaveUpload(name, data);
            var detail = $"Файл с телефона: {safeName} → Out/{saved.Name}";
            _ops.Add("upload", detail, ip, true, device, saved.FullPath);
            _log.Info(detail);
            await WriteJsonAsync(context, 200, new
            {
                ok = true,
                saved = saved.Name,
                path = saved.FullPath,
                size = saved.Size,
                sha256 = saved.Sha256,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Не удалось сохранить файл с телефона", ex);
            await WriteJsonAsync(context, 500, new { ok = false, error = "save_failed", detail = ex.Message }).ConfigureAwait(false);
        }
    }

    private async Task HandleStatusAsync(HttpListenerContext context, string ip)
    {
        var cfg = _config.Current;
        var waiting = _tasks.GetTasks();
        var results = _tasks.ListResults(50);
        var inFiles = SafeListFiles(cfg.InDir, 100);
        var processedFiles = SafeListFiles(cfg.ProcessedDir, 50);

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            version = _options.Version,
            port = cfg.Port,
            lan_mode = LanMode,
            restart_count = RestartCount,
            urls = Urls,
            in_dir = cfg.InDir,
            out_dir = cfg.OutDir,
            processed_dir = cfg.ProcessedDir,
            delete_after_process = cfg.DeleteAfterProcess,
            claim_ttl_seconds = (int)_tasks.ClaimTtl.TotalSeconds,
            counts = new
            {
                pending = waiting.Count(v => v.Status == PackageStatus.Pending && !v.ResultReceived),
                claimed = waiting.Count(v => v.Status == PackageStatus.Claimed),
                done_today = _tasks.CountDoneToday(),
            },
            tasks = waiting.Select(TaskDto).ToArray(),
            in_files = inFiles,
            results = results.Select(r => new
            {
                name = r.Name,
                size = r.Size,
                modified = r.Modified,
            }).ToArray(),
            processed_files = processedFiles,
            paired_devices = cfg.PairedDevices.Select(d => new
            {
                name = d.Name,
                ip = d.Ip,
                platform = d.Platform,
                paired_at = d.PairedAt,
            }).ToArray(),
            recent = _ops.Snapshot(30).Select(o => new
            {
                time = o.Time,
                kind = o.Kind,
                detail = o.Detail,
                ip = o.Ip,
                device = o.Device,
                ok = o.Ok,
            }).ToArray(),
        }).ConfigureAwait(false);
    }

    private bool WantsJson(HttpListenerContext context)
    {
        if (string.Equals(context.Request.QueryString["format"], "json", StringComparison.OrdinalIgnoreCase))
            return true;
        var accept = context.Request.AcceptTypes;
        return accept is not null && accept.Any(a => a.Contains("application/json", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> AuthorizeAsync(HttpListenerContext context, string ip)
    {
        if (_auth.IsBlocked(ip))
        {
            await WriteJsonAsync(context, 429, new
            {
                ok = false,
                error = "rate_limited",
                detail = "too many failed attempts",
                retry_after_seconds = (int)_options.AuthBlockDuration.TotalSeconds,
            }).ConfigureAwait(false);
            return false;
        }

        var header = context.Request.Headers["Authorization"];
        string? token = null;
        if (!string.IsNullOrWhiteSpace(header) && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = header["Bearer ".Length..].Trim();

        if (!TokenGenerator.FixedTimeEquals(_config.Current.Token, token))
        {
            _auth.RegisterFailure(ip);
            _ops.Add("auth", "неверный или отсутствующий токен", ip, false);
            _log.Warn($"Запрос без корректного токена отклонён ({ip}).");
            context.Response.Headers["WWW-Authenticate"] = "Bearer realm=\"ZnakScan Bridge\"";
            await WriteJsonAsync(context, 401, new { ok = false, error = "unauthorized" }).ConfigureAwait(false);
            return false;
        }

        _auth.Reset(ip);
        return true;
    }

    private static object TaskDto(PackageView v) => new
    {
        id = v.Id,
        file = v.File,
        size = v.Size,
        created_at = v.CreatedAt,
        sha256 = v.Sha256,
        status = v.Status,
        claimed_by = v.ClaimedBy,
        claimed_by_name = v.ClaimedByName,
        claimed_at = v.ClaimedAt,
        claim_expires_at = v.ClaimExpiresAt,
        result_received = v.ResultReceived,
        result_name = v.ResultName,
        doc = v.Doc,
    };

    private static IReadOnlyList<object> SafeListFiles(string directory, int max)
    {
        try
        {
            if (!Directory.Exists(directory))
                return Array.Empty<object>();

            return Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .Where(f => !FileNames.IsTempName(f))
                .Select(f => new FileInfo(f))
                .Where(fi => fi.Exists)
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .Take(Math.Max(1, max))
                .Select(fi => (object)new
                {
                    name = fi.Name,
                    size = fi.Length,
                    modified = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                })
                .ToArray();
        }
        catch
        {
            return Array.Empty<object>();
        }
    }

    private async Task MethodNotAllowedAsync(HttpListenerContext context, string allow)
    {
        context.Response.Headers["Allow"] = allow;
        await WriteJsonAsync(context, 405, new { ok = false, error = "method_not_allowed" }).ConfigureAwait(false);
    }

    private static void AddCommonHeaders(HttpListenerContext context)
    {
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Frame-Options"] = "DENY";
    }

    private static async Task WriteJsonAsync(HttpListenerContext context, int status, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private static async Task SafeWriteJsonAsync(HttpListenerContext context, int status, object payload)
    {
        try
        {
            if (context.Response.OutputStream.CanWrite)
                await WriteJsonAsync(context, status, payload).ConfigureAwait(false);
        }
        catch
        {
            // Client disconnected; nothing to do.
        }
    }

    private static async Task WriteHtmlAsync(HttpListenerContext context, int status, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'";
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private static IPAddress? NormalizeAddress(IPAddress? address)
    {
        if (address is null) return null;
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private static byte[] TrimBom(byte[] body) =>
        body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF
            ? body[3..]
            : body;

    /// <summary>
    /// Decodes X-Device-Name. Clients send URL-encoded UTF-8 (percent escapes); raw
    /// UTF-8 header bytes sometimes arrive mis-decoded as Latin-1, which we repair when
    /// the result is valid UTF-8.
    /// </summary>
    private static string? DecodeHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();
        // Android's URLEncoder uses '+' for spaces; URL-encoded header may use either.
        text = text.Replace("+", " ", StringComparison.Ordinal);
        try
        {
            if (text.Contains('%'))
                text = Uri.UnescapeDataString(text);
        }
        catch { /* keep original */ }

        if (text.Any(c => c is >= '\u0080' and <= '\u00FF'))
        {
            try
            {
                var repaired = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(text));
                if (!repaired.Contains('\uFFFD'))
                    text = repaired;
            }
            catch { /* keep original */ }
        }

        return text.Trim();
    }

    private static string? CleanName(string? value, int max = 64)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
            return null;
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }

    private static string CleanDeviceName(string? value, int max = 64)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "Устройство";
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
            return "Устройство";
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }

    private static string GuessDeviceName(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return "Устройство";
        if (userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android";
        if (userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return "Windows";
        return "Устройство";
    }

    private static string GuessPlatform(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return "";
        if (userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "android";
        if (userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "ios";
        if (userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return "windows";
        return "";
    }

    private string RootPage() => $$"""
        <!doctype html>
        <html lang="ru"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{BridgeInfo.ProductName}}</title>
        <style>
          body{font-family:Segoe UI,Arial,sans-serif;margin:0;background:#0f172a;color:#e2e8f0;
               display:flex;min-height:100vh;align-items:center;justify-content:center}
          .card{background:#1e293b;border:1px solid #334155;border-radius:16px;padding:32px;max-width:560px}
          h1{margin:0 0 8px;font-size:22px} p{color:#94a3b8;line-height:1.5} code{background:#0f172a;padding:2px 6px;border-radius:6px}
          .ok{color:#4ade80;font-weight:600}
        </style></head>
        <body><div class="card">
          <div class="ok">● ZnakScan Bridge работает</div>
          <h1>Локальный мост для заданий</h1>
          <p>Версия {{_options.Version}}. Порт {{_config.Current.Port}}.</p>
          <p>Сопряжение выполняется по QR-коду из окна программы на компьютере.
             API защищено токеном: <code>Authorization: Bearer …</code>.</p>
          <p>Этот сервер не выходит в интернет и принимает только локальные адреса.</p>
        </div></body></html>
        """;

    private string PairPage(bool success, string device, int port)
    {
        var title = success ? "Устройство сопряжено" : "Ссылка недействительна";
        var body = success
            ? $"<p>Устройство <b>{WebUtility.HtmlEncode(device)}</b> запомнило токен.</p>" +
              "<p>Вернитесь в приложение ZnakScan. Задания появятся автоматически — " +
              "можно начинать сканирование.</p>" +
              $"<p class=\"hint\">Сервер: http://{WebUtility.HtmlEncode(LanAddresses.PrimaryHost())}:{port}</p>"
            : "<p>Обновите QR-код в окне ZnakScan Bridge на компьютере и отсканируйте его заново.</p>" +
              "<p class=\"hint\">Если токен перегенерировали, старые ссылки перестают работать.</p>";

        return $$"""
            <!doctype html>
            <html lang="ru"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>{{title}} · {{BridgeInfo.ProductName}}</title>
            <style>
              body{font-family:Segoe UI,Arial,sans-serif;margin:0;background:#0f172a;color:#e2e8f0;
                   display:flex;min-height:100vh;align-items:center;justify-content:center;padding:16px;box-sizing:border-box}
              .card{background:#1e293b;border:1px solid #334155;border-radius:18px;padding:28px;max-width:520px}
              .icon{font-size:40px;line-height:1;margin-bottom:10px}
              h1{font-size:22px;margin:0 0 10px} p{color:#94a3b8;line-height:1.5}
              .hint{font-size:13px;color:#64748b;margin-top:18px;word-break:break-all}
              .ok{color:#4ade80}.bad{color:#f87171}
            </style></head>
            <body><div class="card">
              <div class="icon {{(success ? "ok" : "bad")}}">{{(success ? "✓" : "✕")}}</div>
              <h1>{{title}}</h1>
              {{body}}
              <p class="hint">ZnakScan Bridge {{_options.Version}} · подключение только по локальной сети</p>
            </div></body></html>
            """;
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { /* UI subscriber */ }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        if (_ownsPairingCode)
            _pairingCode.Dispose();
    }
}
