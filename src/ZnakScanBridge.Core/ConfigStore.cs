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

    /// <summary>
    /// «Отозвать все» by another name: rotates the shared legacy token and clears
    /// the device list. Pairing a single phone does not call this.
    /// </summary>
    public string RegenerateToken() => RevokeAllDevices();

    /// <summary>
    /// Full reset: every phone (including legacy ones), the shared token and the
    /// stored internet sessions. Used only by explicit administrator actions
    /// (`--reset-token`, «Отозвать все»); the 6-digit code rotation does not call it.
    /// </summary>
    public string ResetPairing()
    {
        var token = TokenGenerator.Create();
        Update(c =>
        {
            c.Token = token;
            c.PairedDevices.Clear();
            c.RelaySession = null;
            c.RelaySessions.Clear();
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
                Legacy = true,
            });

            if (c.PairedDevices.Count > 20)
                c.PairedDevices = c.PairedDevices.OrderByDescending(d => d.PairedAt).Take(20).ToList();
        });
    }

    /// <summary>
    /// Registers a phone at <c>POST /pair</c> and returns its own bearer token.
    /// Only <see cref="PairedDevice.TokenHash"/> is stored. Re-pairing the same
    /// device id rotates the token; the previous hash stays valid for a day so a
    /// racing client does not lock itself out.
    /// </summary>
    public (PairedDevice Device, string Token) PairDevice(
        string? deviceId,
        string name,
        string ip,
        string? userAgent,
        string? platform)
    {
        var id = DeviceTokens.CleanId(deviceId);
        var cleanName = CleanDeviceName(name);
        var token = DeviceTokens.Create();
        var hash = DeviceTokens.Hash(token);
        var device = new PairedDevice();

        Update(c =>
        {
            var now = DateTimeOffset.UtcNow;
            var existing = id.Length > 0
                ? c.PairedDevices.FirstOrDefault(d =>
                    string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
                : c.PairedDevices.FirstOrDefault(d =>
                    d.Id.Length == 0 &&
                    string.Equals(d.Name, cleanName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(d.Ip, ip, StringComparison.OrdinalIgnoreCase));

            // Upgrade a pre-1.2.7 record (no device id) instead of leaving a
            // second «общий (устаревший)» row for the same phone.
            if (existing is null && id.Length > 0)
            {
                existing = c.PairedDevices.FirstOrDefault(d =>
                    d.Id.Length == 0 &&
                    string.Equals(d.Ip, ip, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(d.Name, cleanName, StringComparison.OrdinalIgnoreCase));
            }

            if (existing is null)
            {
                device = new PairedDevice
                {
                    Id = id,
                    Name = cleanName,
                    Ip = ip,
                    PairedAt = now,
                    LastSeenAt = now,
                    UserAgent = userAgent,
                    Platform = platform,
                    TokenHash = hash,
                };
                c.PairedDevices.Add(device);
            }
            else
            {
                if (existing.TokenHash.Length > 0)
                {
                    existing.PreviousTokenHash = existing.TokenHash;
                    existing.PreviousTokenUntil = now + DeviceTokens.PreviousTokenGrace;
                }

                existing.Id = id.Length > 0 ? id : existing.Id;
                existing.Name = cleanName;
                existing.Ip = ip;
                existing.UserAgent = userAgent ?? existing.UserAgent;
                existing.Platform = platform ?? existing.Platform;
                existing.TokenHash = hash;
                existing.LastSeenAt = now;
                existing.Legacy = false;
                device = existing;
            }

            TrimDevices(c);
        });

        return (device.Clone(), token);
    }

    /// <summary>Revokes one phone: its token stops working, other phones are untouched.</summary>
    public bool RevokeDevice(string deviceId)
    {
        var id = DeviceTokens.CleanId(deviceId);
        if (id.Length == 0)
            return false;

        var found = false;
        lock (_gate)
        {
            EnsureLoadedLocked();
            found = _config.PairedDevices.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (!found)
            return false;

        Update(c => c.PairedDevices.RemoveAll(d =>
            string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)));
        return true;
    }

    /// <summary>
    /// «Отозвать все»: removes every phone and rotates the shared legacy token, so
    /// an old client that never got its own token is cut off too.
    /// </summary>
    public string RevokeAllDevices()
    {
        var token = TokenGenerator.Create();
        Update(c =>
        {
            c.Token = token;
            c.PairedDevices.Clear();
        });
        return token;
    }

    /// <summary>Updates «последняя активность» for a device; written at most once a minute.</summary>
    public void TouchDevice(string deviceId)
    {
        var id = DeviceTokens.CleanId(deviceId);
        if (id.Length == 0)
            return;

        lock (_gate)
        {
            if (!_loaded)
                return;

            var device = _config.PairedDevices.FirstOrDefault(d =>
                string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            if (device is null)
                return;

            var now = DateTimeOffset.UtcNow;
            var persist = device.LastSeenAt is not { } last || now - last > TimeSpan.FromSeconds(60);
            device.LastSeenAt = now;
            if (!persist)
                return;

            try
            {
                SaveLocked();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _warnings.Add($"Не удалось сохранить активность устройства: {ex.Message}");
            }
        }
    }

    private static string CleanDeviceName(string? name)
    {
        var cleaned = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length > 64)
            cleaned = cleaned[..64];
        return cleaned.Length == 0 ? "Устройство" : cleaned;
    }

    private static void TrimDevices(AppConfig c)
    {
        if (c.PairedDevices.Count <= 20)
            return;
        var keep = c.PairedDevices
            .OrderByDescending(d => d.LastSeenAt ?? d.PairedAt)
            .Take(20)
            .ToHashSet();
        c.PairedDevices = c.PairedDevices.Where(keep.Contains).ToList();
    }

    /// <summary>
    /// Device records from an older Bridge have no token hash: they are marked
    /// <see cref="PairedDevice.Legacy"/> and keep working with the shared token.
    /// Expired «previous token» hashes are dropped, duplicates by device id are
    /// collapsed.
    /// </summary>
    private void NormalizeDevices(AppConfig c)
    {
        var now = DateTimeOffset.UtcNow;
        var normalised = new List<PairedDevice>(c.PairedDevices.Count);
        foreach (var device in c.PairedDevices)
        {
            if (device is null)
                continue;

            device.Id = DeviceTokens.CleanId(device.Id);
            device.Name = CleanDeviceName(device.Name);
            device.TokenHash ??= "";
            device.Ip ??= "";
            if (device.TokenHash.Length == 0)
                device.Legacy = true;

            if (device.PreviousTokenUntil is { } until && until <= now)
            {
                device.PreviousTokenHash = null;
                device.PreviousTokenUntil = null;
            }

            if (device.PairedAt == default)
                device.PairedAt = device.LastSeenAt ?? now;

            normalised.Add(device);
        }

        c.PairedDevices = normalised
            .GroupBy(d => d.Id.Length > 0 ? "id:" + d.Id.ToLowerInvariant() : "ip:" + d.Ip + "|" + d.Name.ToLowerInvariant())
            .Select(g => g.OrderByDescending(d => d.LastSeenAt ?? d.PairedAt).First())
            .OrderByDescending(d => d.LastSeenAt ?? d.PairedAt)
            .Take(20)
            .ToList();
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
        c.ScanApiKey = SecretProtector.Protect(c.ScanApiKey);
        c.RelayDeviceSecret = SecretProtector.Protect(c.RelayDeviceSecret);
        if (!string.IsNullOrWhiteSpace(c.ErrorReportKey))
            c.ErrorReportKey = SecretProtector.Protect(c.ErrorReportKey);
        foreach (var session in c.RelaySessions ?? new List<RelaySession>())
        {
            if (session is null)
                continue;
            session.Token = SecretProtector.Protect(session.Token);
            session.PrivateKey = SecretProtector.Protect(session.PrivateKey);
        }

        if (c.RelaySession is { } legacy)
        {
            legacy.Token = SecretProtector.Protect(legacy.Token);
            legacy.PrivateKey = SecretProtector.Protect(legacy.PrivateKey);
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

        if (SecretProtector.IsProtected(c.ScanApiKey))
        {
            if (SecretProtector.TryUnprotect(c.ScanApiKey, out var scanKey, out var error))
            {
                c.ScanApiKey = scanKey;
            }
            else
            {
                c.ScanApiKey = "";
                _warnings.Add($"Ключ скана зашифрован для другого пользователя или компьютера ({error}). " +
                              "Сгенерирован новый — обработку 1С нужно настроить заново.");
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

        if (!string.IsNullOrWhiteSpace(c.ErrorReportKey) &&
            SecretProtector.IsProtected(c.ErrorReportKey))
        {
            if (SecretProtector.TryUnprotect(c.ErrorReportKey, out var errorKey, out _))
                c.ErrorReportKey = errorKey;
            else
                c.ErrorReportKey = "";
        }

        c.RelaySessions ??= new List<RelaySession>();
        foreach (var session in c.RelaySessions)
        {
            if (session is not null)
                UnprotectRelaySession(session);
        }

        if (c.RelaySession is { } legacy)
            UnprotectRelaySession(legacy);
    }

    private void UnprotectRelaySession(RelaySession session)
    {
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

        if (!TokenGenerator.IsWellFormed(c.ScanApiKey) ||
            string.Equals(c.ScanApiKey, c.Token, StringComparison.Ordinal))
        {
            c.ScanApiKey = TokenGenerator.Create();
            _warnings.Add("Ключ локальной очереди сканов создан/обновлён (X-Scan-Key для 1С).");
        }

        c.PairedDevices ??= new List<PairedDevice>();
        NormalizeDevices(c);

        // Old config.json has no «notifications» group: all popups stay enabled.
        c.Notifications ??= new NotificationSettings();

        if (c.CreatedAt == default)
            c.CreatedAt = DateTimeOffset.UtcNow;

        NormalizeRelay(c);
    }

    private void NormalizeRelay(AppConfig c)
    {
        c.RelayUrl = NormalizeRelayUrl(c.RelayUrl);
        c.RelayBridgeKey = (c.RelayBridgeKey ?? "").Trim();
        c.RelayQrFastMinutes = Math.Clamp(c.RelayQrFastMinutes, 0, 60);
        // The per-device secret is created lazily by RelayService when internet
        // mode actually starts (it only feeds the relay pseudonym). Keeping it
        // empty until then lets /scan/info tell a configured Bridge from a fresh one.
        if (!string.IsNullOrWhiteSpace(c.RelayDeviceSecret) &&
            !RelayCrypto.TryDecodeSecret(c.RelayDeviceSecret, out _))
            c.RelayDeviceSecret = "";

        c.RelaySessions ??= new List<RelaySession>();

        // ≤1.3.0 kept exactly one session in `relaySession`: move it into the list.
        if (c.RelaySession is { } legacy)
        {
            var duplicate = c.RelaySessions.Any(s =>
                s is not null && string.Equals(s.Sid, legacy.Sid, StringComparison.Ordinal));
            if (!duplicate)
                c.RelaySessions.Add(legacy);
            c.RelaySession = null;
            _warnings.Add("Настройки интернет-режима обновлены: телефон перенесён в список телефонов.");
        }

        var valid = new List<RelaySession>(c.RelaySessions.Count);
        var dropped = 0;
        foreach (var s in c.RelaySessions)
        {
            if (s is null)
                continue;

            s.Sid ??= "";
            s.Token ??= "";
            s.PublicKey ??= "";
            s.PrivateKey ??= "";
            s.ShortCode ??= "";
            s.Fingerprint ??= "";
            s.Sas ??= "";
            s.Name ??= "";
            var sidOk = s.Sid.Length == 32 && s.Sid.All(Uri.IsHexDigit);
            var tokenOk = !string.IsNullOrWhiteSpace(s.Token) && s.Token.StartsWith("v2.", StringComparison.Ordinal);
            var pubOk = RelayCrypto.TryDecodePublicKey(s.PublicKey, out _);
            var privOk = RelayCrypto.TryDecodePrivateKey(s.PrivateKey, out _);
            if (!sidOk || !tokenOk || !pubOk || !privOk)
            {
                dropped++;
                continue;
            }

            if (valid.Any(v => string.Equals(v.Sid, s.Sid, StringComparison.Ordinal)))
            {
                dropped++;
                continue;
            }

            s.ShortCode = NormalizeShortCode(s.ShortCode);
            s.Label = string.IsNullOrWhiteSpace(s.Label) ? RelayDefaults.ProductLabel : s.Label.Trim();
            s.Name = CleanRelayPhoneName(s.Name);
            if (s.CreatedAt == default)
                s.CreatedAt = DateTimeOffset.UtcNow;
            if (s.ExpiresAt == default || s.ExpiresAt <= s.CreatedAt)
                s.ExpiresAt = s.CreatedAt.AddDays(30);
            valid.Add(s);
        }

        if (dropped > 0)
            _warnings.Add("Часть сохранённых relay-сессий повреждена и удалена; телефон нужно подключить заново.");

        c.RelaySessions = valid
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Sid, StringComparer.Ordinal)
            .Take(RelayDefaults.MaxPhones)
            .ToList();
        EnsureRelayPhoneNames(c);
    }

    /// <summary>Gives stored phones stable spoken names («Телефон 1», «Телефон 2», …).</summary>
    private static void EnsureRelayPhoneNames(AppConfig c)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 1;
        foreach (var session in c.RelaySessions)
        {
            if (session.Name.Length > 0 && used.Add(session.Name))
                continue;

            string name;
            do
            {
                name = $"Телефон {index++}";
            } while (!used.Add(name));
            session.Name = name;
        }
    }

    private static string CleanRelayPhoneName(string? value)
    {
        var cleaned = new string((value ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return cleaned.Length <= 32 ? cleaned : cleaned[..32];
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
