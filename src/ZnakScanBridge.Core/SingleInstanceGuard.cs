using System.Security.Cryptography;
using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>
/// Machine-wide single-instance guard keyed by the data folder.
///
/// A plain <c>Local\</c> mutex only protects one Windows session: on an RDS server
/// two users would start two bridges over the same config.json, state.json and
/// logs. The mutex name is derived from the normalized data path, so instances
/// with different <c>--data-dir</c> values may still run side by side.
///
/// The mutex is backed by <c>.instance.lock</c> in the data folder. The lock file
/// is opened with <see cref="FileShare.Read"/>, so another user can read who owns
/// the folder but cannot start a second writer. The file lock also covers the
/// case when a restricted account cannot create a <c>Global\</c> mutex.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    /// <summary>Owner marker inside the data folder; not a config file.</summary>
    public const string LockFileName = ".instance.lock";

    private const string MutexPrefix = @"Global\ZnakScanBridge.Data.";
    private const string ShowEventPrefix = @"Local\ZnakScanBridge.Show.";

    private readonly Mutex? _mutex;
    private readonly FileStream? _lock;
    private bool _disposed;

    private SingleInstanceGuard(
        string dataDir, Mutex? mutex, FileStream? lockStream, bool acquired,
        string? owner, string? error = null)
    {
        DataDir = dataDir;
        _mutex = mutex;
        _lock = lockStream;
        IsAcquired = acquired;
        Owner = owner;
        Error = error;
    }

    /// <summary>True when this process owns the folder and may start the bridge.</summary>
    public bool IsAcquired { get; }

    /// <summary>Set when the folder cannot be guarded for a reason other than a running instance.</summary>
    public string? Error { get; }

    /// <summary>Normalized absolute path of the guarded data folder.</summary>
    public string DataDir { get; }

    /// <summary>Human-readable owner of a running instance, when it can be read.</summary>
    public string? Owner { get; }

    /// <summary>
    /// Takes the guard for <paramref name="dataDir"/>. The caller keeps it for the
    /// whole process lifetime and disposes it on exit.
    /// </summary>
    public static SingleInstanceGuard Acquire(string dataDir)
    {
        var dir = Normalize(dataDir);

        Mutex? mutex = null;
        var ownsMutex = false;
        try
        {
            mutex = new Mutex(initiallyOwned: true, MutexName(dir), out var createdNew);
            ownsMutex = createdNew;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // A Global object created by another user may be unopenable; the lock
            // file below is the cross-user source of truth.
            mutex?.Dispose();
            mutex = null;
        }

        if (mutex is not null && !ownsMutex)
        {
            var owner = ReadOwner(dir);
            mutex.Dispose();
            return new SingleInstanceGuard(dir, null, null, acquired: false, owner);
        }

        try
        {
            Directory.CreateDirectory(dir);
            var stream = new FileStream(
                Path.Combine(dir, LockFileName),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read);
            var line = DescribeOwner();
            try
            {
                stream.SetLength(0);
                var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The owner text is diagnostics only; the open handle is the lock.
            }

            return new SingleInstanceGuard(dir, mutex, stream, acquired: true, line);
        }
        catch (UnauthorizedAccessException)
        {
            if (ownsMutex)
            {
                try { mutex!.ReleaseMutex(); } catch { /* already gone */ }
            }
            mutex?.Dispose();
            return new SingleInstanceGuard(dir, null, null, acquired: false, ReadOwner(dir),
                "нет прав на запись в папку данных");
        }
        catch (IOException)
        {
            if (ownsMutex)
            {
                try { mutex!.ReleaseMutex(); } catch { /* already gone */ }
            }
            mutex?.Dispose();
            return new SingleInstanceGuard(dir, null, null, acquired: false, ReadOwner(dir));
        }
    }

    /// <summary>True when some process already owns <paramref name="dataDir"/>.</summary>
    public static bool IsRunning(string dataDir)
    {
        var dir = Normalize(dataDir);
        try
        {
            using var existing = Mutex.OpenExisting(MutexName(dir));
            return true;
        }
        catch
        {
            // Restricted accounts may not open another user's Global mutex; the
            // lock file answers instead.
        }

        try
        {
            using var probe = new FileStream(
                Path.Combine(dir, LockFileName),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            // Sharing violation (someone holds the lock) or no write access to
            // the folder: in both cases a second bridge must not start.
            return true;
        }
    }

    /// <summary>Mutex name for a data folder; exposed for diagnostics and tests.</summary>
    public static string MutexName(string dataDir) => MutexPrefix + Hash(Normalize(dataDir));

    /// <summary>
    /// Window-activation event for one data folder. Keyed like the mutex so two
    /// instances with different folders do not steal each other's "show" signal.
    /// </summary>
    public static string ShowEventName(string dataDir) => ShowEventPrefix + Hash(Normalize(dataDir));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _lock?.Dispose(); } catch { /* ignore */ }
        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { /* not owned or already released */ }
            try { _mutex.Dispose(); } catch { /* ignore */ }
        }
    }

    private static string Normalize(string dataDir)
    {
        var full = Path.GetFullPath(dataDir);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && trimmed[1] == ':')
            trimmed += Path.DirectorySeparatorChar;
        return trimmed;
    }

    private static string Hash(string dir)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(dir.ToUpperInvariant()));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static string DescribeOwner() =>
        $"{Environment.UserName}@{Environment.MachineName}, PID {Environment.ProcessId}, " +
        $"с {DateTime.Now:dd.MM.yyyy HH:mm}";

    private static string? ReadOwner(string dir)
    {
        try
        {
            using var stream = new FileStream(
                Path.Combine(dir, LockFileName),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd().Trim();
            if (text.Length == 0)
                return null;
            var firstLine = text.Split('\n')[0].Trim();
            return firstLine.Length == 0 ? null : firstLine;
        }
        catch
        {
            return null;
        }
    }
}
