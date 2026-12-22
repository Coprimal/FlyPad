// Watches the Explorer's loaded folders for entries added, removed or renamed by FlyPad or other apps.
namespace FlyPad.Core.Explorer;

/// <summary>
/// One non-recursive <see cref="FileSystemWatcher"/> per loaded folder (entry names only: files and folders added, removed
/// or renamed). Events within <see cref="Latency"/> of the first one are passed on together, once per folder, spelled as
/// the caller gave it, on a thread-pool thread: the owner marshals them to its thread and lists those folders again. The
/// watchers are rebuilt off the caller's thread, in call order. <see cref="Watch"/>, <see cref="SuspendAsync"/> and
/// <see cref="Resume"/> are called on one thread (the UI thread). Nothing is reported after <see cref="Dispose"/>.
/// </summary>
public sealed class FolderWatcher(Action<IReadOnlyCollection<string>> onChange) : IDisposable
{
    public static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(100);

    private static readonly bool Windows = OperatingSystem.IsWindows();

    private readonly Lock _gate = new();
    // Guarded by _gate.
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(ExplorerPaths.PathComparer(Windows));
    private readonly HashSet<string> _hits = new(ExplorerPaths.PathComparer(Windows));
    private Timer? _timer;
    private bool _pending;
    private bool _disposed;
    private Task _tail = Task.CompletedTask;
    // On the caller's thread.
    private List<string> _folders = [];
    private string? _suspendedUnder;

    /// <summary>Watches exactly <paramref name="folders"/> from now on (but those under a suspended folder).</summary>
    public void Watch(IReadOnlyCollection<string> folders)
    {
        _folders = [.. folders];
        _ = Rebuild();
    }

    /// <summary>
    /// Stops watching <paramref name="under"/> and the folders inside it until <see cref="Resume"/>, and completes once
    /// their watchers are gone: on Windows a watcher's handle inside a folder blocks moving or deleting it. One suspension
    /// at a time: a new one replaces the last.
    /// </summary>
    public Task SuspendAsync(string under)
    {
        _suspendedUnder = under;
        return Rebuild();
    }

    /// <summary>Watches every folder again after <see cref="SuspendAsync"/>.</summary>
    public void Resume()
    {
        _suspendedUnder = null;
        _ = Rebuild();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var watcher in _watchers.Values) watcher.Dispose();
            _watchers.Clear();
            _timer?.Dispose();
        }
    }

    /// <summary>Queues a rebuild for the folders asked now; completes once it ran.</summary>
    private Task Rebuild()
    {
        var wanted = new HashSet<string>(_folders, ExplorerPaths.PathComparer(Windows));
        if (_suspendedUnder is { } under) wanted.RemoveWhere(folder => ExplorerPaths.IsInside(folder, under, Windows));
        lock (_gate)
            return _tail = _tail.ContinueWith(_ => Apply(wanted), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Apply(HashSet<string> wanted)
    {
        // Only the bookkeeping holds _gate: creating, enabling and disposing watchers can take long on a slow network
        // folder. Rebuilds run one at a time (the _tail chain), so between the locked steps only Dispose changes _watchers.
        var stopped = new List<FileSystemWatcher>();
        List<string> added;
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (folder, watcher) in _watchers.ToList())
            {
                if (wanted.Contains(folder)) continue;
                stopped.Add(watcher);
                _watchers.Remove(folder);
            }
            added = [.. wanted.Where(folder => !_watchers.ContainsKey(folder))];
        }
        foreach (var watcher in stopped) watcher.Dispose();
        foreach (var folder in added)
        {
            if (Create(folder) is not { } watcher) continue;
            lock (_gate)
            {
                if (_disposed || _watchers.ContainsKey(folder))
                {
                    watcher.Dispose();
                    continue;
                }
                // Registered before it is enabled, so its first events find the folder.
                _watchers[folder] = watcher;
            }
            var enabled = Enable(watcher);
            lock (_gate)
            {
                // Kept only when it started and is still the folder's watcher (Dispose may have run meanwhile).
                var current = !_disposed && _watchers.TryGetValue(folder, out var registered) && registered == watcher;
                if (enabled && current) continue;
                if (current) _watchers.Remove(folder);
            }
            watcher.Dispose();
        }
    }

    /// <summary>A watcher for <paramref name="folder"/>'s entry names, not enabled yet. Null when it cannot be made.</summary>
    private FileSystemWatcher? Create(string folder)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            // The constructor throws when the folder is not there.
            watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
            };
            watcher.Created += (_, _) => Received(folder, all: false);
            watcher.Deleted += (_, _) => Received(folder, all: false);
            watcher.Renamed += (_, _) => Received(folder, all: false);
            // Dropped events (a full buffer): every watched folder may have changed.
            watcher.Error += (_, _) => Received(folder, all: true);
            return watcher;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            watcher?.Dispose();
            return null;
        }
    }

    /// <summary>Starts a watcher's events. False when it failed or was disposed meanwhile.</summary>
    private static bool Enable(FileSystemWatcher watcher)
    {
        try
        {
            watcher.EnableRaisingEvents = true;
            return true;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>On a watcher's thread.</summary>
    private void Received(string folder, bool all)
    {
        lock (_gate)
        {
            if (_disposed || !_watchers.ContainsKey(folder)) return;
            if (all) _hits.UnionWith(_watchers.Keys);
            else _hits.Add(folder);
            if (_pending) return;
            // The first event opens the window; later ones join it.
            _pending = true;
            _timer ??= new Timer(_ => Fire());
            _timer.Change(Latency, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire()
    {
        string[] hits;
        lock (_gate)
        {
            _pending = false;
            if (_disposed || _hits.Count == 0) return;
            hits = [.. _hits];
            _hits.Clear();
        }
        onChange(hits);
    }
}
