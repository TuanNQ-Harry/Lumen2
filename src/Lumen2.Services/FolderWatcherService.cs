using Lumen2.Core.Models;

namespace Lumen2.Services;

/// <summary>
/// Thread-safe <see cref="FileSystemWatcher"/> wrapper with per-path debouncing for supported media files.
/// </summary>
public sealed class FolderWatcherService : IDisposable
{
    private readonly object _lock = new();
    private readonly TimeSpan _debounceDelay;
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<FileSystemWatcher> _activeWatchers = [];
    private readonly Dictionary<string, PendingDebounce> _pendingTimers = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="FolderWatcherService"/> with the specified debounce interval.
    /// </summary>
    public FolderWatcherService(TimeSpan? debounceDelay = null)
    {
        var delay = debounceDelay ?? TimeSpan.FromMilliseconds(200);
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceDelay), "Debounce delay cannot be negative.");
        }

        _debounceDelay = delay;
    }

    /// <summary>Fires (after debouncing) when a new or renamed supported media file appears in a watched folder.</summary>
    public event Action<string>? FileAdded;

    /// <summary>Fires when a supported file is deleted.</summary>
    public event Action<string>? FileRemoved;

    /// <summary>Fires when a supported file is renamed, with old and new paths.</summary>
    public event Action<string, string>? FileRenamed;

    /// <summary>Fires when the operating system watcher buffer overflows and a reconciliation is needed.</summary>
    public event Action? Overflowed;

    /// <summary>Gets a snapshot of currently watched folder paths.</summary>
    public IReadOnlyList<string> WatchedFolders
    {
        get
        {
            lock (_lock)
            {
                return _watchers.Keys.ToList();
            }
        }
    }

    internal int PendingTimerCount
    {
        get
        {
            lock (_lock)
            {
                return _pendingTimers.Count;
            }
        }
    }

    /// <summary>
    /// Replaces any existing watchers so only <paramref name="folderPath"/> is actively watched.
    /// </summary>
    public void WatchSingleFolder(string folderPath, bool includeSubdirectories = false)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            UnwatchAll();
            return;
        }

        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        List<string> staleFolders;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            staleFolders = _watchers.Keys
                .Where(k => !string.Equals(k, normalized, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        foreach (var stale in staleFolders)
        {
            UnwatchFolder(stale);
        }

        WatchFolder(normalized, includeSubdirectories);
    }

    /// <summary>
    /// Starts watching <paramref name="folderPath"/> for new or renamed supported media files.
    /// </summary>
    public void WatchFolder(string folderPath, bool includeSubdirectories = true)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_watchers.TryGetValue(normalized, out var existingWatcher))
            {
                existingWatcher.IncludeSubdirectories = includeSubdirectories;
                return;
            }

            var watcher = new FileSystemWatcher(normalized)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                InternalBufferSize = 65536,
                IncludeSubdirectories = includeSubdirectories
            };

            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileDeleted;
            watcher.Renamed += OnFileRenamed;
            watcher.Error += OnWatcherError;

            _watchers[normalized] = watcher;
            _activeWatchers.Add(watcher);

            watcher.EnableRaisingEvents = true;
        }
    }

    /// <summary>
    /// Stops watching <paramref name="folderPath"/> and cancels any pending debounced events for that folder.
    /// </summary>
    public void UnwatchFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));

        FileSystemWatcher? watcher;
        List<Timer>? cancelledTimers = null;
        string prefix = Path.EndsInDirectorySeparator(normalized)
            ? normalized
            : normalized + Path.DirectorySeparatorChar;

        lock (_lock)
        {
            if (!_watchers.Remove(normalized, out watcher))
            {
                return;
            }

            _activeWatchers.Remove(watcher);

            var matchingKeys = _pendingTimers
                .Where(kvp => ReferenceEquals(kvp.Value.Watcher, watcher) ||
                              kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(kvp => kvp.Key)
                .ToList();

            if (matchingKeys.Count > 0)
            {
                cancelledTimers = new List<Timer>(matchingKeys.Count);
                foreach (var key in matchingKeys)
                {
                    if (_pendingTimers.Remove(key, out var pending))
                    {
                        cancelledTimers.Add(pending.Timer);
                    }
                }
            }
        }

        if (cancelledTimers is not null)
        {
            foreach (var timer in cancelledTimers)
            {
                timer.Dispose();
            }
        }

        DisposeWatcher(watcher);
    }

    /// <summary>
    /// Stops all active folder watchers and cancels pending debounce timers.
    /// </summary>
    public void UnwatchAll()
    {
        List<FileSystemWatcher> watchers;
        List<Timer> timers;

        lock (_lock)
        {
            watchers = _watchers.Values.ToList();
            _watchers.Clear();
            _activeWatchers.Clear();

            timers = _pendingTimers.Values.Select(p => p.Timer).ToList();
            _pendingTimers.Clear();
        }

        foreach (var timer in timers)
        {
            timer.Dispose();
        }

        foreach (var watcher in watchers)
        {
            DisposeWatcher(watcher);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        UnwatchAll();
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => ScheduleDebounce(sender, e.FullPath);

    private void OnFileDeleted(object sender, FileSystemEventArgs e)
    {
        if (SupportedExtensions.IsSupported(e.FullPath))
        {
            FileRemoved?.Invoke(e.FullPath);
        }
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (SupportedExtensions.IsSupported(e.OldFullPath) || SupportedExtensions.IsSupported(e.FullPath))
        {
            FileRenamed?.Invoke(e.OldFullPath, e.FullPath);
        }

        ScheduleDebounce(sender, e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        System.Diagnostics.Debug.WriteLine($"[FolderWatcherService] Watcher error: {e.GetException().Message}");
        if (e.GetException() is InternalBufferOverflowException)
        {
            Overflowed?.Invoke();
        }
    }

    private void ScheduleDebounce(object sender, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !SupportedExtensions.IsSupported(fullPath))
        {
            return;
        }

        if (_debounceDelay == TimeSpan.Zero)
        {
            lock (_lock)
            {
                if (_disposed || sender is not FileSystemWatcher zeroWatcher || !_activeWatchers.Contains(zeroWatcher))
                {
                    return;
                }
            }

            if (File.Exists(fullPath))
            {
                FileAdded?.Invoke(fullPath);
            }

            return;
        }

        lock (_lock)
        {
            if (_disposed || sender is not FileSystemWatcher watcher || !_activeWatchers.Contains(watcher))
            {
                return;
            }

            if (_pendingTimers.TryGetValue(fullPath, out var existing))
            {
                existing.Watcher = watcher;
                existing.Timer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
                return;
            }

            var timer = new Timer(OnDebounceElapsed, fullPath, _debounceDelay, Timeout.InfiniteTimeSpan);
            _pendingTimers[fullPath] = new PendingDebounce(timer, watcher);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        if (state is not string fullPath)
        {
            return;
        }

        PendingDebounce? pending;
        bool shouldEmit = false;

        lock (_lock)
        {
            if (_pendingTimers.Remove(fullPath, out pending))
            {
                shouldEmit = !_disposed && _activeWatchers.Contains(pending.Watcher);
            }
        }

        pending?.Timer.Dispose();

        if (shouldEmit && File.Exists(fullPath))
        {
            FileAdded?.Invoke(fullPath);
        }
    }

    private void DisposeWatcher(FileSystemWatcher watcher)
    {
        watcher.EnableRaisingEvents = false;
        watcher.Created -= OnFileEvent;
        watcher.Deleted -= OnFileDeleted;
        watcher.Renamed -= OnFileRenamed;
        watcher.Error -= OnWatcherError;
        watcher.Dispose();
    }

    private sealed class PendingDebounce(Timer timer, FileSystemWatcher watcher)
    {
        public Timer Timer { get; } = timer;
        public FileSystemWatcher Watcher { get; set; } = watcher;
    }
}
