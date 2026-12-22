// Watches the open real files for changes made by other apps.
namespace FlyPad.Core.Documents;

/// <summary>
/// One <see cref="FileSystemWatcher"/> per folder holding an open real file, filtered to those files' names (never
/// subfolders). Events within <see cref="Latency"/> of the first one are passed on together, once per path, as the tabs'
/// own spellings, on a thread-pool thread: the owner marshals them to its thread and re-reads each file (FileSync decides).
/// A folder's watcher is rebuilt when its set of names changes, and stopped when none is left. Names match ignoring case:
/// a file of another case in the same folder only costs a re-read that finds the same bytes.
/// </summary>
public sealed class FileWatcher(Action<string> onChange) : IDisposable
{
    public static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(100);

    private sealed record Folder(FileSystemWatcher Watcher, Dictionary<string, HashSet<string>> Names);

    private static readonly StringComparer FolderComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    // Guarded by _gate.
    private readonly Dictionary<string, Folder> _folders = new(FolderComparer);
    private readonly HashSet<string> _hits = [];
    private Timer? _timer;
    private bool _pending;
    private bool _disposed;
    private Task _tail = Task.CompletedTask;

    /// <summary>
    /// Watches exactly <paramref name="paths"/> from now on. Only files, and paths with nothing there (a missing tab) whose
    /// folder exists: a folder can only be watched once it exists. The watchers are rebuilt off the caller's thread (a
    /// slow network folder never blocks the UI), in call order.
    /// </summary>
    public void Watch(IReadOnlyCollection<string> paths) => _ = WatchAsync(paths);

    /// <summary>
    /// <see cref="Watch"/>, completing once the old watchers are disposed and the new ones built (after every rebuild
    /// asked before it), so the caller can move a folder no watcher holds any more.
    /// </summary>
    public Task WatchAsync(IReadOnlyCollection<string> paths)
    {
        var copy = paths.ToList();
        lock (_gate)
            return _tail = _tail.ContinueWith(_ => Rebuild(copy), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Rebuild(List<string> paths)
    {
        var map = new Dictionary<string, Dictionary<string, HashSet<string>>>(FolderComparer);
        foreach (var path in paths)
        {
            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
            {
                continue;
            }
            var folder = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            if (folder is null || name.Length == 0 || Directory.Exists(full) || !Directory.Exists(folder)) continue;
            if (!map.TryGetValue(folder, out var names)) map[folder] = names = new(StringComparer.OrdinalIgnoreCase);
            if (!names.TryGetValue(name, out var spellings)) names[name] = spellings = [];
            spellings.Add(path);
        }

        // Only the bookkeeping holds _gate: creating, enabling and disposing watchers can take long on a slow network
        // folder, and Watch, Dispose and the events take _gate too. Rebuilds run one at a time (the _tail chain), so
        // between the locked steps only Dispose changes _folders.
        var stopped = new List<FileSystemWatcher>();
        List<string> added;
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (folder, watched) in _folders.ToList())
            {
                if (map.TryGetValue(folder, out var names) && SameNames(names, watched.Names))
                {
                    // Same names, maybe other spellings.
                    _folders[folder] = watched with { Names = names };
                    continue;
                }
                stopped.Add(watched.Watcher);
                _folders.Remove(folder);
            }
            added = [.. map.Keys.Where(folder => !_folders.ContainsKey(folder))];
        }
        foreach (var watcher in stopped) watcher.Dispose();
        foreach (var folder in added)
        {
            var names = map[folder];
            if (Create(folder, names) is not { } watcher) continue;
            lock (_gate)
            {
                if (_disposed || _folders.ContainsKey(folder))
                {
                    watcher.Dispose();
                    continue;
                }
                // Registered before it is enabled, so its first events find the folder.
                _folders[folder] = new Folder(watcher, names);
            }
            var enabled = Enable(watcher);
            lock (_gate)
            {
                // Kept only when it started and is still the folder's watcher (Dispose may have run meanwhile).
                var current = !_disposed && _folders.TryGetValue(folder, out var registered) && registered.Watcher == watcher;
                if (enabled && current) continue;
                if (current) _folders.Remove(folder);
            }
            // Also stops a watcher that a concurrent Dispose() raced while EnableRaisingEvents ran: keep it.
            watcher.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var folder in _folders.Values) folder.Watcher.Dispose();
            _folders.Clear();
            _timer?.Dispose();
        }
    }

    /// <summary>A watcher for <paramref name="folder"/>'s <paramref name="names"/>, not enabled yet. Null when it cannot be made.</summary>
    private FileSystemWatcher? Create(string folder, Dictionary<string, HashSet<string>> names)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            // The constructor throws when the folder went away since the check.
            watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            foreach (var name in names.Keys) watcher.Filters.Add(name);
            watcher.Changed += (_, e) => Received(folder, e.Name);
            watcher.Created += (_, e) => Received(folder, e.Name);
            watcher.Deleted += (_, e) => Received(folder, e.Name);
            // A rename away from the file, or onto it (an app saving through a temp file).
            watcher.Renamed += (_, e) =>
            {
                Received(folder, e.OldName);
                Received(folder, e.Name);
            };
            // Dropped events (a full buffer): check every file of the folder.
            watcher.Error += (_, _) => Received(folder, name: null);
            return watcher;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            watcher?.Dispose();
            return null;
        }
    }

    /// <summary>Starts a watcher's events (opens its folder: slow on a slow network folder). False when it failed or was disposed meanwhile.</summary>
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

    /// <summary>On a watcher's thread. Null <paramref name="name"/>: every watched file of the folder.</summary>
    private void Received(string folder, string? name)
    {
        lock (_gate)
        {
            if (_disposed || !_folders.TryGetValue(folder, out var watched)) return;
            if (name is null)
            {
                foreach (var spellings in watched.Names.Values) _hits.UnionWith(spellings);
            }
            else if (watched.Names.TryGetValue(name, out var spellings))
            {
                _hits.UnionWith(spellings);
            }
            else
            {
                return;
            }
            if (_pending) return;
            // The first event opens the window; later ones join it, so a file written without pause is still reported.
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
            if (_disposed) return;
            hits = [.. _hits.Order(StringComparer.Ordinal)];
            _hits.Clear();
        }
        foreach (var path in hits) onChange(path);
    }

    private static bool SameNames(Dictionary<string, HashSet<string>> first, Dictionary<string, HashSet<string>> second) =>
        first.Count == second.Count && first.Keys.All(second.ContainsKey);
}
