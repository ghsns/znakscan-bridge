using System.Globalization;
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
    /// <summary>
    /// Токен локальной страницы сопряжения (<c>/pairing</c>). Задаётся только в
    /// режиме службы: страница заменяет окно, в котором обычно виден QR. Без
    /// токена страница недоступна.
    /// </summary>
    public string? PairingPageToken { get; init; }
    /// <summary>
    /// Secret for state-changing loopback admin routes (<c>/admin/relay/*</c>),
    /// sent in <c>X-Admin-Token</c>. Falls back to <see cref="PairingPageToken"/>
    /// so a service installation can use the token from pairing-url.txt.
    /// </summary>
    public string? AdminToken { get; init; }
    public string Version { get; init; } = BridgeInfo.DefaultVersion;
}

public sealed class BridgeServer : IDisposable
{
    /// <summary>1С присылает пачку результатов; больше не принимаем (413).</summary>
    internal const int MaxLookupResultsBodyBytes = 512 * 1024;
    /// <summary>Тело запроса телефона (/lookup, /lookup/poll) — небольшое.</summary>
    internal const int MaxLookupPhoneBodyBytes = 64 * 1024;
    internal const int MaxLookupResultsPerPost = 200;
    internal const int MaxLookupRequestsPerPost = 20;
    internal const int MaxLookupPollIds = 50;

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
    private readonly PairingTicket _ticket;
    private readonly bool _ownsTicket;
    private readonly TransferActivity _activity;
    private readonly ScanQueueStore _scans;
    private readonly LookupStore _lookup;
    private readonly RelayService? _relay;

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
        PairingCode? pairingCode = null,
        PairingTicket? pairingTicket = null,
        ScanQueueStore? scanQueue = null,
        RelayService? relay = null,
        LookupStore? lookup = null)
    {
        _config = config;
        _tasks = tasks;
        _scans = scanQueue ?? new ScanQueueStore(Path.Combine(config.BaseDir, "scan-queue.json"));
        if (_scans.LoadWarning is { } scanWarning)
            log.Warn(scanWarning);
        _lookup = lookup ?? new LookupStore(Path.Combine(config.BaseDir, "lookup-queue.json"));
        if (_lookup.LoadWarning is { } lookupWarning)
            log.Warn(lookupWarning);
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
        _ticket = pairingTicket ?? new PairingTicket();
        _ownsTicket = pairingTicket is null;
        _relay = relay;
    }

    public event Action? StateChanged;

    /// <summary>Six-digit code shown in the window and accepted by POST /pair.</summary>
    public PairingCode PairCode => _pairingCode;

    /// <summary>One-time secret in the QR; rotated after every successful pairing.</summary>
    public PairingTicket Ticket => _ticket;

    public bool IsRunning { get { lock (_gate) return _running; } }
    public ScanQueueStore ScanQueue => _scans;
    public LookupStore Lookup => _lookup;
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
        AuthResult? auth = null;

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

            if (!await ValidateBrowserBoundaryAsync(context, path, method, ip).ConfigureAwait(false))
                return;

            if (path == "/favicon.ico")
            {
                context.Response.StatusCode = 204;
                context.Response.ContentLength64 = 0;
                return;
            }

            // 1С must learn the scan key before it can call any /scan/* route.
            // The file used to be the only source; this loopback-only endpoint
            // replaces it. It is deliberately *not* key-protected (the caller
            // does not have one yet) and never echoes the key into logs.
            if (path == "/scan/settings")
            {
                if (!IsLoopbackRequest(context))
                {
                    _ops.Add("scan", "запрос настроек не с loopback", ip, false);
                    await WriteJsonAsync(context, 403, new
                    {
                        ok = false,
                        error = "loopback_only",
                        detail = "scan settings are available only on 127.0.0.1/::1",
                    }).ConfigureAwait(false);
                    return;
                }

                if (method != "GET")
                {
                    await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false);
                    return;
                }

                if (!await AuthorizeScanSettingsAsync(context, ip).ConfigureAwait(false))
                    return;

                await HandleScanSettingsAsync(context).ConfigureAwait(false);
                return;
            }

            if (path is "/scan" or "/scan/next" or "/scan/state" or "/scan/info" or "/scan/task" or "/scan/phones"
                or "/scan/lookup/next" or "/scan/lookup/state" or "/scan/lookup/results")
            {
                if (!IsLoopbackRequest(context))
                {
                    _ops.Add("scan", "запрос не с loopback", ip, false);
                    await WriteJsonAsync(context, 403, new
                    {
                        ok = false,
                        error = "loopback_only",
                        detail = "scan queue API is available only on 127.0.0.1/::1",
                    }).ConfigureAwait(false);
                    return;
                }

                if (!await AuthorizeScanAsync(context, ip).ConfigureAwait(false))
                    return;

                if (path == "/scan")
                {
                    if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                    await HandleScanPostAsync(context, ip).ConfigureAwait(false);
                    return;
                }

                if (path == "/scan/next")
                {
                    if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                    await HandleScanNextAsync(context).ConfigureAwait(false);
                    return;
                }

                if (path == "/scan/info")
                {
                    if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                    await HandleScanInfoAsync(context).ConfigureAwait(false);
                    return;
                }

                if (path == "/scan/phones")
                {
                    if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                    await HandleScanPhonesAsync(context).ConfigureAwait(false);
                    return;
                }

                if (path == "/scan/lookup/next")
                {
                    if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                    await HandleLookupNextAsync(context).ConfigureAwait(false);
                    return;
                }

                if (path == "/scan/lookup/state")
                {
                    if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                    await HandleLookupStateAsync(context).ConfigureAwait(false);
                    return;
                }

                if (path == "/scan/lookup/results")
                {
                    if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                    await HandleLookupResultsPostAsync(context, ip).ConfigureAwait(false);
                    return;
                }

                if (path == "/scan/task")
                {
                    if (method == "POST")
                    {
                        await HandleScanTaskPostAsync(context, ip).ConfigureAwait(false);
                        return;
                    }

                    if (method == "GET")
                    {
                        await HandleScanTaskGetAsync(context, ip).ConfigureAwait(false);
                        return;
                    }

                    if (method == "DELETE")
                    {
                        await HandleScanTaskDeleteAsync(context, ip).ConfigureAwait(false);
                        return;
                    }

                    await MethodNotAllowedAsync(context, "GET, POST, DELETE").ConfigureAwait(false);
                    return;
                }

                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                var scanState = _scans.GetState();
                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    count = scanState.Count,
                    earliest_id = scanState.EarliestId,
                    latest_id = scanState.LatestId,
                    next_id = scanState.NextId,
                }).ConfigureAwait(false);
                return;
            }

            if (path == "/admin/relay/phones" ||
                path.StartsWith("/admin/relay/phones/", StringComparison.Ordinal))
            {
                if (!IsLoopbackRequest(context))
                {
                    _ops.Add("relay.admin", "admin API с нелокального адреса", ip, false);
                    _log.Warn($"Отклонён запрос к admin API с нелокального адреса {ip} ({method} {path}).");
                    await WriteJsonAsync(context, 403, new
                    {
                        ok = false,
                        error = "loopback_only",
                        detail = "relay admin API is available only on 127.0.0.1/::1",
                    }).ConfigureAwait(false);
                    return;
                }

                if (method != "GET")
                {
                    if (!HasValidAdminToken(context))
                    {
                        _ops.Add("relay.admin", "admin API без токена", ip, false);
                        _log.Warn($"Отклонён запрос к admin API без токена ({ip}, {method} {path}).");
                        await WriteJsonAsync(context, 403, new
                        {
                            ok = false,
                            error = "admin_token_required",
                            detail = "state-changing admin requests require X-Admin-Token",
                        }).ConfigureAwait(false);
                        return;
                    }

                    if (method == "POST" && context.Request.HasEntityBody &&
                        !IsJsonContentType(context.Request.ContentType))
                    {
                        await WriteJsonAsync(context, 415, new
                        {
                            ok = false,
                            error = "unsupported_media_type",
                            detail = "admin POST body must be application/json",
                        }).ConfigureAwait(false);
                        return;
                    }
                }

                await HandleAdminRelayAsync(context, ip, method, path).ConfigureAwait(false);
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

            // Окна у службы нет: QR и кнопки сопряжения отдаёт эта локальная
            // страница. Только 127.0.0.1 и только по токену из pairing-url.txt,
            // иначе любая внешняя страница могла бы POST-ом добавить телефон.
            if (path == "/pairing")
            {
                if (!IsLoopbackRequest(context))
                {
                    _ops.Add("relay.admin", "страница сопряжения с нелокального адреса", ip, false);
                    await WriteJsonAsync(context, 403, new
                    {
                        ok = false,
                        error = "loopback_only",
                        detail = "pairing page is available only on 127.0.0.1/::1",
                    }).ConfigureAwait(false);
                    return;
                }

                if (method is not ("GET" or "POST"))
                {
                    await MethodNotAllowedAsync(context, "GET, POST").ConfigureAwait(false);
                    return;
                }

                await HandlePairingPageAsync(context, ip, method).ConfigureAwait(false);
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
                path == "/devices" || path.StartsWith("/devices/", StringComparison.Ordinal) ||
                path == "/upload" || path == "/tasks" || path.StartsWith("/tasks/", StringComparison.Ordinal) ||
                path == "/lookup" || path == "/lookup/poll")
            {
                auth = await AuthorizeAsync(context, ip).ConfigureAwait(false);
                if (auth is null)
                    return;
            }

            if (path == "/lookup")
            {
                if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                await HandleLookupPostAsync(context, ip, auth).ConfigureAwait(false);
                return;
            }

            if (path == "/lookup/poll")
            {
                if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                await HandleLookupPollAsync(context, ip).ConfigureAwait(false);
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

            if (path == "/devices")
            {
                if (method != "GET") { await MethodNotAllowedAsync(context, "GET").ConfigureAwait(false); return; }
                await HandleDevicesAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/devices/revoke-all")
            {
                if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                if (!IsLoopbackRequest(context))
                {
                    _ops.Add("device.revoke", "revoke-all с нелокального адреса", ip, false);
                    _log.Warn($"Отклонён /devices/revoke-all с нелокального адреса {ip}: " +
                              "массовый отзыв доступен только с этого ПК.");
                    await WriteJsonAsync(context, 403, new
                    {
                        ok = false,
                        error = "loopback_only",
                        detail = "revoke-all is available only from the PC running the Bridge",
                    }).ConfigureAwait(false);
                    return;
                }
                await HandleRevokeAllAsync(context, ip).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/devices/", StringComparison.Ordinal))
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 3 && segments[0] == "devices" && segments[2] == "revoke")
                {
                    if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                    await HandleRevokeDeviceAsync(context, ip, Uri.UnescapeDataString(segments[1])).ConfigureAwait(false);
                    return;
                }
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
                        await HandleClaimAsync(context, ip, id, auth).ConfigureAwait(false);
                        return;
                    }
                    if (action == "ack")
                    {
                        if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                        await HandleAckAsync(context, ip, id, auth).ConfigureAwait(false);
                        return;
                    }
                    if (action == "release")
                    {
                        if (method != "POST") { await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false); return; }
                        await HandleReleaseAsync(context, ip, id, auth).ConfigureAwait(false);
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

    internal static bool IsLoopbackAddress(IPAddress? address)
    {
        var normalized = NormalizeAddress(address);
        return normalized is not null && IPAddress.IsLoopback(normalized);
    }

    /// <summary>
    /// Loopback-only routes must be addressed to a loopback Host name (DNS
    /// rebinding sends Host: attacker.example to 127.0.0.1). Browser requests with
    /// a foreign Origin or Sec-Fetch-Site are rejected on every route.
    /// </summary>
    private async Task<bool> ValidateBrowserBoundaryAsync(
        HttpListenerContext context, string path, string method, string ip)
    {
        var hostHeader = context.Request.Headers["Host"];
        var loopbackOnly = IsLoopbackOnlyPath(path);
        if (!TryParseHostHeader(hostHeader, out var host, out _) ||
            !IsAllowedHost(host, loopbackOnly, context))
        {
            _ops.Add("http.deny", $"недопустимый Host ({method} {path})", ip, false);
            _log.Warn($"Отклонён запрос с недопустимым Host «{hostHeader}» ({ip}, {method} {path}).");
            await WriteJsonAsync(context, 403, new
            {
                ok = false,
                error = "bad_host",
                detail = loopbackOnly
                    ? "loopback routes accept only 127.0.0.1, localhost or [::1]"
                    : "host header is not a local address of this Bridge",
            }).ConfigureAwait(false);
            return false;
        }

        var origin = context.Request.Headers["Origin"];
        if (!string.IsNullOrWhiteSpace(origin) && !IsSameOrigin(origin, hostHeader))
        {
            _ops.Add("http.deny", $"чужой Origin ({method} {path})", ip, false);
            _log.Warn($"Отклонён запрос с чужим Origin ({ip}, {method} {path}).");
            await WriteJsonAsync(context, 403, new
            {
                ok = false,
                error = "bad_origin",
                detail = "cross-origin browser requests are not allowed",
            }).ConfigureAwait(false);
            return false;
        }

        var fetchSite = context.Request.Headers["Sec-Fetch-Site"];
        if (!string.IsNullOrWhiteSpace(fetchSite))
        {
            var value = fetchSite.Trim().ToLowerInvariant();
            if (value is not ("same-origin" or "none"))
            {
                _ops.Add("http.deny", $"cross-site запрос ({method} {path})", ip, false);
                _log.Warn($"Отклонён cross-site запрос ({ip}, {method} {path}, Sec-Fetch-Site={value}).");
                await WriteJsonAsync(context, 403, new
                {
                    ok = false,
                    error = "cross_origin",
                    detail = "cross-site browser requests are not allowed",
                }).ConfigureAwait(false);
                return false;
            }
        }

        return true;
    }

    private static bool IsLoopbackOnlyPath(string path) =>
        path == "/scan/settings" ||
        path == "/scan" ||
        path.StartsWith("/scan/", StringComparison.Ordinal) ||
        path == "/admin/relay/phones" ||
        path.StartsWith("/admin/relay/phones/", StringComparison.Ordinal) ||
        path == "/pairing" ||
        path == "/devices/revoke-all";

    internal static bool TryParseHostHeader(string? value, out string host, out int port)
    {
        host = "";
        port = 80;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var text = value.Trim();
        if (text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) ||
                          c is '/' or '\\' or '?' or '#' or '@'))
            return false;

        string portText;
        if (text.StartsWith('['))
        {
            var end = text.IndexOf(']');
            if (end <= 1)
                return false;
            host = text[1..end].ToLowerInvariant();
            if (!IPAddress.TryParse(host, out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return false;
            if (end + 1 < text.Length)
            {
                if (text[end + 1] != ':')
                    return false;
                portText = text[(end + 2)..];
            }
            else
            {
                portText = "";
            }
        }
        else
        {
            if (text.Count(c => c == ':') > 1)
                return false;
            var colon = text.LastIndexOf(':');
            if (colon >= 0)
            {
                host = text[..colon];
                portText = text[(colon + 1)..];
            }
            else
            {
                host = text;
                portText = "";
            }

            host = host.ToLowerInvariant();
            if (host.Length == 0 || host.Any(c => c is '[' or ']'))
                return false;
        }

        if (portText.Length > 0)
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
                port is < 1 or > 65535)
                return false;
        }

        return host.Length > 0;
    }

    private static bool IsLoopbackHostName(string host) =>
        host is "localhost" or "127.0.0.1" or "::1";

    private static bool IsAllowedHost(string host, bool loopbackOnly, HttpListenerContext context)
    {
        if (IsLoopbackHostName(host))
            return true;
        if (loopbackOnly)
            return false;

        if (string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            var dns = System.Net.Dns.GetHostName();
            if (string.Equals(host, dns, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, dns + ".local", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch
        {
            // DNS name is best effort.
        }

        if (IPAddress.TryParse(host, out var parsed))
        {
            var normalized = NormalizeAddress(parsed);
            var local = NormalizeAddress(context.Request.LocalEndPoint?.Address);
            if (normalized is not null && local is not null &&
                !local.Equals(IPAddress.Any) && !local.Equals(IPAddress.IPv6Any) &&
                normalized.Equals(local))
                return true;

            try
            {
                if (LanAddresses.GetLanAddresses().Any(a =>
                        string.Equals(a.Address, host, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            catch
            {
                // Adapter enumeration is best effort.
            }
        }

        return false;
    }

    private static bool IsSameOrigin(string origin, string? hostHeader)
    {
        var text = origin.Trim();
        if (text.Length == 0 || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!TryParseHostHeader(hostHeader, out var host, out var port))
            return false;

        var originHost = uri.Host;
        if (originHost.StartsWith('[') && originHost.EndsWith(']'))
            originHost = originHost[1..^1];
        originHost = originHost.ToLowerInvariant();
        if (!HostsEqual(originHost, host))
            return false;

        return uri.Port == port;
    }

    private static bool HostsEqual(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(left, out var a) &&
               IPAddress.TryParse(right, out var b) &&
               Equals(NormalizeAddress(a), NormalizeAddress(b));
    }

    private string? EffectiveAdminToken =>
        !string.IsNullOrWhiteSpace(_options.AdminToken) ? _options.AdminToken : _options.PairingPageToken;

    private bool HasValidAdminToken(HttpListenerContext context)
    {
        var expected = EffectiveAdminToken;
        if (string.IsNullOrWhiteSpace(expected))
            return false;
        var presented = context.Request.Headers["X-Admin-Token"];
        return TokenGenerator.FixedTimeEquals(expected, presented);
    }

    private static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        var media = contentType.Split(';', 2)[0].Trim();
        return string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the request carries headers typical for a browser (and never for
    /// the 1С HTTP client). Such requests must present X-Scan-Key/admin token.
    /// </summary>
    private static bool HasBrowserHeaders(HttpListenerContext context)
    {
        var headers = context.Request.Headers;
        if (!string.IsNullOrEmpty(headers["Origin"]) ||
            !string.IsNullOrEmpty(headers["Referer"]) ||
            !string.IsNullOrEmpty(headers["Upgrade-Insecure-Requests"]) ||
            !string.IsNullOrEmpty(headers["X-Requested-With"]) ||
            !string.IsNullOrEmpty(headers["Accept-Language"]))
            return true;

        var keys = headers.AllKeys;
        if (keys is not null)
        {
            foreach (var key in keys)
            {
                if (!string.IsNullOrEmpty(key) &&
                    key.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        var ua = headers["User-Agent"];
        if (!string.IsNullOrWhiteSpace(ua) &&
            (ua.Contains("Mozilla/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("AppleWebKit/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("OPR/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("Trident/", StringComparison.OrdinalIgnoreCase) ||
             ua.Contains("MSIE ", StringComparison.OrdinalIgnoreCase)))
            return true;

        var accept = headers["Accept"];
        if (!string.IsNullOrWhiteSpace(accept) &&
            (accept.Contains("text/html", StringComparison.OrdinalIgnoreCase) ||
             accept.Contains("application/xhtml", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    /// <summary>
    /// Legacy 1С compatibility for GET /scan/settings: the existing 1С extension
    /// calls this endpoint on loopback without X-Scan-Key and sends neither Origin
    /// nor Sec-Fetch-* headers. Known tradeoff: any local non-browser process on
    /// this PC can still read the scan key this way (shared/RDS PCs should use the
    /// ACL-protected 1c_scan_settings.txt); browser/DNS-rebinding requests are
    /// blocked by the loopback Host check and browser-header rejection.
    /// </summary>
    private static bool IsLegacyOneCRequest(HttpListenerContext context) =>
        !HasBrowserHeaders(context);

    private async Task<bool> AuthorizeScanSettingsAsync(HttpListenerContext context, string ip)
    {
        var expected = _config.Current.ScanApiKey;
        var presented = context.Request.Headers["X-Scan-Key"];
        var hasScanKey = !string.IsNullOrEmpty(presented);
        var hasAdminToken = !string.IsNullOrEmpty(context.Request.Headers["X-Admin-Token"]);

        if (TokenGenerator.FixedTimeEquals(expected, presented) || HasValidAdminToken(context))
            return true;

        // An explicitly presented but wrong credential must not fall back to the
        // legacy unauthenticated 1С path.
        if (hasScanKey || hasAdminToken)
        {
            _ops.Add("scan", "запрос настроек с неверным ключом", ip, false);
            _log.Warn($"Отклонён запрос /scan/settings с неверным ключом ({ip}).");
            await WriteJsonAsync(context, 401, new
            {
                ok = false,
                error = "unauthorized",
                detail = "X-Scan-Key or admin token is required",
            }).ConfigureAwait(false);
            return false;
        }

        if (IsLegacyOneCRequest(context))
            return true;

        _ops.Add("scan", "браузерный запрос настроек без ключа", ip, false);
        _log.Warn($"Отклонён браузерный запрос /scan/settings без X-Scan-Key ({ip}).");
        await WriteJsonAsync(context, 403, new
        {
            ok = false,
            error = "browser_request_forbidden",
            detail = "browser requests to /scan/settings require X-Scan-Key or admin token",
        }).ConfigureAwait(false);
        return false;
    }

    /// <summary>Test seam: pretend the request came from the LAN (shared-PC/RDS scenario).</summary>
    internal bool TreatAsNonLoopbackForTests { get; set; }

    private bool IsLoopbackRequest(HttpListenerContext context) =>
        !TreatAsNonLoopbackForTests && IsLoopbackAddress(context.Request.RemoteEndPoint?.Address);

    private async Task<bool> AuthorizeScanAsync(HttpListenerContext context, string ip)
    {
        var expected = _config.Current.ScanApiKey;
        var presented = context.Request.Headers["X-Scan-Key"];
        if (!TokenGenerator.FixedTimeEquals(expected, presented))
        {
            _ops.Add("scan", "неверный ключ скана", ip, false);
            _log.Warn($"Отклонён запрос к очереди сканов: неверный X-Scan-Key ({ip}).");
            await WriteJsonAsync(context, 401, new
            {
                ok = false,
                error = "unauthorized",
                detail = "X-Scan-Key is required",
            }).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    private async Task HandleScanPostAsync(HttpListenerContext context, string ip)
    {
        var body = await MultipartFormParser.ReadBodyAsync(
            context.Request.InputStream,
            context.Request.ContentLength64,
            16 * 1024).ConfigureAwait(false);
        if (body.Length == 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "empty_body" }).ConfigureAwait(false);
            return;
        }

        string code;
        DateTimeOffset? ts = null;
        string? device = null;
        try
        {
            using var doc = JsonDocument.Parse(TrimBom(body));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                return;
            }

            if (!doc.RootElement.TryGetProperty("code", out var codeElement) ||
                codeElement.ValueKind != JsonValueKind.String)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "code_required" }).ConfigureAwait(false);
                return;
            }

            code = codeElement.GetString() ?? "";
            if (TryScanTimestamp(doc.RootElement, out var parsedTs, out var tsError))
            {
                ts = parsedTs;
            }
            else
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_ts", detail = tsError }).ConfigureAwait(false);
                return;
            }

            if (doc.RootElement.TryGetProperty("device", out var deviceElement) &&
                deviceElement.ValueKind == JsonValueKind.String)
            {
                device = deviceElement.GetString();
            }
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "code_required" }).ConfigureAwait(false);
            return;
        }

        try
        {
            var saved = _scans.Append(code, ts, device);
            var state = _scans.GetState();
            _ops.Add("scan.add", $"код #{saved.Id}", ip, true, saved.Device ?? "—");
            _log.Info($"Скан #{saved.Id} добавлен в очередь 1С (устройство: {saved.Device ?? "—"}).");
            await WriteJsonAsync(context, 200, new
            {
                ok = true,
                id = saved.Id,
                code = saved.Code,
                ts = saved.Ts,
                device = saved.Device,
                count = state.Count,
                earliest_id = state.EarliestId,
                latest_id = state.LatestId,
            }).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_code", detail = ex.Message }).ConfigureAwait(false);
        }
    }

    private static bool TryScanTimestamp(JsonElement root, out DateTimeOffset? ts, out string? error)
    {
        ts = null;
        error = null;
        if (!root.TryGetProperty("ts", out var element) ||
            element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            if (string.IsNullOrWhiteSpace(text))
                return true;
            if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
            {
                ts = parsed;
                return true;
            }

            error = "ts must be ISO 8601 (2026-12-01T12:00:00Z) or Unix time";
            return false;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var unix))
        {
            // Секунды и миллисекунды: 1e11 — граница между 1973 и 5138 годом в мс.
            ts = unix >= 100_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(unix)
                : DateTimeOffset.FromUnixTimeSeconds(unix);
            return true;
        }

        error = "ts must be a string or a number";
        return false;
    }

    private async Task HandleScanNextAsync(HttpListenerContext context)
    {
        if (!long.TryParse(context.Request.QueryString["after"] ?? "0",
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var after) || after < 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_after" }).ConfigureAwait(false);
            return;
        }

        var waitSeconds = 0.0;
        var waitRaw = context.Request.QueryString["wait"];
        if (!string.IsNullOrWhiteSpace(waitRaw) &&
            (!double.TryParse(waitRaw, System.Globalization.NumberStyles.Float,
                 System.Globalization.CultureInfo.InvariantCulture, out waitSeconds) ||
             waitSeconds < 0 || double.IsNaN(waitSeconds) || double.IsInfinity(waitSeconds)))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_wait" }).ConfigureAwait(false);
            return;
        }

        var limit = 100;
        var limitRaw = context.Request.QueryString["limit"];
        if (!string.IsNullOrWhiteSpace(limitRaw) &&
            (!int.TryParse(limitRaw, System.Globalization.NumberStyles.Integer,
                 System.Globalization.CultureInfo.InvariantCulture, out limit) || limit <= 0))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_limit" }).ConfigureAwait(false);
            return;
        }

        waitSeconds = Math.Clamp(waitSeconds, 0, 25);
        limit = Math.Clamp(limit, 1, 100);

        var cancellation = _shutdown?.Token ?? CancellationToken.None;
        var batch = await _scans.WaitForCodesAsync(
            after,
            limit,
            TimeSpan.FromSeconds(waitSeconds),
            cancellation).ConfigureAwait(false);

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            codes = batch.Codes.Select(c => new
            {
                id = c.Id,
                code = c.Code,
                ts = c.Ts,
                device = c.Device,
            }).ToArray(),
            next_after = batch.NextAfter,
            lost = batch.Lost,
            earliest_id = batch.EarliestId,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 1С забирает очередь «Информация о товаре»: long-poll по монотонному id.
    /// Только loopback и <c>X-Scan-Key</c>; контракт совпадает с <c>/scan/next</c>,
    /// но элементы — запросы карточек, а не коды маркировки.
    /// </summary>
    private async Task HandleLookupNextAsync(HttpListenerContext context)
    {
        if (!long.TryParse(context.Request.QueryString["after"] ?? "0",
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var after) || after < 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_after" }).ConfigureAwait(false);
            return;
        }

        var waitSeconds = 1.0;
        var waitRaw = context.Request.QueryString["wait"];
        if (!string.IsNullOrWhiteSpace(waitRaw) &&
            (!double.TryParse(waitRaw, System.Globalization.NumberStyles.Float,
                 System.Globalization.CultureInfo.InvariantCulture, out waitSeconds) ||
             waitSeconds < 0 || double.IsNaN(waitSeconds) || double.IsInfinity(waitSeconds)))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_wait" }).ConfigureAwait(false);
            return;
        }

        var limit = 50;
        var limitRaw = context.Request.QueryString["limit"];
        if (!string.IsNullOrWhiteSpace(limitRaw) &&
            (!int.TryParse(limitRaw, System.Globalization.NumberStyles.Integer,
                 System.Globalization.CultureInfo.InvariantCulture, out limit) || limit <= 0))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_limit" }).ConfigureAwait(false);
            return;
        }

        waitSeconds = Math.Clamp(waitSeconds, 0, 25);
        limit = Math.Clamp(limit, 1, 50);

        var cancellation = _shutdown?.Token ?? CancellationToken.None;
        var batch = await _lookup.WaitForRequestsAsync(
            after,
            limit,
            TimeSpan.FromSeconds(waitSeconds),
            cancellation).ConfigureAwait(false);

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            items = batch.Items.Select(item => new
            {
                id = item.Id,
                request_id = item.RequestId,
                code = item.Code,
                format = item.Format,
                device = item.Device,
                ts = item.Ts,
            }).ToArray(),
            next_after = batch.NextAfter,
            lost = batch.Lost,
            earliest_id = batch.EarliestId,
        }).ConfigureAwait(false);
    }

    private async Task HandleLookupStateAsync(HttpListenerContext context)
    {
        var state = _lookup.GetState();
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            count = state.Count,
            pending = state.Pending,
            ready = state.Ready,
            not_found = state.NotFound,
            error = state.Error,
            earliest_id = state.EarliestId,
            latest_id = state.LatestId,
            next_id = state.NextId,
            capacity = state.Capacity,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 1С отвечает пачкой карточек. Идемпотентность по request_id: повтор не
    /// перезаписывает карточку; неизвестные id уходят в <c>unknown</c>, чтобы
    /// 1С могла просто двигать курсор. Содержимое в журнал не пишется.
    /// </summary>
    private async Task HandleLookupResultsPostAsync(HttpListenerContext context, string ip)
    {
        byte[] body;
        try
        {
            body = await MultipartFormParser.ReadBodyAsync(
                context.Request.InputStream,
                context.Request.ContentLength64,
                MaxLookupResultsBodyBytes).ConfigureAwait(false);
        }
        catch (MultipartLimitException)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = MaxLookupResultsBodyBytes,
                detail = "lookup results body is too large",
            }).ConfigureAwait(false);
            return;
        }

        if (body.Length == 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "empty_body" }).ConfigureAwait(false);
            return;
        }

        var inputs = new List<LookupResultInput>();
        var malformed = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(TrimBom(body));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("results", out var resultsElement) ||
                resultsElement.ValueKind != JsonValueKind.Array)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                return;
            }

            if (resultsElement.GetArrayLength() > MaxLookupResultsPerPost)
            {
                await WriteJsonAsync(context, 400, new
                {
                    ok = false,
                    error = "too_many_results",
                    limit = MaxLookupResultsPerPost,
                }).ConfigureAwait(false);
                return;
            }

            foreach (var item in resultsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                    return;
                }

                var requestId = item.TryGetProperty("request_id", out var idElement) &&
                                idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString() ?? ""
                    : "";
                if (requestId.Length == 0)
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "request_id_required",
                    }).ConfigureAwait(false);
                    return;
                }

                var statusText = item.TryGetProperty("status", out var statusElement) &&
                                 statusElement.ValueKind == JsonValueKind.String
                    ? statusElement.GetString()
                    : null;
                if (!LookupValidation.TryParseStatus(statusText, out var status) ||
                    status == LookupStatus.Pending)
                {
                    // Некорректный статус не должен ронять всю пачку: id уйдёт
                    // в unknown, 1С продолжит со следующим.
                    malformed.Add(requestId);
                    continue;
                }

                var fields = new List<LookupField>();
                if (item.TryGetProperty("fields", out var fieldsElement) &&
                    fieldsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var fieldElement in fieldsElement.EnumerateArray())
                    {
                        if (fieldElement.ValueKind != JsonValueKind.Object)
                            continue;
                        fields.Add(new LookupField
                        {
                            Label = JsonText(fieldElement, "label") ?? "",
                            Value = JsonText(fieldElement, "value") ?? "",
                            Group = JsonText(fieldElement, "group"),
                        });
                        if (fields.Count >= LookupValidation.MaxFields)
                            break;
                    }
                }

                string? errorCode = null;
                string? errorText = null;
                if (item.TryGetProperty("error", out var errorElement) &&
                    errorElement.ValueKind == JsonValueKind.Object)
                {
                    errorCode = JsonText(errorElement, "code");
                    errorText = JsonText(errorElement, "text");
                }

                var found = item.TryGetProperty("found", out var foundElement) &&
                            foundElement.ValueKind == JsonValueKind.True;
                var ttl = item.TryGetProperty("ttl_seconds", out var ttlElement) &&
                          ttlElement.ValueKind == JsonValueKind.Number &&
                          ttlElement.TryGetInt32(out var ttlValue)
                    ? ttlValue
                    : (int?)null;
                var updatedAt = TryParseJsonDate(item, "updated_at");

                inputs.Add(new LookupResultInput(
                    requestId,
                    status,
                    found,
                    JsonText(item, "title"),
                    JsonText(item, "subtitle"),
                    updatedAt,
                    ttl,
                    fields,
                    errorCode,
                    errorText));
            }
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
            return;
        }

        var outcome = _lookup.AcceptResults(inputs);
        var unknown = outcome.Unknown.Concat(malformed)
            .Where(id => id is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _ops.Add("scan.lookup.results", $"результатов информации о товаре: {outcome.Accepted}", ip, true);
        _log.Info($"1С: принято результатов информации о товаре — {outcome.Accepted}, " +
                  $"неизвестных — {unknown.Length}.");

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            accepted = outcome.Accepted,
            unknown,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Телефон (только paired device) ставит запросы карточек в очередь.
    /// request_id — ключ идемпотентности; коды и карточки не логируются.
    /// </summary>
    private async Task HandleLookupPostAsync(HttpListenerContext context, string ip, AuthResult? auth)
    {
        byte[] body;
        try
        {
            body = await MultipartFormParser.ReadBodyAsync(
                context.Request.InputStream,
                context.Request.ContentLength64,
                MaxLookupPhoneBodyBytes).ConfigureAwait(false);
        }
        catch (MultipartLimitException)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = MaxLookupPhoneBodyBytes,
            }).ConfigureAwait(false);
            return;
        }

        if (body.Length == 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "empty_body" }).ConfigureAwait(false);
            return;
        }

        var inputs = new List<LookupInput>();
        try
        {
            using var doc = JsonDocument.Parse(TrimBom(body));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("requests", out var requestsElement) ||
                requestsElement.ValueKind != JsonValueKind.Array)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                return;
            }

            if (requestsElement.GetArrayLength() == 0)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "empty_requests" }).ConfigureAwait(false);
                return;
            }

            if (requestsElement.GetArrayLength() > MaxLookupRequestsPerPost)
            {
                await WriteJsonAsync(context, 400, new
                {
                    ok = false,
                    error = "too_many_requests",
                    limit = MaxLookupRequestsPerPost,
                }).ConfigureAwait(false);
                return;
            }

            foreach (var item in requestsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                    return;
                }

                var requestId = JsonText(item, "request_id") ?? "";
                var cleanedId = LookupValidation.CleanRequestId(requestId);
                if (cleanedId.Length == 0 || cleanedId.Length != requestId.Trim().Length)
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = string.IsNullOrWhiteSpace(requestId) ? "request_id_required" : "bad_request_id",
                        max_length = LookupValidation.MaxRequestIdLength,
                    }).ConfigureAwait(false);
                    return;
                }

                var code = JsonText(item, "code") ?? "";
                var cleanedCode = LookupValidation.CleanCode(code, _lookup.Options.MaxCodeLength);
                if (cleanedCode.Length == 0)
                {
                    await WriteJsonAsync(context, 400, new { ok = false, error = "code_required" }).ConfigureAwait(false);
                    return;
                }

                if (code.Length > LookupValidation.MaxCodeLength)
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "code_too_long",
                        max_length = LookupValidation.MaxCodeLength,
                    }).ConfigureAwait(false);
                    return;
                }

                var format = JsonText(item, "format") ?? "";
                if (!LookupValidation.TryNormalizeFormat(format, out _))
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "bad_format",
                        allowed = LookupFormats,
                    }).ConfigureAwait(false);
                    return;
                }

                if (!TryScanTimestamp(item, out var ts, out var tsError))
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "bad_ts",
                        detail = tsError,
                    }).ConfigureAwait(false);
                    return;
                }

                inputs.Add(new LookupInput(requestId, code, format, ts));
            }
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
            return;
        }

        var deviceId = auth?.DeviceId ?? "";
        var deviceName = LookupDeviceName(deviceId);
        var owner = "local:" + (deviceId.Length == 0 ? "unknown" : deviceId);
        var outcome = _lookup.Append(inputs, deviceName, owner);

        if (outcome.Accepted == 0 && outcome.QueueFull)
        {
            await WriteJsonAsync(context, 429, new
            {
                ok = false,
                error = "queue_full",
                detail = "too many pending lookup requests",
                retry_after_seconds = 5,
            }).ConfigureAwait(false);
            return;
        }

        if (outcome.Accepted == 0 && outcome.RateLimited)
        {
            await WriteJsonAsync(context, 429, new
            {
                ok = false,
                error = "rate_limited",
                detail = "too many lookup requests",
                retry_after_seconds = 10,
            }).ConfigureAwait(false);
            return;
        }

        _ops.Add("scan.lookup.add", $"запросов информации о товаре: {outcome.Accepted}", ip, true,
            deviceName.Length == 0 ? null : deviceName);
        _log.Info($"Телефон {DeviceTokens.ShortId(deviceId)}: запросов информации о товаре — {outcome.Accepted}.");

        await WriteJsonAsync(context, 202, new
        {
            ok = true,
            accepted = outcome.Accepted,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Long-poll результата карточки для paired device. <c>ids</c> — request_id
    /// (или числовой id) из ответа <c>POST /lookup</c>; <c>pending</c> — что ещё
    /// не готово.
    /// </summary>
    private async Task HandleLookupPollAsync(HttpListenerContext context, string ip)
    {
        byte[] body;
        try
        {
            body = await MultipartFormParser.ReadBodyAsync(
                context.Request.InputStream,
                context.Request.ContentLength64,
                MaxLookupPhoneBodyBytes).ConfigureAwait(false);
        }
        catch (MultipartLimitException)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = MaxLookupPhoneBodyBytes,
            }).ConfigureAwait(false);
            return;
        }

        if (body.Length == 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "empty_body" }).ConfigureAwait(false);
            return;
        }

        var ids = new List<string>();
        var numericIds = new List<long>();
        var waitSeconds = 0.0;
        try
        {
            using var doc = JsonDocument.Parse(TrimBom(body));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("ids", out var idsElement) ||
                idsElement.ValueKind != JsonValueKind.Array)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                return;
            }

            if (idsElement.GetArrayLength() > MaxLookupPollIds)
            {
                await WriteJsonAsync(context, 400, new
                {
                    ok = false,
                    error = "too_many_ids",
                    limit = MaxLookupPollIds,
                }).ConfigureAwait(false);
                return;
            }

            foreach (var idElement in idsElement.EnumerateArray())
            {
                if (idElement.ValueKind == JsonValueKind.String)
                {
                    var value = idElement.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                        ids.Add(value);
                }
                else if (idElement.ValueKind == JsonValueKind.Number)
                {
                    // Explicit JSON number: the protocol's separate internal-row-id form.
                    if (idElement.TryGetInt64(out var numericId))
                        numericIds.Add(numericId);
                }
            }

            if (root.TryGetProperty("wait", out var waitElement) &&
                waitElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                if (waitElement.ValueKind != JsonValueKind.Number ||
                    !waitElement.TryGetDouble(out waitSeconds) ||
                    waitSeconds < 0 || double.IsNaN(waitSeconds) || double.IsInfinity(waitSeconds))
                {
                    await WriteJsonAsync(context, 400, new { ok = false, error = "bad_wait" }).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
            return;
        }

        if (ids.Count == 0 && numericIds.Count == 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "ids_required" }).ConfigureAwait(false);
            return;
        }

        waitSeconds = Math.Clamp(waitSeconds, 0, 25);
        var cancellation = _shutdown?.Token ?? CancellationToken.None;
        var outcome = await _lookup.WaitForResultsAsync(
            ids,
            numericIds,
            TimeSpan.FromSeconds(waitSeconds),
            cancellation).ConfigureAwait(false);

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            results = outcome.Results.Select(LookupValidation.ResultToDto).ToArray(),
            pending = outcome.Pending.ToArray(),
        }).ConfigureAwait(false);
    }

    private string LookupDeviceName(string deviceId)
    {
        if (deviceId.Length > 0)
        {
            var device = _config.Current.PairedDevices.FirstOrDefault(d =>
                d is not null && string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (device is not null && !string.IsNullOrWhiteSpace(device.Name))
                return LookupValidation.CleanText(device.Name, 64);
        }

        return deviceId.Length == 0 ? "Телефон" : DeviceTokens.ShortId(deviceId);
    }

    private static string[] LookupFormats =>
        new[] { "QRCode", "DataMatrix", "EAN13", "EAN8", "UPCA", "Code128" };

    private static string? JsonText(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? TryParseJsonDate(JsonElement element, string name)
    {
        var text = JsonText(element, name);
        if (string.IsNullOrWhiteSpace(text))
            return null;
        return DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    /// <summary>
    /// Where 1С should drop task files and what this Bridge is running with.
    /// Loopback + <c>X-Scan-Key</c> only; no secrets, only paths and flags.
    /// </summary>
    private async Task HandleScanInfoAsync(HttpListenerContext context)
    {
        var cfg = _config.Current;
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            version = _options.Version,
            in_dir = _tasks.InDir,
            out_dir = _tasks.OutDir,
            processed_dir = _tasks.ProcessedDir,
            port = cfg.Port,
            relay = new
            {
                enabled = cfg.RelayEnabled,
                configured = IsRelayConfigured(cfg),
            },
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Everything the local 1С integration needs: port, scan key and folders.
    ///
    /// Loopback only. Accepts X-Scan-Key/X-Admin-Token, or the legacy 1С request
    /// without a key ONLY when no browser headers are present (Origin/Referer/
    /// Sec-Fetch-*/browser UA/Accept: text/html). Known compromise: a local
    /// non-browser process on this PC can still read the key; a shared/RDS PC
    /// should keep using the ACL-protected <c>1c_scan_settings.txt</c>. The key is
    /// never written to the log or to an error body.
    /// </summary>
    private async Task HandleScanSettingsAsync(HttpListenerContext context)
    {
        var cfg = _config.Current;
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            version = _options.Version,
            port = cfg.Port,
            scan_key = cfg.ScanApiKey,
            in_dir = _tasks.InDir,
            out_dir = _tasks.OutDir,
            processed_dir = _tasks.ProcessedDir,
            relay = new
            {
                enabled = cfg.RelayEnabled,
                configured = IsRelayConfigured(cfg),
            },
        }).ConfigureAwait(false);
    }

    private sealed record PhoneEntry(string Id, string Name, string Source, bool Online, DateTimeOffset? LastSeen);

    /// <summary>
    /// Phones 1С may see in <c>claimed.id</c>/<c>result_by.id</c>: local paired
    /// devices and relay sessions, plus identities left in queue history after a
    /// session was removed. Only id, name, source, online and last_seen are told;
    /// tokens, keys, SAS and addresses never leave the Bridge. <c>online</c> for a
    /// local phone means seen within 2 minutes; for relay — the phone joined the
    /// session and the session is not expired/disabled.
    /// </summary>
    private async Task HandleScanPhonesAsync(HttpListenerContext context)
    {
        var cfg = _config.Current;
        var now = DateTimeOffset.UtcNow;
        var onlineWindow = TimeSpan.FromMinutes(2);
        var relayRuntime = ReadRelayRuntime();

        var history = new Dictionary<string, PhoneActivity>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _tasks.GetPhoneActivity())
            history[item.Id] = item;

        var phones = new List<PhoneEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var device in cfg.PairedDevices)
        {
            var id = (device.Id ?? "").Trim();
            if (id.Length == 0 || !seen.Add(id))
                continue;

            var last = device.LastSeenAt;
            phones.Add(new PhoneEntry(
                id,
                PhoneNameOr(device.Name),
                "local",
                last is { } seenAt && now - seenAt <= onlineWindow,
                last));
        }

        foreach (var session in cfg.RelaySessions)
        {
            var sid = (session.Sid ?? "").Trim();
            if (sid.Length == 0)
                continue;

            var id = "relay:" + sid;
            if (!seen.Add(id))
                continue;

            relayRuntime.TryGetValue(sid, out var runtime);
            var connected = runtime is not null && !string.IsNullOrWhiteSpace(runtime.PhonePublicKey);
            var expired = session.ExpiresAt != default && session.ExpiresAt <= now;

            DateTimeOffset? last = runtime?.LastTransferAt;
            if (last is null && history.TryGetValue(id, out var item))
                last = item.LastSeenAt;

            phones.Add(new PhoneEntry(
                id,
                PhoneNameOr(session.Name),
                "relay",
                cfg.RelayEnabled && connected && !expired,
                last));
        }

        // Revoked/removed phones stay visible with their historical id, so a
        // claimed.id from an old package is still explainable. IP-as-id claims of
        // very old clients are skipped: they are not stable phone identities.
        foreach (var item in history.Values)
        {
            var id = item.Id.Trim();
            if (id.Length == 0 || seen.Contains(id) || IPAddress.TryParse(id, out _))
                continue;
            // Internal placeholders of the queue, not real phones.
            if (string.Equals(id, "result", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "unknown", StringComparison.OrdinalIgnoreCase))
                continue;

            var source = id.StartsWith("relay:", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(id, TaskStore.RelayDevice, StringComparison.OrdinalIgnoreCase)
                ? "relay"
                : "local";

            phones.Add(new PhoneEntry(id, PhoneNameOr(item.Name), source, false, item.LastSeenAt));
        }

        var ordered = phones
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.Source, StringComparer.Ordinal)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new Dictionary<string, object?>
            {
                ["id"] = p.Id,
                ["name"] = p.Name,
                ["source"] = p.Source,
                ["online"] = p.Online,
                ["last_seen"] = p.LastSeen,
            })
            .ToArray();

        await WriteJsonAsync(context, 200, new { ok = true, phones = ordered }).ConfigureAwait(false);
    }

    private static string PhoneNameOr(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "Телефон" : name.Trim();

    /// <summary>
    /// Read-only view of relay-state.json: which session has a joined phone
    /// (<c>phonePublicKey</c>) and when it last moved data. Never writes or repairs
    /// the file — the relay owns it.
    /// </summary>
    private Dictionary<string, RelayRuntimeState> ReadRelayRuntime()
    {
        var result = new Dictionary<string, RelayRuntimeState>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(_config.RelayStatePath))
                return result;

            using var doc = JsonDocument.Parse(File.ReadAllText(_config.RelayStatePath));
            if (!doc.RootElement.TryGetProperty("sessions", out var sessions) ||
                sessions.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var property in sessions.EnumerateObject())
            {
                var sid = (property.Name ?? "").Trim();
                if (sid.Length == 0)
                    continue;
                var state = property.Value.Deserialize<RelayRuntimeState>(JsonDefaults.Config);
                if (state is not null)
                    result[sid] = state;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Diagnostics must never fail because of a half-written state file.
        }

        return result;
    }

    /// <summary>
    /// Relay is usable when there is a valid HTTP(S) address plus any relay
    /// credentials: the relay v1 <c>X-Bridge-Key</c>, the per-device secret (v2) or
    /// at least one stored v2 session with its keys. Sessions and the device secret
    /// are protected by DPAPI at rest; no secret is returned — only the flag.
    /// </summary>
    internal static bool IsRelayConfigured(AppConfig cfg)
    {
        if (!IsValidRelayUrl(cfg.RelayUrl))
            return false;

        if (!string.IsNullOrWhiteSpace(cfg.RelayBridgeKey))
            return true;

        if (!string.IsNullOrWhiteSpace(cfg.RelayDeviceSecret))
            return true;

        var sessions = cfg.RelaySessions;
        if (sessions is null)
            return false;

        foreach (var session in sessions)
        {
            if (session is null)
                continue;
            if (!string.IsNullOrWhiteSpace(session.Token) ||
                !string.IsNullOrWhiteSpace(session.PublicKey) ||
                !string.IsNullOrWhiteSpace(session.PrivateKey))
                return true;
        }

        return false;
    }

    private static bool IsValidRelayUrl(string? value) =>
        Uri.TryCreate((value ?? "").Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        !string.IsNullOrWhiteSpace(uri.Host);

    /// <summary>
    /// Creates a task over HTTP for a remote phone. <c>type=collect</c> (or no type)
    /// writes the meta-only collect JSON; <c>type=task</c> writes the received file
    /// into the internal In, so the file channel and the relay see the same package.
    /// </summary>
    private async Task HandleScanTaskPostAsync(HttpListenerContext context, string ip)
    {
        // A type=task body is JSON: escaping quotes/newlines doubles the size, so
        // the HTTP limit is larger than the decoded content limit (checked below).
        var maxBody = _options.MaxUploadBytes * 2 + 256 * 1024;
        byte[] body;
        try
        {
            body = await MultipartFormParser.ReadBodyAsync(
                context.Request.InputStream,
                context.Request.ContentLength64,
                maxBody).ConfigureAwait(false);
        }
        catch (MultipartLimitException)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = _options.MaxUploadBytes,
                detail = "a task request is too large",
            }).ConfigureAwait(false);
            return;
        }

        if (body.Length == 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "empty_body" }).ConfigureAwait(false);
            return;
        }

        string? type = null;
        string? rawRequestId = null;
        string? rawTitle = null;
        string? rawScenario = null;
        string? rawFileName = null;
        string? rawContent = null;
        string? rawContentType = null;
        var isTask = false;
        try
        {
            using var doc = JsonDocument.Parse(TrimBom(body));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                return;
            }

            if (root.TryGetProperty("type", out var typeElement) &&
                typeElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                if (typeElement.ValueKind != JsonValueKind.String)
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "unsupported_type",
                        detail = "type must be \"collect\" or \"task\"",
                    }).ConfigureAwait(false);
                    return;
                }

                type = typeElement.GetString();
            }

            if (type is not null)
            {
                var trimmedType = type.Trim();
                if (string.Equals(trimmedType, CollectTask.TypeName, StringComparison.OrdinalIgnoreCase))
                {
                    isTask = false;
                }
                else if (string.Equals(trimmedType, TaskKind.Task, StringComparison.OrdinalIgnoreCase))
                {
                    isTask = true;
                }
                else
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "unsupported_type",
                        detail = "type must be \"collect\" or \"task\"",
                    }).ConfigureAwait(false);
                    return;
                }
            }

            if (root.TryGetProperty("request_id", out var idElement) &&
                idElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                rawRequestId = idElement.ValueKind switch
                {
                    JsonValueKind.String => idElement.GetString(),
                    JsonValueKind.Number => idElement.GetRawText(),
                    _ => null,
                };
                if (rawRequestId is null)
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "bad_request_id",
                        detail = "request_id must be a string",
                    }).ConfigureAwait(false);
                    return;
                }
            }

            if (root.TryGetProperty("title", out var titleElement) &&
                titleElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                if (titleElement.ValueKind != JsonValueKind.String)
                {
                    await WriteJsonAsync(context, 400, new
                    {
                        ok = false,
                        error = "bad_json",
                        detail = "title must be a string",
                    }).ConfigureAwait(false);
                    return;
                }

                rawTitle = titleElement.GetString();
            }

            if (isTask)
            {
                if (root.TryGetProperty("scenario", out var scenarioElement) &&
                    scenarioElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    if (scenarioElement.ValueKind != JsonValueKind.String)
                    {
                        await WriteJsonAsync(context, 400, new
                        {
                            ok = false,
                            error = "bad_scenario",
                            detail = "scenario must be a string",
                        }).ConfigureAwait(false);
                        return;
                    }

                    rawScenario = scenarioElement.GetString();
                }

                if (root.TryGetProperty("file_name", out var fileNameElement) &&
                    fileNameElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    if (fileNameElement.ValueKind != JsonValueKind.String)
                    {
                        await WriteJsonAsync(context, 400, new
                        {
                            ok = false,
                            error = "bad_file_name",
                            detail = "file_name must be a string",
                        }).ConfigureAwait(false);
                        return;
                    }

                    rawFileName = fileNameElement.GetString();
                }

                if (root.TryGetProperty("content_type", out var contentTypeElement) &&
                    contentTypeElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    if (contentTypeElement.ValueKind != JsonValueKind.String)
                    {
                        await WriteJsonAsync(context, 400, new
                        {
                            ok = false,
                            error = "bad_content_type",
                            detail = "content_type must be a string",
                        }).ConfigureAwait(false);
                        return;
                    }

                    rawContentType = contentTypeElement.GetString();
                }

                if (root.TryGetProperty("content", out var contentElement) &&
                    contentElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    if (contentElement.ValueKind != JsonValueKind.String)
                    {
                        await WriteJsonAsync(context, 400, new
                        {
                            ok = false,
                            error = "bad_content",
                            detail = "content must be a string",
                        }).ConfigureAwait(false);
                        return;
                    }

                    rawContent = contentElement.GetString();
                }
            }
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
            return;
        }

        if (!isTask && body.Length > CollectTask.MaxBytes)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = CollectTask.MaxBytes,
                detail = "a collect request must be <= 64 KB",
            }).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(rawRequestId))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "request_id_required" }).ConfigureAwait(false);
            return;
        }

        if (!CollectTask.TryNormalizeRequestId(rawRequestId, out var requestId, out var idError) ||
            requestId is null)
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error = "bad_request_id",
                detail = idError,
            }).ConfigureAwait(false);
            return;
        }

        string? title = null;
        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            string? full;
            try
            {
                full = CollectTask.CleanTitle(rawTitle, int.MaxValue);
            }
            catch (ArgumentException)
            {
                // Lone surrogate or another invalid Unicode sequence.
                await WriteJsonAsync(context, 400, new { ok = false, error = "bad_json" }).ConfigureAwait(false);
                return;
            }

            if (full is not null && full.Length > CollectTask.MaxTitle)
            {
                await WriteJsonAsync(context, 400, new
                {
                    ok = false,
                    error = "title_too_long",
                    max_length = CollectTask.MaxTitle,
                }).ConfigureAwait(false);
                return;
            }

            title = full;
        }

        if (isTask)
        {
            await HandleHttpTaskCreateAsync(context, ip, requestId, title,
                rawScenario, rawFileName, rawContent, rawContentType).ConfigureAwait(false);
            return;
        }

        // Duplicate before writing: the answer carries the package 1С should poll.
        var active = _tasks.FindActiveRequest(requestId);
        if (active is not null)
        {
            await WriteJsonAsync(context, 409, RequestActivePayload(requestId, active.Id)).ConfigureAwait(false);
            return;
        }

        string fileName;
        try
        {
            fileName = WriteCollectRequestFile(requestId, title);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"Не удалось создать запрос сбора «{requestId}» в In", ex);
            await WriteJsonAsync(context, 500, new
            {
                ok = false,
                error = "write_failed",
                detail = ex.Message,
            }).ConfigureAwait(false);
            return;
        }

        // The file is complete, so the package is registered at once instead of
        // waiting for the watcher's stable-age window. A duplicate that appeared
        // between the check and the write loses here and removes its own file.
        var registered = _tasks.TryRegisterCollectFile(fileName, requestId, title);
        if (registered is null)
        {
            try { File.Delete(Path.Combine(_tasks.InDir, fileName)); } catch { /* ignore */ }
            var winner = _tasks.FindActiveRequest(requestId);
            if (winner is not null)
            {
                await WriteJsonAsync(context, 409, RequestActivePayload(requestId, winner.Id)).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(context, 500, new
            {
                ok = false,
                error = "write_failed",
                detail = "the collect file was written but not registered",
            }).ConfigureAwait(false);
            return;
        }

        _tasks.Refresh();
        var view = _tasks.GetTasks()
                       .FirstOrDefault(v => string.Equals(v.File, fileName, StringComparison.OrdinalIgnoreCase))
                   ?? _tasks.GetTaskView(registered.Id)
                   ?? registered;

        _ops.Add("scan.task", $"запрос сбора «{requestId}»", ip, true, path: view.File);
        _log.Info($"Запрос сбора «{requestId}» создан по HTTP: {view.File} ({view.Id}).");

        await WriteJsonAsync(context, 201, new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["request_id"] = requestId,
            ["file"] = view.File,
            ["package_id"] = view.Id,
            ["created_at"] = view.CreatedAt,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>type=task</c>: validates scenario/file name/content type/size, writes the
    /// content as a normal task file into In and registers the package at once.
    /// </summary>
    private async Task HandleHttpTaskCreateAsync(
        HttpListenerContext context,
        string ip,
        string requestId,
        string? title,
        string? rawScenario,
        string? rawFileName,
        string? rawContent,
        string? rawContentType)
    {
        if (string.IsNullOrWhiteSpace(rawScenario))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "scenario_required" }).ConfigureAwait(false);
            return;
        }

        if (!TaskScenario.TryNormalize(rawScenario, out var scenario, out var scenarioError) ||
            scenario is null)
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error = "bad_scenario",
                detail = scenarioError,
                allowed = TaskScenario.All,
            }).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(rawFileName))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "file_name_required" }).ConfigureAwait(false);
            return;
        }

        if (!TaskScenario.TryNormalizeFileName(rawFileName, scenario, out var fileName, out var fileNameError) ||
            fileName is null)
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error = "bad_file_name",
                detail = fileNameError,
            }).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(rawContentType))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "content_type_required" }).ConfigureAwait(false);
            return;
        }

        if (!TaskScenario.IsAllowedContentType(fileName, rawContentType))
        {
            await WriteJsonAsync(context, 415, new
            {
                ok = false,
                error = "unsupported_media_type",
                detail = "content_type must be text/csv for .csv or application/json for .json",
            }).ConfigureAwait(false);
            return;
        }

        if (rawContent is null || rawContent.Length == 0)
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error = "content_required",
                detail = rawContent is null ? null : "content must not be empty",
            }).ConfigureAwait(false);
            return;
        }

        if (!TaskScenario.TryEncodeUtf8(rawContent, out var contentBytes, out var encodingError))
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error = "bad_content",
                detail = encodingError,
            }).ConfigureAwait(false);
            return;
        }

        if (contentBytes.Length == 0)
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error = "content_required",
                detail = "content must not be empty",
            }).ConfigureAwait(false);
            return;
        }

        if (contentBytes.LongLength > _options.MaxUploadBytes)
        {
            await WriteJsonAsync(context, 413, new
            {
                ok = false,
                error = "payload_too_large",
                limit_bytes = _options.MaxUploadBytes,
                detail = "task content exceeds the size limit",
            }).ConfigureAwait(false);
            return;
        }

        var ext = Path.GetExtension(fileName);
        if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            if (!TaskScenario.TryValidateJsonContent(rawContent, out var contentError))
            {
                await WriteJsonAsync(context, 400, new
                {
                    ok = false,
                    error = "bad_content",
                    detail = contentError,
                }).ConfigureAwait(false);
                return;
            }
        }
        else if (TaskScenario.LooksLikeCollectCsv(rawContent))
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error = "bad_content",
                detail = "content is a collect request; use type=collect for it",
            }).ConfigureAwait(false);
            return;
        }

        // Duplicate before writing: the answer carries the package 1С should poll.
        var active = _tasks.FindActiveRequest(requestId);
        if (active is not null)
        {
            await WriteJsonAsync(context, 409, RequestActivePayload(requestId, active.Id)).ConfigureAwait(false);
            return;
        }

        string writtenName;
        try
        {
            writtenName = WriteTaskFile(fileName, contentBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"Не удалось записать задание «{requestId}» в In", ex);
            await WriteJsonAsync(context, 500, new
            {
                ok = false,
                error = "write_failed",
                detail = ex.Message,
            }).ConfigureAwait(false);
            return;
        }

        // Register at once instead of waiting for the watcher's stable-age window.
        // A duplicate that appeared between the check and the write loses here and
        // removes its own file.
        var registered = _tasks.TryRegisterHttpTaskFile(writtenName, requestId, title, scenario);
        if (registered is null)
        {
            try { File.Delete(Path.Combine(_tasks.InDir, writtenName)); } catch { /* ignore */ }
            var winner = _tasks.FindActiveRequest(requestId);
            if (winner is not null)
            {
                await WriteJsonAsync(context, 409, RequestActivePayload(requestId, winner.Id)).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(context, 500, new
            {
                ok = false,
                error = "write_failed",
                detail = "the task file was written but not registered",
            }).ConfigureAwait(false);
            return;
        }

        _tasks.Refresh();
        var view = _tasks.GetTasks()
                       .FirstOrDefault(v => string.Equals(v.File, writtenName, StringComparison.OrdinalIgnoreCase))
                   ?? _tasks.GetTaskView(registered.Id)
                   ?? registered;

        _ops.Add("scan.task", $"задание «{requestId}» ({scenario})", ip, true, path: view.File);
        _log.Info($"Задание «{requestId}» ({scenario}) создано по HTTP: {view.File} ({view.Id}).");

        await WriteJsonAsync(context, 201, new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["type"] = TaskKind.Task,
            ["request_id"] = requestId,
            ["scenario"] = scenario,
            ["file"] = view.File,
            ["package_id"] = view.Id,
            ["created_at"] = view.CreatedAt,
        }).ConfigureAwait(false);
    }

    private static Dictionary<string, object?> RequestActivePayload(string requestId, string? packageId) => new()
    {
        ["ok"] = false,
        ["error"] = "request_active",
        ["request_id"] = requestId,
        ["package_id"] = packageId,
    };

    /// <summary>Upper bound for result.content inlined into GET /scan/task (4 MB).</summary>
    internal const int MaxInlineResultBytes = 4 * 1024 * 1024;

    /// <summary>
    /// 1С polls a collect request by its own <c>request_id</c>: pending → claimed →
    /// done → consumed. A missing request is 200 with <c>status:"missing"</c>, so a
    /// poller never has to treat 404 as a failure. Only the request file name, size,
    /// SHA-256 and the CSV text are returned — never user paths or secrets.
    /// </summary>
    private async Task HandleScanTaskGetAsync(HttpListenerContext context, string ip)
    {
        if (!TryReadCollectRequestId(context, out var requestId, out var error, out var detail))
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error,
                detail,
            }).ConfigureAwait(false);
            return;
        }

        var snapshot = _tasks.GetRequest(requestId!);
        Dictionary<string, object?>? result = null;
        if (snapshot.Status == CollectStatus.Done && snapshot.ResultPath is { } resultPath)
        {
            var (content, truncated) = ReadResultContent(resultPath);
            result = new Dictionary<string, object?>
            {
                ["file"] = snapshot.ResultFile,
                ["size"] = snapshot.ResultSize,
                ["sha256"] = snapshot.ResultSha256,
                ["content"] = content,
            };
            if (truncated)
                result["truncated"] = true;
        }

        var payload = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["request_id"] = snapshot.RequestId ?? requestId,
            ["status"] = snapshot.Status,
            ["package_id"] = snapshot.PackageId,
            ["file"] = snapshot.File,
            ["title"] = snapshot.Title,
            ["kind"] = snapshot.Kind,
            ["scenario"] = snapshot.Scenario,
            ["claimed"] = PhoneRefDto(snapshot.Claimed),
            ["result_by"] = PhoneRefDto(snapshot.ResultBy),
            ["result"] = result,
        };

        await WriteJsonAsync(context, 200, payload).ConfigureAwait(false);
    }

    /// <summary>Exactly id/name/at: no token, key or address ever leaves the Bridge.</summary>
    private static Dictionary<string, object?>? PhoneRefDto(PhoneRef? phone) =>
        phone is null
            ? null
            : new Dictionary<string, object?>
            {
                ["id"] = phone.Id,
                ["name"] = phone.Name,
                ["at"] = phone.At,
            };

    /// <summary>
    /// 1С processed the result: remove exactly that <c>result_collect_…</c> file from
    /// Out and mark the package consumed. Repeated delete is idempotent
    /// (<c>already:true</c>); a request with no result yet is 409 <c>not_ready</c>.
    /// The request file in In, Processed and other results are never touched.
    /// </summary>
    private async Task HandleScanTaskDeleteAsync(HttpListenerContext context, string ip)
    {
        if (!TryReadCollectRequestId(context, out var requestId, out var error, out var detail))
        {
            await WriteJsonAsync(context, 400, new
            {
                ok = false,
                error,
                detail,
            }).ConfigureAwait(false);
            return;
        }

        var outcome = _tasks.ConsumeRequest(requestId!);
        switch (outcome.Status)
        {
            case ConsumeStatus.Deleted:
                _ops.Add("scan.task.consume", $"результат задания «{outcome.RequestId ?? requestId}»", ip, true, path: outcome.File);
                await WriteJsonAsync(context, 200, new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["request_id"] = outcome.RequestId ?? requestId,
                    ["deleted"] = true,
                    ["file"] = outcome.File,
                }).ConfigureAwait(false);
                return;

            case ConsumeStatus.Already:
                await WriteJsonAsync(context, 200, new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["request_id"] = outcome.RequestId ?? requestId,
                    ["deleted"] = false,
                    ["already"] = true,
                    ["file"] = outcome.File,
                }).ConfigureAwait(false);
                return;

            case ConsumeStatus.NotReady:
                await WriteJsonAsync(context, 409, new
                {
                    ok = false,
                    error = "not_ready",
                    request_id = outcome.RequestId ?? requestId,
                    status = outcome.PackageStatus,
                }).ConfigureAwait(false);
                return;

            case ConsumeStatus.Failed:
                await WriteJsonAsync(context, 500, new
                {
                    ok = false,
                    error = "delete_failed",
                    request_id = outcome.RequestId ?? requestId,
                    detail = outcome.Detail,
                }).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 404, new
                {
                    ok = false,
                    error = "not_found",
                    request_id = outcome.RequestId ?? requestId,
                }).ConfigureAwait(false);
                return;
        }
    }

    private static bool TryReadCollectRequestId(
        HttpListenerContext context,
        out string? requestId,
        out string? error,
        out string? detail)
    {
        requestId = null;
        error = null;
        detail = null;

        var raw = context.Request.QueryString["request_id"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "request_id_required";
            return false;
        }

        if (!CollectTask.TryNormalizeRequestId(raw, out var id, out var idError) || id is null)
        {
            error = "bad_request_id";
            detail = idError;
            return false;
        }

        requestId = id;
        return true;
    }

    /// <summary>
    /// Reads the result CSV as UTF-8 (BOM dropped when present). Files above
    /// <see cref="MaxInlineResultBytes"/> are not inlined: content stays null and
    /// the answer carries <c>truncated:true</c>.
    /// </summary>
    private static (string? Content, bool Truncated) ReadResultContent(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            if (stream.Length > MaxInlineResultBytes)
                return (null, true);

            var bytes = new byte[(int)stream.Length];
            var read = 0;
            while (read < bytes.Length)
            {
                var chunk = stream.Read(bytes, read, bytes.Length - read);
                if (chunk <= 0)
                    break;
                read += chunk;
            }

            var text = Encoding.UTF8.GetString(bytes, 0, read);
            return (text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, false);
        }
    }

    /// <summary>
    /// Writes <c>collect_&lt;safe_id&gt;_&lt;yyyyMMdd-HHmmss&gt;.json</c> into In:
    /// a hidden temp file, flushed, then renamed — the watcher never sees a half-written
    /// request. A name taken in the same second gets a <c>-2</c>, <c>-3</c>… suffix.
    /// </summary>
    private string WriteCollectRequestFile(string requestId, string? title)
    {
        var inDir = _tasks.InDir;
        Directory.CreateDirectory(inDir);

        var payload = new
        {
            type = CollectTask.TypeName,
            request_id = requestId,
            title,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api);
        var stem = $"collect_{FileNames.SafeStem(requestId, 48)}_{DateTimeOffset.Now:yyyyMMdd-HHmmss}";
        var temp = Path.Combine(inDir, $".tmp-{Guid.NewGuid():N}.json");

        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            for (var i = 1; i <= 1000; i++)
            {
                var name = i == 1 ? stem + ".json" : $"{stem}-{i}.json";
                var final = Path.Combine(inDir, name);
                try
                {
                    File.Move(temp, final);
                    return name;
                }
                catch (IOException) when (File.Exists(final))
                {
                    // Same request id and second: try the next suffix.
                }
            }

            throw new IOException("Не удалось подобрать уникальное имя для запроса сбора.");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Writes an HTTP <c>type=task</c> file into In atomically (hidden temp file,
    /// flushed, then renamed). A name collision gets a <c>-2</c>, <c>-3</c>… suffix
    /// before the extension.
    /// </summary>
    private string WriteTaskFile(string fileName, byte[] content)
    {
        var inDir = _tasks.InDir;
        Directory.CreateDirectory(inDir);

        var ext = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var temp = Path.Combine(inDir, $".tmp-{Guid.NewGuid():N}{ext}");

        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(flushToDisk: true);
            }

            for (var i = 1; i <= 1000; i++)
            {
                var name = i == 1 ? fileName : $"{stem}-{i}{ext}";
                var final = Path.Combine(inDir, name);
                try
                {
                    File.Move(temp, final);
                    return name;
                }
                catch (IOException) when (File.Exists(final))
                {
                    // Same file name: try the next suffix.
                }
            }

            throw new IOException("Не удалось подобрать уникальное имя для файла задания.");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore */ }
        }
    }

    private async Task HandlePairGetAsync(HttpListenerContext context, string ip)
    {
        if (_auth.IsBlocked(ip))
        {
            await WriteJsonAsync(context, 429, new { ok = false, error = "rate_limited", detail = "too many failed attempts" }).ConfigureAwait(false);
            return;
        }

        var ticket = context.Request.QueryString[PairingTicket.QueryKey];
        if (!string.IsNullOrWhiteSpace(ticket))
        {
            var status = _ticket.Inspect(ticket);
            if (status != PairingTicketStatus.Ok)
            {
                await RefuseTicketAsync(context, ip, status).ConfigureAwait(false);
                return;
            }

            if (!WantsJson(context))
            {
                // Opening the link in a browser must not spend the one-time secret:
                // the phone still needs to scan the same QR.
                _ops.Add("pair", "открыта ссылка сопряжения (одноразовый QR)", ip, true);
                await WriteHtmlAsync(context, 200, PairPage(true, "", _config.Current.Port, spent: false)).ConfigureAwait(false);
                return;
            }

            if (!await RedeemTicketAsync(context, ip, ticket).ConfigureAwait(false))
                return;
        }
        else
        {
            // Manual pairing uses the 6-digit code (POST /pair) or a one-time ticket.
            // The QR of old Bridges carried a permanent shared token; that path is gone.
            _ops.Add("pair", "ссылка сопряжения без одноразового QR отклонена", ip, false);
            await WritePairErrorAsync(context, 403, "invalid_link",
                "scan a fresh QR from the Bridge window",
                "Ссылка устарела. Отсканируйте новый QR из окна программы на компьютере.").ConfigureAwait(false);
            return;
        }

        var userAgent = context.Request.UserAgent;
        var deviceName = CleanDeviceName(
            context.Request.QueryString["device"] ??
            (WantsJson(context) ? "Android" : GuessDeviceName(userAgent)));
        var platform = CleanDeviceName(context.Request.QueryString["platform"] ?? GuessPlatform(userAgent), 24);

        if (WantsJson(context))
        {
            await CompletePairingAsync(context, ip, deviceName, platform, fromCode: false).ConfigureAwait(false);
            return;
        }

        // The QR link opened in a browser: an informational page, not a pairing.
        _ops.Add("pair", "открыта ссылка сопряжения", ip, true, deviceName);
        await WriteHtmlAsync(context, 200, PairPage(true, deviceName, _config.Current.Port)).ConfigureAwait(false);
    }

    /// <summary>
    /// Burns the ticket and, on success, lets the caller continue with the normal
    /// pairing. A refusal answers 410 for a used/outdated ticket (the QR is stale,
    /// the phone must rescan) and 403 for a ticket this Bridge never issued.
    /// </summary>
    private async Task<bool> RedeemTicketAsync(HttpListenerContext context, string ip, string ticket)
    {
        var accepted = _ticket.Redeem(ticket, out var status);
        if (accepted)
        {
            _auth.Reset(ip);
            _ops.Add("pair", "одноразовый QR принят", ip, true);
            return true;
        }

        await RefuseTicketAsync(context, ip, status).ConfigureAwait(false);
        return false;
    }

    private async Task RefuseTicketAsync(HttpListenerContext context, string ip, PairingTicketStatus status)
    {
        var (code, error, detail) = status switch
        {
            PairingTicketStatus.Used => (410, "pair_ticket_used",
                "QR уже использован — обновите QR на ПК"),
            PairingTicketStatus.Expired => (410, "pair_ticket_expired",
                "QR устарел — обновите QR на ПК"),
            _ => (403, "invalid_ticket",
                "QR не от этого компьютера — обновите QR на ПК"),
        };

        if (status == PairingTicketStatus.Invalid)
        {
            _auth.RegisterFailure(ip);
            _log.Warn($"Неудачная попытка сопряжения по одноразовому QR с {ip} (тикет не найден).");
        }
        else
        {
            _log.Info($"Одноразовый QR отклонён ({error}, {ip}).");
        }

        _ops.Add("pair", status switch
        {
            PairingTicketStatus.Used => "одноразовый QR уже использован",
            PairingTicketStatus.Expired => "одноразовый QR устарел",
            _ => "неизвестный одноразовый QR",
        }, ip, false);

        await WritePairErrorAsync(context, code, error, detail, detail).ConfigureAwait(false);
    }

    private async Task WritePairErrorAsync(
        HttpListenerContext context,
        int status,
        string error,
        string detail,
        string htmlText)
    {
        // POST /pair is always a machine call (the phone), even without an Accept
        // header: answer JSON. Only a browser GET gets the HTML page.
        var wantsJson = WantsJson(context) ||
                        string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);
        if (wantsJson)
        {
            await WriteJsonAsync(context, status, new { ok = false, error, detail }).ConfigureAwait(false);
            return;
        }

        await WriteHtmlAsync(context, status, PairPage(false, "", 0, problem: htmlText)).ConfigureAwait(false);
    }

    /// <summary>
    /// Issues a phone its own bearer token and stores only the SHA-256 hash.
    /// A caller that already proves its identity with its current token keeps it
    /// (`token_unchanged`), so the app's periodic re-pair does not rotate secrets.
    /// </summary>
    private async Task CompletePairingAsync(
        HttpListenerContext context,
        string ip,
        string deviceName,
        string? platform,
        bool fromCode,
        bool fromTicket = false)
    {
        var presentedId = DeviceTokens.CleanId(context.Request.Headers["X-Device-Id"]);
        var bearer = BearerToken(context);

        var same = _config.Current.PairedDevices.FirstOrDefault(d =>
            d.Id.Length > 0 &&
            presentedId.Length > 0 &&
            string.Equals(d.Id, presentedId, StringComparison.OrdinalIgnoreCase) &&
            DeviceTokens.Verify(d.TokenHash, bearer));

        if (same is not null)
        {
            _config.TouchDevice(same.Id);
            _ops.Add("pair", $"{same.Name} уже сопряжено", ip, true, DeviceTokens.ShortId(same.Id));
            await WriteJsonAsync(context, 200, new
            {
                ok = true,
                paired = false,
                token_unchanged = true,
                device = DeviceDto(same),
                server = ServerDto(),
            }).ConfigureAwait(false);
            return;
        }

        var (device, token) = _config.PairDevice(
            presentedId,
            deviceName,
            ip,
            context.Request.UserAgent,
            platform);

        // A new phone appeared: the QR on screen must not stay the same. The ticket
        // path already rotated itself in Redeem().
        if (!fromTicket)
            RotateTicket();

        _ops.Add("pair",
            $"{device.Name} сопряжено" + (fromCode ? " по коду" : ""),
            ip, true, DeviceTokens.ShortId(device.Id));
        _log.Info($"Сопряжено устройство «{device.Name}» ({ip}, code {DeviceTokens.ShortId(device.Id)}). " +
                  "Выдан отдельный токен.");

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            paired = true,
            token,
            device = DeviceDto(device),
            server = ServerDto(),
        }).ConfigureAwait(false);
    }

    private object DeviceDto(PairedDevice device) => new
    {
        id = device.Id,
        id_short = device.ShortId,
        name = device.Name,
        ip = device.Ip,
        platform = device.Platform,
        paired_at = device.PairedAt,
        last_seen_at = device.LastSeenAt,
    };

    private object ServerDto() => new
    {
        name = BridgeInfo.ProductName,
        version = _options.Version,
        port = _config.Current.Port,
        api = 1,
    };

    private static string? BearerToken(HttpListenerContext context)
    {
        var header = context.Request.Headers["Authorization"];
        if (!string.IsNullOrWhiteSpace(header) &&
            header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return header["Bearer ".Length..].Trim();
        return context.Request.Headers["X-Bridge-Token"];
    }

    private async Task HandlePairPostAsync(HttpListenerContext context, string ip)
    {
        string? ticket = context.Request.QueryString[PairingTicket.QueryKey];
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
                    if (doc.RootElement.TryGetProperty("ticket", out var tk) && tk.ValueKind == JsonValueKind.String)
                        ticket = tk.GetString();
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
            await CompletePairingAsync(context, ip, codeName, codePlatform, fromCode: true).ConfigureAwait(false);
            return;
        }

        // One-time ticket from the QR (`?c=`). Burns on the first success.
        if (!string.IsNullOrWhiteSpace(ticket))
        {
            if (_auth.IsBlocked(ip))
            {
                await WriteJsonAsync(context, 429, new { ok = false, error = "rate_limited", detail = "too many failed attempts" }).ConfigureAwait(false);
                return;
            }

            if (!await RedeemTicketAsync(context, ip, ticket).ConfigureAwait(false))
                return;

            var ticketName = CleanDeviceName(device ?? GuessDeviceName(context.Request.UserAgent));
            var ticketPlatform = CleanDeviceName(platform ?? GuessPlatform(context.Request.UserAgent), 24);
            await CompletePairingAsync(context, ip, ticketName, ticketPlatform, fromCode: false, fromTicket: true).ConfigureAwait(false);
            return;
        }

        // A phone that already has its own token (re-pair after an upgrade). The
        // token must match a paired device; an unknown one is rejected.
        if (_auth.IsBlocked(ip))
        {
            await WriteJsonAsync(context, 429, new { ok = false, error = "rate_limited", detail = "too many failed attempts" }).ConfigureAwait(false);
            return;
        }

        var cfg = _config.Current;
        var token = BearerToken(context);
        var presented = DeviceTokens.CleanId(context.Request.Headers["X-Device-Id"]);
        PairedDevice? tokenDevice = null;
        foreach (var candidate in cfg.PairedDevices)
        {
            if (DeviceTokens.Verify(candidate.TokenHash, token) ||
                DeviceTokens.VerifyPrevious(candidate, token, DateTimeOffset.UtcNow))
                tokenDevice = candidate;
        }

        if (tokenDevice is not null && tokenDevice.Id.Length > 0 && presented.Length > 0 &&
            !string.Equals(tokenDevice.Id, presented, StringComparison.OrdinalIgnoreCase))
        {
            _auth.RegisterFailure(ip);
            _ops.Add("pair", "токен предъявлен с чужим device id", ip, false,
                DeviceTokens.ShortId(presented));
            await WriteJsonAsync(context, 403, new { ok = false, error = "device_mismatch" }).ConfigureAwait(false);
            return;
        }

        if (tokenDevice is null)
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
        await CompletePairingAsync(context, ip, name, plat, fromCode: false).ConfigureAwait(false);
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

    private async Task HandleClaimAsync(HttpListenerContext context, string ip, string id, AuthResult? auth)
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

        // A bound token owns the claim, no matter what body/header name the client
        // sends. A record without an id falls back to the request input.
        device = auth?.DeviceId is { Length: > 0 } bound
            ? bound
            : CleanDeviceName(device ?? ip);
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

            case ClaimStatus.Error:
                _log.Error($"Не удалось сохранить заявку задания {task?.File ?? id}: {outcome.Message}");
                await WriteJsonAsync(context, 500, new { ok = false, error = "state_save_failed", detail = outcome.Message }).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 404, new { ok = false, error = "not_found", task_id = id }).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleAckAsync(HttpListenerContext context, string ip, string id, AuthResult? auth)
    {
        bool? delete = null;
        string? bodyDevice = null;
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
                        if (doc.RootElement.TryGetProperty("delete", out var d) &&
                            d.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            delete = d.GetBoolean();
                        }
                        if (doc.RootElement.TryGetProperty("device", out var dev) &&
                            dev.ValueKind == JsonValueKind.String)
                        {
                            bodyDevice = dev.GetString();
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

        var owner = ResolveClaimOwner(context, ip, auth, bodyDevice);
        var outcome = _tasks.Ack(id, delete, owner);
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

            case AckStatus.NotClaimed:
                _ops.Add("task.ack", outcome.Task?.File ?? id, ip, false, owner);
                await WriteJsonAsync(context, 409, new
                {
                    ok = false,
                    error = "not_claimed",
                    detail = outcome.Message,
                    task_id = id,
                }).ConfigureAwait(false);
                return;

            case AckStatus.NotOwner:
                _ops.Add("task.ack", outcome.Task?.File ?? id, ip, false, owner);
                await WriteJsonAsync(context, 403, new
                {
                    ok = false,
                    error = "not_owner",
                    detail = outcome.Message,
                    task_id = id,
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

    private async Task HandleReleaseAsync(HttpListenerContext context, string ip, string id, AuthResult? auth)
    {
        var owner = ResolveClaimOwner(context, ip, auth, bodyDevice: null);
        var outcome = _tasks.Release(id, owner);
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

            case ReleaseStatus.NotOwner:
                _ops.Add("task.release", task?.File ?? id, ip, false, owner);
                await WriteJsonAsync(context, 403, new
                {
                    ok = false,
                    error = "not_owner",
                    detail = outcome.Message,
                    task_id = id,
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

            case ReleaseStatus.Error:
                _log.Error($"Не удалось освободить задание {task?.File ?? id}: {outcome.Message}");
                await WriteJsonAsync(context, 500, new { ok = false, error = "state_save_failed", detail = outcome.Message }).ConfigureAwait(false);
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

    /// <summary>
    /// Loopback-only admin API for internet-mode phones. It is intentionally not
    /// reachable from the LAN and needs no key: only the PC running the Bridge can
    /// call it, exactly like the local window.
    /// </summary>
    private async Task HandleAdminRelayAsync(HttpListenerContext context, string ip, string method, string path)
    {
        if (_relay is null)
        {
            await WriteJsonAsync(context, 500, new { ok = false, error = "relay_unavailable" }).ConfigureAwait(false);
            return;
        }

        if (path == "/admin/relay/phones")
        {
            if (method == "GET")
            {
                var relayEnabled = _config.Current.RelayEnabled;
                var phones = _relay.Phones
                    .Select(p => AdminPhoneDto(p, p.CodeUsed, relayEnabled))
                    .ToArray();
                await WriteJsonAsync(context, 200, new { ok = true, phones }).ConfigureAwait(false);
                return;
            }

            if (method == "POST")
            {
                await AdminAddRelayPhoneAsync(context, ip).ConfigureAwait(false);
                return;
            }

            await MethodNotAllowedAsync(context, "GET, POST").ConfigureAwait(false);
            return;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is 4 or 5 && segments[0] == "admin" && segments[1] == "relay" &&
            segments[2] == "phones")
        {
            var sid = Uri.UnescapeDataString(segments[3]);
            if (segments.Length == 4)
            {
                if (method != "DELETE")
                {
                    await MethodNotAllowedAsync(context, "DELETE").ConfigureAwait(false);
                    return;
                }

                await AdminDeleteRelayPhoneAsync(context, ip, sid).ConfigureAwait(false);
                return;
            }

            if (segments[4] == "reissue")
            {
                if (method != "POST")
                {
                    await MethodNotAllowedAsync(context, "POST").ConfigureAwait(false);
                    return;
                }

                await AdminReissueRelayPhoneAsync(context, ip, sid).ConfigureAwait(false);
                return;
            }
        }

        await WriteJsonAsync(context, 404, new { ok = false, error = "not_found" }).ConfigureAwait(false);
    }

    private async Task AdminAddRelayPhoneAsync(HttpListenerContext context, string ip)
    {
        var (ok, name, error) = await ReadAdminPhoneBodyAsync(context).ConfigureAwait(false);
        if (!ok)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error, detail = "body must be {\"name\":\"…\"}" }).ConfigureAwait(false);
            return;
        }

        if (_config.Current.RelaySessions.Count >= RelayDefaults.MaxPhones)
        {
            await WriteJsonAsync(context, 409, new
            {
                ok = false,
                error = "phone_limit",
                detail = $"no more than {RelayDefaults.MaxPhones} phones",
            }).ConfigureAwait(false);
            return;
        }

        try
        {
            var phone = await _relay!.AddPhoneAsync(name).ConfigureAwait(false);
            var qr = _relay.BuildQrPayload(phone.Sid);
            if (string.IsNullOrWhiteSpace(qr))
                throw new InvalidOperationException("QR payload is not available for the new session");

            var dto = AdminPhoneBrief(phone, phone.CodeUsed, _config.Current.RelayEnabled);
            dto["qr_base64"] = Convert.ToBase64String(QrPng.Create(qr));
            _ops.Add("relay.admin", $"admin API: добавлен телефон «{phone.Name}»", ip, true);
            await WriteJsonAsync(context, 200, new { ok = true, phone = dto }).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await WriteJsonAsync(context, 409, new
            {
                ok = false,
                error = "phone_limit",
                detail = ex.Message,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Admin API: не удалось добавить телефон", ex);
            await WriteJsonAsync(context, 500, new { ok = false, error = "relay_error" }).ConfigureAwait(false);
        }
    }

    private async Task AdminDeleteRelayPhoneAsync(HttpListenerContext context, string ip, string sid)
    {
        try
        {
            if (!await _relay!.RemoveSessionAsync(sid).ConfigureAwait(false))
            {
                await WriteJsonAsync(context, 404, new { ok = false, error = "not_found" }).ConfigureAwait(false);
                return;
            }

            _ops.Add("relay.admin", $"admin API: телефон {ShortSid(sid)} удалён", ip, true);
            await WriteJsonAsync(context, 200, new { ok = true }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Admin API: не удалось удалить телефон", ex);
            await WriteJsonAsync(context, 500, new { ok = false, error = "relay_error" }).ConfigureAwait(false);
        }
    }

    private async Task AdminReissueRelayPhoneAsync(HttpListenerContext context, string ip, string sid)
    {
        var existing = _relay!.Phones.FirstOrDefault(p =>
            string.Equals(p.Sid, sid, StringComparison.Ordinal));
        if (existing is null)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "not_found" }).ConfigureAwait(false);
            return;
        }

        var disconnected = existing.Status.State == RelayState.Connected;
        try
        {
            var renewed = await _relay.RegenerateSessionAsync(sid).ConfigureAwait(false);
            var qr = _relay.BuildQrPayload(renewed.Sid);
            if (string.IsNullOrWhiteSpace(qr))
                throw new InvalidOperationException("QR payload is not available for the new session");

            var dto = AdminPhoneBrief(renewed, renewed.CodeUsed, _config.Current.RelayEnabled);
            dto["qr_base64"] = Convert.ToBase64String(QrPng.Create(qr));
            dto["disconnected"] = disconnected;
            _ops.Add("relay.admin",
                $"admin API: код телефона «{renewed.Name}» перевыпущен" +
                (disconnected ? " (телефон был на связи)" : ""), ip, true);
            await WriteJsonAsync(context, 200, new { ok = true, phone = dto }).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "not_found" }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Admin API: не удалось перевыпустить код", ex);
            await WriteJsonAsync(context, 500, new { ok = false, error = "relay_error" }).ConfigureAwait(false);
        }
    }

    private static async Task<(bool Ok, string? Name, string Error)> ReadAdminPhoneBodyAsync(
        HttpListenerContext context)
    {
        if (context.Request.ContentLength64 <= 0)
            return (true, null, "");

        var body = await MultipartFormParser.ReadBodyAsync(
            context.Request.InputStream,
            context.Request.ContentLength64,
            8 * 1024).ConfigureAwait(false);
        body = TrimBom(body);
        if (body.Length == 0)
            return (true, null, "");

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, null, "bad_body");

            if (!doc.RootElement.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return (true, null, "");

            if (nameElement.ValueKind != JsonValueKind.String)
                return (false, null, "bad_body");

            var name = (nameElement.GetString() ?? "").Trim();
            return (true, name.Length == 0 ? null : name, "");
        }
        catch (JsonException)
        {
            return (false, null, "bad_json");
        }
    }

    private static Dictionary<string, object?> AdminPhoneBrief(
        RelayPhone phone, bool codeUsed, bool relayEnabled)
    {
        var status = phone.Status;
        return new Dictionary<string, object?>
        {
            ["sid"] = phone.Sid,
            ["name"] = phone.Name,
            ["code"] = codeUsed ? "" : FormatRelayCode(status.ShortCode),
            ["code_used"] = codeUsed,
            ["status"] = RelayStatusCode(status.State, relayEnabled),
            ["sas"] = string.IsNullOrWhiteSpace(status.Sas) ? null : status.Sas,
            ["expires_at"] = phone.ExpiresAt,
        };
    }

    private static Dictionary<string, object?> AdminPhoneDto(
        RelayPhone phone, bool codeUsed, bool relayEnabled)
    {
        var status = phone.Status;
        var dto = AdminPhoneBrief(phone, codeUsed, relayEnabled);
        dto["last_transfer_at"] = status.LastTransferAt;
        dto["last_transfer_name"] = status.LastTransferName;
        dto["last_transfer_direction"] = status.LastTransferDirection;
        dto["queued"] = status.Queued;
        dto["paused"] = status.Paused;
        dto["traffic"] = new
        {
            total_requests = phone.Traffic.TotalRequests,
            total_bytes = phone.Traffic.TotalBytes,
            hour_requests = phone.Traffic.HourRequests,
            hour_bytes = phone.Traffic.HourBytes,
            minute_requests = phone.Traffic.MinuteRequests,
            minute_bytes = phone.Traffic.MinuteBytes,
        };
        return dto;
    }

    private static string RelayStatusCode(RelayState state, bool relayEnabled)
    {
        if (!relayEnabled)
            return "disabled";

        return state switch
        {
            RelayState.Connected => "connected",
            RelayState.WaitingPhone => "waiting",
            RelayState.Starting => "starting",
            RelayState.Error => "error",
            RelayState.Expired => "expired",
            _ => "disabled",
        };
    }

    private static string FormatRelayCode(string? value)
    {
        var code = (value ?? "").Trim().ToUpperInvariant().Replace("-", "").Replace(" ", "");
        return code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;
    }

    private static string ShortSid(string sid) =>
        sid.Length <= 8 ? sid : sid[..8] + "…";

    private async Task HandleDevicesAsync(HttpListenerContext context)
    {
        var cfg = _config.Current;
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            count = cfg.PairedDevices.Count,
            devices = cfg.PairedDevices.Select(DeviceDto).ToArray(),
        }).ConfigureAwait(false);
    }

    private async Task HandleRevokeDeviceAsync(HttpListenerContext context, string ip, string deviceId)
    {
        var id = DeviceTokens.CleanId(deviceId);
        var revoked = _config.Current.PairedDevices.FirstOrDefault(d =>
            string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        var removed = _config.RevokeDevice(id);
        _ops.Add("device.revoke", $"отзыв устройства {DeviceTokens.ShortId(id)}", ip, removed,
            DeviceTokens.ShortId(id));
        if (!removed)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "not_found" }).ConfigureAwait(false);
            return;
        }

        // Do not leave the queue hanging for the 10-minute claim TTL: the revoked
        // phone will never ack these packages.
        var released = _tasks.ReleaseClaimsByDevice(id, revoked?.Name);
        if (released > 0)
            _log.Info($"Отозвано устройство {DeviceTokens.ShortId(id)}: освобождено заданий — {released}.");

        _log.Info($"Устройство {DeviceTokens.ShortId(id)} отозвано: его токен больше не принимается.");
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            revoked = true,
            device_id = id,
            released_tasks = released,
        }).ConfigureAwait(false);
    }

    private async Task HandleRevokeAllAsync(HttpListenerContext context, string ip)
    {
        var count = _config.Current.PairedDevices.Count;
        var released = _tasks.ReleaseAllClaims();
        _config.RevokeAllDevices();
        // A photo of the QR must not survive «Отозвать все».
        try { _ticket.Revoke(); } catch { /* UI subscriber */ }
        _ops.Add("device.revoke", $"отозваны все устройства ({count})", ip, true);
        _log.Info($"Отозваны все устройства ({count}); освобождено заданий — {released}; перевыпущен QR.");
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            revoked = count,
            released_tasks = released,
            ticket_rotated = true,
        }).ConfigureAwait(false);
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
                id = d.Id,
                id_short = d.ShortId,
                name = d.Name,
                ip = d.Ip,
                platform = d.Platform,
                paired_at = d.PairedAt,
                last_seen_at = d.LastSeenAt,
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

    private async Task<AuthResult?> AuthorizeAsync(HttpListenerContext context, string ip)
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
            return null;
        }

        var header = context.Request.Headers["Authorization"];
        string? token = null;
        if (!string.IsNullOrWhiteSpace(header) && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = header["Bearer ".Length..].Trim();

        if (string.IsNullOrEmpty(token))
            token = context.Request.Headers["X-Bridge-Token"];

        var cfg = _config.Current;
        var presentedId = DeviceTokens.CleanId(context.Request.Headers["X-Device-Id"]);

        // Per-device token: constant-time comparison of the SHA-256 hashes. No early
        // exit, so the number of paired devices does not leak through timing.
        var now = DateTimeOffset.UtcNow;
        PairedDevice? matched = null;
        foreach (var device in cfg.PairedDevices)
        {
            var current = DeviceTokens.Verify(device.TokenHash, token);
            var previous = DeviceTokens.VerifyPrevious(device, token, now);
            if (current || previous)
                matched = device;
        }

        if (matched is not null)
        {
            if (matched.Id.Length > 0 && presentedId.Length > 0 &&
                !string.Equals(matched.Id, presentedId, StringComparison.OrdinalIgnoreCase))
            {
                _auth.RegisterFailure(ip);
                _ops.Add("auth", "токен предъявлен с чужим device id", ip, false,
                    DeviceTokens.ShortId(presentedId));
                _log.Warn($"Токен устройства {DeviceTokens.ShortId(matched.Id)} предъявлен с code " +
                          $"{DeviceTokens.ShortId(presentedId)}; запрос отклонён ({ip}).");
                await WriteJsonAsync(context, 403, new
                {
                    ok = false,
                    error = "device_mismatch",
                    detail = "token is bound to another device",
                }).ConfigureAwait(false);
                return null;
            }

            _config.TouchDevice(matched.Id);
            _auth.Reset(ip);
            return new AuthResult(matched.Id.Length > 0 ? matched.Id : presentedId);
        }

        _auth.RegisterFailure(ip);
        _ops.Add("auth", "неверный или отсутствующий токен", ip, false);
        _log.Warn($"Запрос без корректного токена отклонён ({ip}).");
        context.Response.Headers["WWW-Authenticate"] = "Bearer realm=\"ZnakScan Bridge\"";
        await WriteJsonAsync(context, 401, new { ok = false, error = "unauthorized" }).ConfigureAwait(false);
        return null;
    }

    /// <summary>Identity proven by the request's per-device bearer token.</summary>
    private sealed record AuthResult(string? DeviceId);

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
        kind = v.Kind,
        request_id = v.RequestId,
        title = v.Title,
        scenario = v.Scenario,
        consumed = v.Consumed,
        consumed_at = v.ConsumedAt,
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

    /// <summary>
    /// Claim owner for ack/release. A token-bound device id wins (the token proved
    /// it); otherwise the same header/body/address order as
    /// <see cref="HandleClaimAsync"/> is used, so only the real claimer matches.
    /// </summary>
    private static string ResolveClaimOwner(
        HttpListenerContext context,
        string ip,
        AuthResult? auth,
        string? bodyDevice)
    {
        if (auth?.DeviceId is { Length: > 0 } bound)
            return bound;

        var header = context.Request.Headers["X-Device-Id"];
        if (!string.IsNullOrWhiteSpace(bodyDevice))
            return CleanDeviceName(bodyDevice);
        if (!string.IsNullOrWhiteSpace(header))
            return CleanDeviceName(header);
        return CleanDeviceName(ip);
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
        <title>{{BridgeInfo.UiProductName}}</title>
        <style>
          body{font-family:Segoe UI,Arial,sans-serif;margin:0;background:#0f172a;color:#e2e8f0;
               display:flex;min-height:100vh;align-items:center;justify-content:center}
          .card{background:#1e293b;border:1px solid #334155;border-radius:16px;padding:32px;max-width:560px}
          h1{margin:0 0 8px;font-size:22px} p{color:#94a3b8;line-height:1.5} code{background:#0f172a;padding:2px 6px;border-radius:6px}
          .ok{color:#4ade80;font-weight:600}
        </style></head>
        <body><div class="card">
          <div class="ok">● {{BridgeInfo.UiProductName}} работает</div>
          <h1>Локальный мост для заданий</h1>
          <p>Версия {{_options.Version}}. Порт {{_config.Current.Port}}.</p>
          <p>Сопряжение выполняется по QR-коду из окна программы на компьютере.
             API защищено токеном: <code>Authorization: Bearer …</code>.</p>
          <p>Этот сервер не выходит в интернет и принимает только локальные адреса.</p>
        </div></body></html>
        """;

    private string PairPage(bool success, string device, int port, string? problem = null, bool spent = true)
    {
        var title = success
            ? (spent ? "Устройство сопряжено" : "QR-код действует")
            : "Ссылка недействительна";
        var body = success
            ? (spent
                ? $"<p>Ссылка сопряжения действительна для <b>{WebUtility.HtmlEncode(device)}</b>.</p>"
                : "<p>Это одноразовая ссылка сопряжения. Откройте приложение ZnakScan на телефоне, " +
                  "нажмите «Связь с ПК» → «Сканировать QR» и отсканируйте QR-код из окна на компьютере. " +
                  "Ссылка срабатывает один раз.</p>")
            : "<p>" + WebUtility.HtmlEncode(problem ??
                "Обновите QR-код в окне «" + BridgeInfo.UiProductName +
                "» на компьютере и отсканируйте его заново.") + "</p>";

        var extra = success
            ? "<p>Каждому телефону выдаётся отдельный токен, отозвать его можно в списке устройств на ПК. " +
              "QR-код живёт 5 минут и меняется после каждого сопряжения.</p>" +
              $"<p class=\"hint\">Сервер: http://{WebUtility.HtmlEncode(LanAddresses.PrimaryHost())}:{port}</p>"
            : "<p class=\"hint\">Если QR на экране ПК обновился, старые ссылки больше не работают.</p>";

        return $$"""
            <!doctype html>
            <html lang="ru"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>{{title}} · {{BridgeInfo.UiProductName}}</title>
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
              <p class="hint">{{BridgeInfo.UiProductName}} {{_options.Version}} · подключение только по локальной сети</p>
            </div></body></html>
            """;
    }

    /// <summary>
    /// Локальная страница сопряжения для режима службы. Окна у службы нет, поэтому
    /// QR-код и кнопки «Добавить/Перевыпустить/Удалить» отдаёт HTTP, но только на
    /// 127.0.0.1 и только по токену: иначе любая открытая в браузере страница могла
    /// бы POST-ом создать телефон и получить доступ к сессии.
    /// </summary>
    private async Task HandlePairingPageAsync(HttpListenerContext context, string ip, string method)
    {
        var expected = _options.PairingPageToken;
        if (string.IsNullOrEmpty(expected))
        {
            await WritePairingHtmlAsync(context, 404, PairingNoticeHtml(
                "Страница сопряжения",
                "Доступна только в режиме службы Windows. В обычном режиме QR-код " +
                "показывает окно «Модуль связи с телефоном».")).ConfigureAwait(false);
            return;
        }

        Dictionary<string, string>? form = null;
        if (method == "POST")
            form = await ReadUrlEncodedFormAsync(context).ConfigureAwait(false);

        var presented = method == "POST"
            ? form?.GetValueOrDefault("t")
            : context.Request.QueryString["t"];

        if (!TokenGenerator.FixedTimeEquals(expected, presented))
        {
            await WritePairingHtmlAsync(context, 403, PairingNoticeHtml(
                "Нет доступа",
                "Откройте ссылку из файла pairing-url.txt в папке данных Моста: " +
                "в ней есть токен этой страницы.")).ConfigureAwait(false);
            return;
        }

        if (method == "POST")
        {
            if (await RunPairingActionAsync(form!, ip).ConfigureAwait(false))
            {
                context.Response.StatusCode = 303;
                context.Response.RedirectLocation = "/pairing?t=" + Uri.EscapeDataString(expected);
                context.Response.ContentLength64 = 0;
                return;
            }

            // Действие не выполнилось (лимит, сессия уже удалена): показываем
            // страницу заново, без редиректа, чтобы ошибка не терялась.
        }

        await WritePairingHtmlAsync(context, 200, PairingPageHtml(expected)).ConfigureAwait(false);
    }

    private async Task<bool> RunPairingActionAsync(Dictionary<string, string> form, string ip)
    {
        var relay = _relay;
        if (relay is null)
            return false;

        var action = form.GetValueOrDefault("action") ?? "";
        var sid = form.GetValueOrDefault("sid") ?? "";
        try
        {
            switch (action)
            {
                case "add":
                {
                    if (_config.Current.RelaySessions.Count >= RelayDefaults.MaxPhones)
                        return false;

                    var name = (form.GetValueOrDefault("name") ?? "").Trim();
                    if (name.Length == 0)
                        name = "Телефон";
                    if (name.Length > 40)
                        name = name[..40];

                    var phone = await relay.AddPhoneAsync(name).ConfigureAwait(false);
                    _ops.Add("relay.admin", $"страница сопряжения: добавлен телефон «{name}»", ip, true);
                    _log.Info($"Сопряжение: добавлен телефон «{name}» ({ShortSid(phone.Sid)}).");
                    return true;
                }

                case "reissue":
                {
                    if (!_config.Current.RelaySessions.Any(s => string.Equals(s.Sid, sid, StringComparison.Ordinal)))
                        return false;

                    await relay.RegenerateSessionAsync(sid).ConfigureAwait(false);
                    _ops.Add("relay.admin", $"страница сопряжения: код перевыпущен ({ShortSid(sid)})", ip, true);
                    _log.Info($"Сопряжение: код сессии {ShortSid(sid)} перевыпущен.");
                    return true;
                }

                case "delete":
                {
                    if (!await relay.RemoveSessionAsync(sid).ConfigureAwait(false))
                        return false;

                    _ops.Add("relay.admin", $"страница сопряжения: телефон удалён ({ShortSid(sid)})", ip, true);
                    _log.Info($"Сопряжение: сессия {ShortSid(sid)} удалена.");
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"Сопряжение: действие «{action}» не выполнено — {ex.Message}");
        }

        return false;
    }

    private static async Task<Dictionary<string, string>> ReadUrlEncodedFormAsync(HttpListenerContext context)
    {
        var body = await MultipartFormParser.ReadBodyAsync(
            context.Request.InputStream,
            context.Request.ContentLength64,
            8 * 1024).ConfigureAwait(false);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Encoding.UTF8.GetString(body).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            var key = index < 0 ? pair : pair[..index];
            var value = index < 0 ? "" : pair[(index + 1)..];
            var decodedKey = WebUtility.UrlDecode(key);
            if (!string.IsNullOrEmpty(decodedKey))
                result[decodedKey] = WebUtility.UrlDecode(value);
        }

        return result;
    }

    private string PairingPageHtml(string token)
    {
        var relay = _relay;
        var cfg = _config.Current;
        var phones = relay?.Phones ?? Array.Empty<RelayPhone>();
        var escapedToken = WebUtility.HtmlEncode(token);

        var sb = new StringBuilder(4096);
        sb.Append("<!doctype html><html lang=\"ru\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<title>Сопряжение телефона — ")
          .Append(WebUtility.HtmlEncode(BridgeInfo.UiProductName))
          .Append("</title><style>")
          .Append("body{font-family:Segoe UI,Arial,sans-serif;margin:0;background:#0f172a;color:#e2e8f0;padding:24px;box-sizing:border-box}")
          .Append("h1{font-size:22px;margin:0 0 6px}p{color:#94a3b8;line-height:1.5;margin:6px 0}")
          .Append(".wrap{max-width:960px;margin:0 auto}.grid{display:flex;flex-wrap:wrap;gap:16px;margin-top:18px}")
          .Append(".card{background:#1e293b;border:1px solid #334155;border-radius:16px;padding:16px;width:300px}")
          .Append(".qr{background:#fff;border-radius:12px;padding:8px;display:flex;justify-content:center}")
          .Append(".qr img{width:240px;height:240px;image-rendering:pixelated}")
          .Append(".name{font-weight:600;margin:10px 0 2px}.meta{font-size:12px;color:#64748b;word-break:break-all}")
          .Append(".badge{display:inline-block;font-size:12px;padding:2px 8px;border-radius:999px;background:#0f172a;border:1px solid #334155}")
          .Append(".ok{color:#4ade80}.wait{color:#fbbf24}.bad{color:#f87171}")
          .Append("form{display:inline-block;margin:10px 6px 0 0}")
          .Append("button{font:inherit;cursor:pointer;border-radius:8px;border:1px solid #475569;background:#0f172a;color:#e2e8f0;padding:7px 12px}")
          .Append("button.primary{background:#2563eb;border-color:#2563eb}button.danger{border-color:#7f1d1d;color:#fca5a5}")
          .Append("input[type=text]{font:inherit;background:#0f172a;border:1px solid #475569;border-radius:8px;color:#e2e8f0;padding:7px 10px;width:220px}")
          .Append(".hint{font-size:12px;color:#64748b;margin-top:16px}")
          .Append("</style></head><body><div class=\"wrap\">")
          .Append("<h1>Сопряжение телефона</h1>")
          .Append("<p>Откройте на телефоне ZnakScan → «Связь с ПК» → «Через интернет» и отсканируйте QR. ")
          .Append("Эта страница доступна только с этого компьютера (127.0.0.1).</p>")
          .Append("<p class=\"meta\">Интернет-режим: ")
          .Append(cfg.RelayEnabled ? "<span class=\"ok\">включён</span>" : "выключен (включится при добавлении телефона)")
          .Append(" · relay: ").Append(WebUtility.HtmlEncode(cfg.RelayUrl))
          .Append(" · телефонов: ").Append(phones.Count.ToString(CultureInfo.InvariantCulture))
          .Append("</p>");

        sb.Append("<form method=\"post\" action=\"/pairing\">")
          .Append("<input type=\"hidden\" name=\"t\" value=\"").Append(escapedToken).Append("\">")
          .Append("<input type=\"hidden\" name=\"action\" value=\"add\">")
          .Append("<input type=\"text\" name=\"name\" maxlength=\"40\" placeholder=\"Имя телефона (необязательно)\"> ")
          .Append("<button class=\"primary\" type=\"submit\">Добавить телефон</button>")
          .Append("</form>");

        if (relay is null)
        {
            sb.Append("<p class=\"bad\">Служба relay недоступна.</p>");
        }
        else if (phones.Count == 0)
        {
            sb.Append("<p>Пока нет ни одного телефона. Нажмите «Добавить телефон» — появится QR-код.</p>");
        }
        else
        {
            sb.Append("<div class=\"grid\">");
            foreach (var phone in phones)
            {
                var qr = BuildQrDataUri(phone.Sid);
                var stateClass = phone.Status.State switch
                {
                    RelayState.Connected => "ok",
                    RelayState.Error or RelayState.Expired => "bad",
                    _ => "wait",
                };

                sb.Append("<div class=\"card\">");
                if (qr is null)
                    sb.Append("<div class=\"qr\" style=\"color:#334155;height:240px;align-items:center\">Нет QR — перевыпустите код</div>");
                else
                    sb.Append("<div class=\"qr\"><img alt=\"QR\" src=\"").Append(qr).Append("\"></div>");

                sb.Append("<div class=\"name\">").Append(WebUtility.HtmlEncode(phone.Name)).Append("</div>");
                sb.Append("<div class=\"meta\">").Append(WebUtility.HtmlEncode(ShortSid(phone.Sid)))
                  .Append(" · ").Append(WebUtility.HtmlEncode(phone.Status.Detail)).Append("</div>");
                sb.Append("<div class=\"meta\"><span class=\"badge ").Append(stateClass).Append("\">")
                  .Append(WebUtility.HtmlEncode(PairingStateText(phone))).Append("</span></div>");
                sb.Append("<div class=\"meta\">до ").Append(WebUtility.HtmlEncode(phone.ExpiresAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture))).Append("</div>");

                sb.Append("<form method=\"post\" action=\"/pairing\">")
                  .Append("<input type=\"hidden\" name=\"t\" value=\"").Append(escapedToken).Append("\">")
                  .Append("<input type=\"hidden\" name=\"action\" value=\"reissue\">")
                  .Append("<input type=\"hidden\" name=\"sid\" value=\"").Append(WebUtility.HtmlEncode(phone.Sid)).Append("\">")
                  .Append("<button type=\"submit\">Новый код</button></form>");

                sb.Append("<form method=\"post\" action=\"/pairing\">")
                  .Append("<input type=\"hidden\" name=\"t\" value=\"").Append(escapedToken).Append("\">")
                  .Append("<input type=\"hidden\" name=\"action\" value=\"delete\">")
                  .Append("<input type=\"hidden\" name=\"sid\" value=\"").Append(WebUtility.HtmlEncode(phone.Sid)).Append("\">")
                  .Append("<button class=\"danger\" type=\"submit\">Удалить</button></form>");

                sb.Append("</div>");
            }
            sb.Append("</div>");
        }

        sb.Append("<p class=\"hint\">Ссылка на эту страницу с токеном: ")
          .Append(WebUtility.HtmlEncode($"http://127.0.0.1:{cfg.Port}/pairing?t={token}"))
          .Append(" · файл pairing-url.txt в папке данных</p>")
          .Append("<p class=\"hint\">").Append(WebUtility.HtmlEncode(BridgeInfo.UiProductName))
          .Append(' ').Append(WebUtility.HtmlEncode(_options.Version))
          .Append(" · обновляется при каждом запросе</p>")
          .Append("</div></body></html>");

        return sb.ToString();
    }

    private string? BuildQrDataUri(string sid)
    {
        try
        {
            var payload = _relay?.BuildQrPayload(sid);
            if (string.IsNullOrWhiteSpace(payload))
                return null;
            return "data:image/png;base64," + Convert.ToBase64String(QrPng.Create(payload));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"Сопряжение: не удалось нарисовать QR ({ShortSid(sid)}) — {ex.Message}");
            return null;
        }
    }

    private static string PairingStateText(RelayPhone phone) => phone.Status.State switch
    {
        RelayState.Connected => "на связи",
        RelayState.WaitingPhone when phone.CodeUsed => "ждёт подключения",
        RelayState.WaitingPhone => "ждёт сканирования QR",
        RelayState.Starting => "запускается",
        RelayState.Error => "ошибка",
        RelayState.Expired => "срок истёк",
        _ => "выключен",
    };

    private static string PairingNoticeHtml(string title, string text) => $$"""
        <!doctype html>
        <html lang="ru"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{title}}</title>
        <style>
          body{font-family:Segoe UI,Arial,sans-serif;margin:0;background:#0f172a;color:#e2e8f0;
               display:flex;min-height:100vh;align-items:center;justify-content:center;padding:16px;box-sizing:border-box}
          .card{background:#1e293b;border:1px solid #334155;border-radius:16px;padding:28px;max-width:520px}
          h1{font-size:20px;margin:0 0 10px} p{color:#94a3b8;line-height:1.5}
        </style></head>
        <body><div class="card"><h1>{{title}}</h1><p>{{text}}</p></div></body></html>
        """;

    private static async Task WritePairingHtmlAsync(HttpListenerContext context, int status, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; img-src data:; form-action 'self'";
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { /* UI subscriber */ }
    }

    /// <summary>New one-time QR secret: the window redraws and the previous QR dies.</summary>
    private void RotateTicket()
    {
        try { _ticket.Rotate(); } catch { /* UI subscriber must not break pairing */ }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        if (_ownsPairingCode)
            _pairingCode.Dispose();
        if (_ownsTicket)
            _ticket.Dispose();
    }
}
