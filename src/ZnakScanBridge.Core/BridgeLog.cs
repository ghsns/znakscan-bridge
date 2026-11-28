using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>
/// File logger + in-memory tail for the UI. Never logs request bodies, file contents,
/// scanned codes or tokens.
/// </summary>
public sealed class BridgeLog : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<string> _tail = new();
    private readonly string _directory;
    private readonly int _retainDays;
    private readonly int _tailLimit;
    private string? _currentFile;
    private bool _disposed;

    public BridgeLog(string directory, int retainDays = 14, int tailLimit = 400)
    {
        _directory = directory;
        _retainDays = retainDays;
        _tailLimit = tailLimit;
        try { System.IO.Directory.CreateDirectory(_directory); } catch { /* runtime may be read-only */ }
        CleanupOldFiles();
    }

    public event Action<string>? LineWritten;
    public string Directory => _directory;

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);

    public void Error(string message, Exception? ex = null)
    {
        var suffix = ex is null ? "" : $" — {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", message + suffix);
    }

    public IReadOnlyList<string> Tail(int count = 100)
    {
        lock (_gate)
        {
            return _tail.Skip(Math.Max(0, _tail.Count - Math.Max(0, count))).ToArray();
        }
    }

    private void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level,-5} {message}";
        lock (_gate)
        {
            if (_disposed)
                return;

            _tail.Enqueue(line);
            while (_tail.Count > _tailLimit)
                _tail.Dequeue();

            try
            {
                var file = Path.Combine(_directory, $"bridge-{DateTime.Now:yyyyMMdd}.log");
                if (!string.Equals(file, _currentFile, StringComparison.OrdinalIgnoreCase))
                {
                    _currentFile = file;
                    CleanupOldFiles();
                }
                File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never take the bridge down.
            }
        }

        try { LineWritten?.Invoke(line); } catch { /* UI subscriber */ }
    }

    private void CleanupOldFiles()
    {
        try
        {
            if (!System.IO.Directory.Exists(_directory))
                return;

            var cutoff = DateTime.Now.AddDays(-Math.Max(1, _retainDays));
            foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "bridge-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        File.Delete(file);
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
    }
}
