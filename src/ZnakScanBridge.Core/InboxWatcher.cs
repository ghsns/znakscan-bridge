namespace ZnakScanBridge.Core;

/// <summary>
/// Watches In and raises a debounced Changed event. A periodic rescan in the app covers
/// FileSystemWatcher buffer overflows and files written over SMB.
/// </summary>
public sealed class InboxWatcher : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeSpan _quietPeriod;
    private string _directory;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private Timer? _restart;
    private bool _disposed;

    public InboxWatcher(string directory, TimeSpan? quietPeriod = null)
    {
        _directory = directory;
        _quietPeriod = quietPeriod ?? TimeSpan.FromMilliseconds(600);
    }

    public event Action? Changed;
    public bool IsRunning { get { lock (_gate) return _watcher is not null; } }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _watcher is not null)
                return;
            CreateWatcherLocked();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _debounce?.Dispose();
            _debounce = null;
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    public void SetDirectory(string directory)
    {
        lock (_gate)
        {
            _directory = directory;
            if (_watcher is null)
                return;
            _watcher.Dispose();
            _watcher = null;
            CreateWatcherLocked();
        }
    }

    private void CreateWatcherLocked()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var watcher = new FileSystemWatcher(_directory)
            {
                IncludeSubdirectories = false,
                Filter = "*.*",
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite |
                               NotifyFilters.Size | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
                EnableRaisingEvents = false,
            };

            watcher.Created += OnFileEvent;
            watcher.Changed += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch
        {
            _watcher = null;
            ScheduleRestartLocked(TimeSpan.FromSeconds(5));
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => BumpDebounce();

    private void OnRenamed(object sender, RenamedEventArgs e) => BumpDebounce();

    private void OnError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _watcher?.Dispose();
            _watcher = null;
            ScheduleRestartLocked(TimeSpan.FromSeconds(2));
        }

        RaiseChanged();
    }

    private void BumpDebounce()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _debounce ??= new Timer(_ => RaiseChanged(), null, Timeout.Infinite, Timeout.Infinite);
            _debounce.Change(_quietPeriod, Timeout.InfiniteTimeSpan);
        }
    }

    private void ScheduleRestartLocked(TimeSpan delay)
    {
        if (_restart is null)
        {
            _restart = new Timer(_ =>
            {
                lock (_gate)
                {
                    if (_disposed || _watcher is not null)
                        return;
                    CreateWatcherLocked();
                }
            }, null, Timeout.Infinite, Timeout.Infinite);
        }

        _restart.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { /* subscriber */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _debounce?.Dispose();
            _debounce = null;
            _restart?.Dispose();
            _restart = null;
            _watcher?.Dispose();
            _watcher = null;
        }
    }
}
