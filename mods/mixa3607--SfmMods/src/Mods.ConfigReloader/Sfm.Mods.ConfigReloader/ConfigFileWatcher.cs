using System.Diagnostics;

namespace Sfm.Mods.ConfigReloader;

internal sealed class ConfigFileWatcher : IDisposable
{
    private const int MaxRetries = 8;

    public int DebounceMs { get; set; } = 250;

    private readonly object _gate = new();
    private readonly Dictionary<string, PendingReload> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileSystemWatcher? _watcher;

    public ConfigFileWatcher(string configDirectory)
    {
        if (!Directory.Exists(configDirectory))
            return;

        _watcher = new FileSystemWatcher(configDirectory, "*.cfg")
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.LastWrite |
                           NotifyFilters.FileName |
                           NotifyFilters.Size |
                           NotifyFilters.CreationTime,
            EnableRaisingEvents = true,
        };

        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Renamed += OnFileRenamed;
    }

    public void Dispose()
    {
        if (_watcher is null)
            return;

        _watcher.EnableRaisingEvents = false;
        _watcher.Changed -= OnFileEvent;
        _watcher.Created -= OnFileEvent;
        _watcher.Renamed -= OnFileRenamed;
        _watcher.Dispose();
    }

    public void DrainReadyPaths(List<string> readyPaths)
    {
        readyPaths.Clear();
        var now = Stopwatch.GetTimestamp();

        lock (_gate)
        {
            if (_pending.Count == 0)
                return;

            foreach (var (path, entry) in _pending)
            {
                if (now >= entry.DueTimestamp)
                    readyPaths.Add(path);
            }

            foreach (var path in readyPaths)
                _pending.Remove(path);
        }
    }

    public bool TryScheduleRetry(string fullPath, int delayMs = 150)
    {
        var normalized = NormalizePath(fullPath);
        if (normalized is null)
            return false;

        lock (_gate)
        {
            var nextAttempt = _pending.TryGetValue(normalized, out var existing)
                ? existing.Attempt + 1
                : 1;

            if (nextAttempt > MaxRetries)
                return false;

            var due = Stopwatch.GetTimestamp() + MsToTicks(delayMs);
            _pending[normalized] = new PendingReload(due, nextAttempt);
            return true;
        }
    }

    public void ClearPending()
    {
        lock (_gate)
            _pending.Clear();
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        QueuePath(e.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        QueuePath(e.FullPath);
    }

    private void QueuePath(string fullPath)
    {
        var normalized = NormalizePath(fullPath);
        if (normalized is null || !normalized.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
            return;

        var delayMs = Math.Clamp(DebounceMs, 50, 5000);
        var due = Stopwatch.GetTimestamp() + MsToTicks(delayMs);

        lock (_gate)
            _pending[normalized] = new PendingReload(due, 0);
    }

    private static string? NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static long MsToTicks(int ms) => (long)(ms * (Stopwatch.Frequency / 1000.0));

    private readonly record struct PendingReload(long DueTimestamp, int Attempt);
}
