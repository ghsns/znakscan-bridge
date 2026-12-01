using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// Loads/saves %APPDATA%\ZnakScanBridge\config.json (or an explicit path used by tests/CLI).
/// All mutations are serialized and persisted atomically (temp file + move).
/// </summary>
public sealed class ConfigStore
{
    private readonly object _gate = new();
    private readonly List<string> _warnings = new();
    private readonly string? _defaultRoot;
    private AppConfig _config = new();
    private bool _loaded;

    public ConfigStore(string? configPath = null, string? defaultRoot = null)
    {
        _defaultRoot = string.IsNullOrWhiteSpace(defaultRoot) ? null : Path.GetFullPath(defaultRoot);
        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZnakScanBridge", "config.json")
            : Path.GetFullPath(configPath);
        BaseDir = Path.GetDirectoryName(ConfigPath) ?? Environment.CurrentDirectory;
        LogDir = Path.Combine(BaseDir, "logs");
        StatePath = Path.Combine(BaseDir, "state.json");
        RelayStatePath = Path.Combine(BaseDir, "relay-state.json");
    }

    public string ConfigPath { get; }
    public string BaseDir { get; }
    public string LogDir { get; }
    public string StatePath { get; }
    public string RelayStatePath { get; }
    public bool CreatedNew { get; private set; }
    public IReadOnlyList<string> Warnings { get { lock (_gate) return _warnings.ToArray(); } }
    public AppConfig Current { get { lock (_gate) return _config.Clone(); } }

    public event Action<AppConfig>? Changed;

    public AppConfig Load()
    {
        lock (_gate)
        {
            if (_loaded)
                return _config.Clone();

            Directory.CreateDirectory(BaseDir);
            _warnings.Clear();

            var config = AppConfig.CreateDefault(_defaultRoot);
            var created = true;

            if (File.Exists(ConfigPath))
            {
                try
                {
                    var json = File.ReadAllText(ConfigPath);
                    var loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonDefaults.Config);
                    if (loaded is not null)
                    {
                        config = loaded;
                        created = false;
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    var backup = Path.Combine(
                        BaseDir,
                        $"config.bad-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                    TryMove(ConfigPath, backup);
                    _warnings.Add($"Файл настроек повреждён ({ex.Message}). Создан новый; старый сохранён как {Path.GetFileName(backup)}.");
                }
            }

            UnprotectSecrets(config);
            Normalize(config);
            _config = config;
            _loaded = true;
            CreatedNew = created;

            try
            {
                SaveLocked();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _warnings.Add($"Не удалось сохранить настройки: {ex.Message}");
            }

            return _config.Clone();
        }
    }

    public AppConfig Update(Action<AppConfig> mutate)
    {
        AppConfig snapshot;
        lock (_gate)
        {
            EnsureLoadedLocked();
            var config = _config.Clone();
            mutate(config);
            Normalize(config);
            _config = config;
            snapshot = config.Clone();
            try
            {
                SaveLocked();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _warnings.Add($"Не удалось сохранить настройки: {ex.Message}");
            }
        }

        Changed?.Invoke(snapshot);
        return snapshot;
    }

    public string RegenerateToken()
    {
        var token = TokenGenerator.Create();
        Update(c =>
        {
            c.Token = token;
            c.PairedDevices.Clear();
        });
        return token;
    }

    /// <summary>
    /// Invalidates every pairing at once: the local token and paired devices, plus
    /// the stored internet session (the caller recreates it when relay is enabled).
    /// </summary>
    public string ResetPairing()
    {
        var token = TokenGenerator.Create();
        Update(c =>
        {
            c.Token = token;
            c.PairedDevices.Clear();
            c.RelaySession = null;
        });
        return token;
    }

    public void AddPair(string name, string ip, string? userAgent, string? platform)
    {
        Update(c =>
        {
            c.PairedDevices.RemoveAll(d =>
                string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.Ip, ip, StringComparison.OrdinalIgnoreCase));

            c.PairedDevices.Add(new PairedDevice
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Устройство" : name.Trim(),
                Ip = ip,
                PairedAt = DateTimeOffset.UtcNow,
                UserAgent = userAgent,
                Platform = platform,
            });

            if (c.PairedDevices.Count > 20)
                c.PairedDevices = c.PairedDevices.OrderByDescending(d => d.PairedAt).Take(20).ToList();
        });
    }

    private void EnsureLoadedLocked()
    {
        if (!_loaded)
            throw new InvalidOperationException("ConfigStore.Load() must be called first.");
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(BaseDir);
        // Secrets are encrypted on disk (DPAPI CurrentUser) but stay plain in memory.
        var stored = _config.Clone();
        ProtectSecrets(stored);
        var json = JsonSerializer.Serialize(stored, JsonDefaults.Config);
        var tmp = ConfigPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, json);
        File.Move(tmp, ConfigPath, overwrite: true);
    }

    private static void ProtectSecrets(AppConfig c)
    {
        c.Token = SecretProtector.Protect(c.Token);
        c.RelayDeviceSecret = SecretProtector.Protect(c.RelayDeviceSecret);
        if (c.RelaySession is { } session)
        {
            session.Token = SecretProtector.Protect(session.Token);
            session.PrivateKey = SecretProtector.Protect(session.PrivateKey);
        }
    }

    /// <summary>
    /// Decrypts DPAPI values. Plain legacy values pass through, so an old config is
    /// read as is and encrypted on the next save. A secret from another machine or
    /// user cannot be decrypted: it is cleared with a clear warning and regenerated.
    /// </summary>
    private void UnprotectSecrets(AppConfig c)
    {
        if (SecretProtector.IsProtected(c.Token))
        {
            if (SecretProtector.TryUnprotect(c.Token, out var token, out var error))
            {
                c.Token = token;
            }
            else
            {
                c.Token = "";
                _warnings.Add($"Токен в config.json зашифрован для другого пользователя или компьютера ({error}). " +
                              "Сгенерирован новый токен — телефон нужно сопрячь заново.");
            }
        }

        if (SecretProtector.IsProtected(c.RelayDeviceSecret))
        {
            if (SecretProtector.TryUnprotect(c.RelayDeviceSecret, out var secret, out var error))
            {
                c.RelayDeviceSecret = secret;
            }
            else
            {
                c.RelayDeviceSecret = "";
                _warnings.Add($"Секрет relay зашифрован для другого пользователя или компьютера ({error}). " +
                              "Будет создан новый при включении интернет-режима.");
            }
        }

        if (c.RelaySession is not { } session)
            return;

        var broken = false;
        if (SecretProtector.IsProtected(session.Token))
        {
            if (SecretProtector.TryUnprotect(session.Token, out var token, out _))
                session.Token = token;
            else
                broken = true;
        }

        if (SecretProtector.IsProtected(session.PrivateKey))
        {
            if (SecretProtector.TryUnprotect(session.PrivateKey, out var key, out _))
                session.PrivateKey = key;
            else
                broken = true;
        }

        if (broken)
        {
            session.Token = "";
            session.PrivateKey = "";
            _warnings.Add("Ключи relay-сессии зашифрованы для другого пользователя или компьютера; " +
                          "сессия будет создана новая (нужно сопряжение телефона).");
        }
    }

    private void Normalize(AppConfig c)
    {
        // v1 -> v2: relay/internet-mode settings. Unknown JSON fields are ignored,
        // so an old config simply keeps the defaults below.
        if (c.Version < 2)
            _warnings.Add("Настройки обновлены до версии 2: добавлен интернет-режим (relay).");
        c.Version = 2;

        var fallbackRoot = _defaultRoot ?? AppConfig.DefaultRoot;
        c.InDir = NormalizePath(c.InDir, Path.Combine(fallbackRoot, "In"));
        c.OutDir = NormalizePath(c.OutDir, Path.Combine(fallbackRoot, "Out"));
        c.ProcessedDir = NormalizePath(c.ProcessedDir, Path.Combine(fallbackRoot, "Processed"));

        if (string.Equals(c.InDir, c.OutDir, StringComparison.OrdinalIgnoreCase))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(c.InDir) ?? fallbackRoot, "Out");
            c.OutDir = string.Equals(sibling, c.InDir, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(c.InDir, "_Out")
                : sibling;
            _warnings.Add("Папки In и Out совпадали; Out перенесена в соседнюю папку.");
        }

        if (string.Equals(c.InDir, c.ProcessedDir, StringComparison.OrdinalIgnoreCase))
            c.ProcessedDir = Path.Combine(Path.GetDirectoryName(c.InDir) ?? fallbackRoot, "Processed");

        if (string.Equals(c.OutDir, c.ProcessedDir, StringComparison.OrdinalIgnoreCase))
            c.ProcessedDir = Path.Combine(Path.GetDirectoryName(c.OutDir) ?? fallbackRoot, "Processed");

        EnsureDir(c.InDir, "In");
        EnsureDir(c.OutDir, "Out");
        EnsureDir(c.ProcessedDir, "Processed");

        if (c.Port is < 1024 or > 65535)
        {
            c.Port = 8737;
            _warnings.Add("Порт вне диапазона 1024–65535; используется 8737.");
        }

        c.ProcessedRetentionDays = Math.Clamp(c.ProcessedRetentionDays, 0, 3650);
        c.OutRetentionDays = Math.Clamp(c.OutRetentionDays, 0, 3650);
        c.OneCGroup = (c.OneCGroup ?? "").Trim();
        c.SecuredExtraDirs = (c.SecuredExtraDirs ?? new List<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(NormalizeOptionalPath)
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToList();

        if (!TokenGenerator.IsWellFormed(c.Token))
        {
            c.Token = TokenGenerator.Create();
            _warnings.Add("Токен отсутствовал или был повреждён; сгенерирован новый. Телефон нужно сопрячь заново.");
        }

        c.PairedDevices ??= new List<PairedDevice>();
        c.PairedDevices = c.PairedDevices
            .Where(d => d is not null && !string.IsNullOrWhiteSpace(d.Name))
            .OrderByDescending(d => d.PairedAt)
            .Take(20)
            .ToList();

        if (c.CreatedAt == default)
            c.CreatedAt = DateTimeOffset.UtcNow;

        NormalizeRelay(c);
    }

    private void NormalizeRelay(AppConfig c)
    {
        c.RelayUrl = NormalizeRelayUrl(c.RelayUrl);
        c.RelayBridgeKey = (c.RelayBridgeKey ?? "").Trim();
        if (!RelayCrypto.TryDecodeSecret(c.RelayDeviceSecret, out _))
            c.RelayDeviceSecret = RelayCrypto.CreateDeviceSecret();

        var s = c.RelaySession;
        if (s is null)
            return;

        s.Sid ??= "";
        s.Token ??= "";
        s.PublicKey ??= "";
        s.PrivateKey ??= "";
        s.ShortCode ??= "";
        s.Fingerprint ??= "";
        s.Sas ??= "";
        var sidOk = s.Sid.Length == 32 && s.Sid.All(Uri.IsHexDigit);
        var tokenOk = !string.IsNullOrWhiteSpace(s.Token) && s.Token.StartsWith("v2.", StringComparison.Ordinal);
        var pubOk = RelayCrypto.TryDecodePublicKey(s.PublicKey, out _);
        var privOk = RelayCrypto.TryDecodePrivateKey(s.PrivateKey, out _);
        if (!sidOk || !tokenOk || !pubOk || !privOk)
        {
            c.RelaySession = null;
            _warnings.Add("Сохранённая relay-сессия повреждена; будет создана новая при включении интернет-режима.");
            return;
        }

        s.ShortCode = NormalizeShortCode(s.ShortCode);
        s.Label = string.IsNullOrWhiteSpace(s.Label) ? RelayDefaults.ProductLabel : s.Label.Trim();
        if (s.CreatedAt == default)
            s.CreatedAt = DateTimeOffset.UtcNow;
        if (s.ExpiresAt == default || s.ExpiresAt <= s.CreatedAt)
            s.ExpiresAt = s.CreatedAt.AddDays(30);
    }

    private string NormalizeRelayUrl(string? value)
    {
        var raw = string.IsNullOrWhiteSpace(value) ? RelayDefaults.Url : value.Trim().TrimEnd('/');
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            _warnings.Add("Адрес relay некорректен; используется https://relay.znakscan.vip.");
            return RelayDefaults.Url;
        }

        // Plain HTTP is allowed only for local development (wrangler dev).
        var local = uri.IsLoopback ||
                    string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        if (uri.Scheme == Uri.UriSchemeHttp && !local)
        {
            _warnings.Add("Relay по HTTP разрешён только для localhost; используется https://relay.znakscan.vip.");
            return RelayDefaults.Url;
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static string NormalizeShortCode(string? value)
    {
        var s = (value ?? "").Trim().ToUpperInvariant().Replace("-", "").Replace(" ", "");
        return s.Length == 8 ? s : "";
    }

    private void EnsureDir(string dir, string label)
    {
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _warnings.Add($"Папка {label} недоступна ({dir}): {ex.Message}");
        }
    }

    /// <summary>Expands and canonicalizes a path; returns "" instead of throwing.</summary>
    private static string NormalizeOptionalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim().Trim('"')));
        }
        catch
        {
            return "";
        }
    }

    private static string NormalizePath(string? value, string fallback)
    {        var path = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().Trim('"');
        try
        {
            path = Environment.ExpandEnvironmentVariables(path);
            return Path.GetFullPath(path);
        }
        catch
        {
            return Path.GetFullPath(fallback);
        }
    }

    private static void TryMove(string from, string to)
    {
        try { File.Move(from, to, overwrite: true); } catch { /* best effort */ }
    }
}
