// The Explorer sidebar's disk work: listing folders, New File / New Folder, copy and trash. Rename and move are not
// here: they go through the app's relocate (TabStore.Relocate), which re-paths the tabs.
namespace FlyPad.Core.Explorer;

/// <summary>
/// Runs the Explorer's disk work on one serial queue off the UI thread, in the order asked (so a folder's parent is always
/// listed before it); every completion comes back through <c>post</c>. Nothing here ever replaces an existing entry.
/// </summary>
/// <param name="post">Runs an action on the UI thread, after the ones posted before it.</param>
/// <param name="moveToTrash">Moves a file or folder to the Recycle Bin (the platform's trash). May throw.</param>
public sealed class ExplorerIO(Action<Action> post, Action<string> moveToTrash)
{
    public enum Failure
    {
        /// <summary>The folder, source or parent is not there.</summary>
        Missing,

        /// <summary>New File / New Folder: an entry of that name exists already.</summary>
        Exists,

        /// <summary>The name is not a plain single path component (<see cref="ExplorerPaths.ValidName"/> would change or refuse it).</summary>
        InvalidName,

        /// <summary><see cref="ExplorerPaths.CopyCheck"/> refused the copy, or the target reaches into the copied folder through a link.</summary>
        Refused,

        /// <summary>Any other error (unreadable, permissions, disk full…).</summary>
        Failed,
    }

    /// <summary>A create or copy's outcome: the new path, or why it failed (<see cref="Path"/> null).</summary>
    public readonly record struct Result(string? Path, Failure? Failure);

    /// <summary>Every entry: dotfiles and hidden or system entries too (<see cref="FileTree.Merge"/> hides and sorts).</summary>
    private static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    private static readonly bool Windows = OperatingSystem.IsWindows();

    private readonly Lock _gate = new();
    private Task _tail = Task.CompletedTask;

    /// <summary>
    /// <paramref name="folder"/>'s entries, or null when it cannot be listed (missing, unreadable). A symlink to a folder
    /// counts as a folder (it can be expanded, as in VS Code); a broken symlink is a file.
    /// </summary>
    public void List(string folder, Action<IReadOnlyList<FileTree.Entry>?> done) =>
        Enqueue(() =>
        {
            IReadOnlyList<FileTree.Entry>? entries;
            try
            {
                entries = [.. new DirectoryInfo(folder).EnumerateFileSystemInfos("*", AllEntries).Select(info =>
                    new FileTree.Entry(info.Name, info.LinkTarget is null ? info is DirectoryInfo : Directory.Exists(info.FullName)))];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
            {
                entries = null;
            }
            post(() => done(entries));
        });

    /// <summary>
    /// Creates the empty file <paramref name="name"/> in <paramref name="folder"/> (<see cref="FileMode.CreateNew"/>: an
    /// existing name fails, never truncated). Done with the new path.
    /// </summary>
    public void CreateFile(string name, string folder, Action<Result> done) =>
        Enqueue(() =>
        {
            Result result;
            if (ChildPath(folder, name) is not { } path)
            {
                result = new Result(null, Failure.InvalidName);
            }
            else
            {
                try
                {
                    new FileStream(path, FileMode.CreateNew, FileAccess.Write).Dispose();
                    result = new Result(path, null);
                }
                catch (DirectoryNotFoundException)
                {
                    result = new Result(null, Failure.Missing);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    result = new Result(null, Exists(path) ? Failure.Exists : Failure.Failed);
                }
            }
            post(() => done(result));
        });

    /// <summary>
    /// Creates the folder <paramref name="name"/> in <paramref name="folder"/> (no intermediate folders; an existing name
    /// fails). Done with the new path.
    /// </summary>
    public void CreateFolder(string name, string folder, Action<Result> done) =>
        Enqueue(() =>
        {
            Result result;
            if (ChildPath(folder, name) is not { } path)
                result = new Result(null, Failure.InvalidName);
            else if (!Directory.Exists(folder))
                result = new Result(null, Failure.Missing);
            else if (Exists(path))
                result = new Result(null, Failure.Exists);
            else
                result = Try(() => Directory.CreateDirectory(path)) ? new Result(path, null) : new Result(null, Failure.Failed);
            post(() => done(result));
        });

    /// <summary>
    /// Copies <paramref name="source"/> (a folder recursively) into <paramref name="targetFolder"/> under
    /// <paramref name="root"/>, after <see cref="ExplorerPaths.CopyCheck"/>. Keeps the name when it is free in the target
    /// (compared ignoring case), else takes <see cref="ExplorerPaths.CopyName"/>; never overwrites. Symlinks are copied as
    /// links (a folder link is never entered). A folder is also refused when the target, through symlinks or junctions, is
    /// the folder or lies under it (the copy would copy itself). Done with the new path.
    /// </summary>
    public void Copy(string source, string targetFolder, string root, Action<Result> done) =>
        Enqueue(() =>
        {
            var result = ExplorerPaths.CopyCheck(source, targetFolder, root, Windows) is null && !IntoItselfThroughLinks(source, targetFolder)
                ? CopyInto(source, targetFolder)
                : new Result(null, Failure.Refused);
            post(() => done(result));
        });

    /// <summary>Moves <paramref name="path"/> to the trash. <c>done(true)</c> once trashed.</summary>
    public void Trash(string path, Action<bool> done) =>
        Enqueue(() =>
        {
            bool ok;
            try
            {
                moveToTrash(path);
                ok = true;
            }
            catch (Exception)
            {
                // The trash is the app's (it may throw anything); the entry stays where it is.
                ok = false;
            }
            post(() => done(ok));
        });

    // Helpers

    private static Result CopyInto(string source, string targetFolder)
    {
        if (!Exists(source)) return new Result(null, Failure.Missing);
        try
        {
            var isDirectory = Directory.Exists(source);
            var taken = new DirectoryInfo(targetFolder).EnumerateFileSystemInfos("*", AllEntries).Select(info => info.Name).ToList();
            var name = source[(ExplorerPaths.LastSeparator(source, Windows) + 1)..];
            var free = !taken.Exists(entry => entry.Equals(name, StringComparison.OrdinalIgnoreCase));
            var target = ExplorerPaths.FolderPrefix(targetFolder, Windows) + (free ? name : ExplorerPaths.CopyName(name, taken, isDirectory));
            // Fails when the target exists (a race with another app): never overwrites.
            if (Exists(target)) return new Result(null, Failure.Exists);
            CopyEntry(isDirectory ? new DirectoryInfo(source) : new FileInfo(source), target);
            return new Result(target, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new Result(null, Failure.Missing);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return new Result(null, Failure.Failed);
        }
    }

    /// <summary>Copies one entry to <paramref name="target"/>, which does not exist: a link as a link, a folder recursively.</summary>
    private static void CopyEntry(FileSystemInfo source, string target)
    {
        if (source.LinkTarget is { } link)
        {
            if (source is DirectoryInfo) Directory.CreateSymbolicLink(target, link);
            else File.CreateSymbolicLink(target, link);
        }
        else if (source is DirectoryInfo folder)
        {
            if (Exists(target)) throw new IOException("the copy's target exists");
            // Read before the target is made: a lazy listing could see the copy itself.
            var entries = folder.EnumerateFileSystemInfos("*", AllEntries).ToList();
            Directory.CreateDirectory(target);
            foreach (var entry in entries)
                CopyEntry(entry, ExplorerPaths.FolderPrefix(target, Windows) + entry.Name);
        }
        else
        {
            File.Copy(source.FullName, target, overwrite: false);
        }
    }

    /// <summary>
    /// True when <paramref name="source"/> is a real folder (not a link, which is copied as a link) and
    /// <paramref name="targetFolder"/>, with every symlink or junction on the way resolved, is it or lies under it.
    /// </summary>
    private static bool IntoItselfThroughLinks(string source, string targetFolder)
    {
        try
        {
            var folder = new DirectoryInfo(source);
            if (!folder.Exists || folder.LinkTarget is not null) return false;
            return ExplorerPaths.IsInside(Resolved(Path.GetFullPath(targetFolder)), Resolved(folder.FullName), Windows);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// <paramref name="path"/> (a full path) with each symlink or junction on the way replaced by its target, whose own
    /// folders are resolved too (a link to "/var/x" on the Mac ends under "/private/var").
    /// </summary>
    private static string Resolved(string path, int depth = 0)
    {
        var current = Path.GetPathRoot(path) ?? "";
        foreach (var name in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, name);
            try
            {
                // The depth bounds links whose targets go through other links.
                current = depth < 32 && Directory.ResolveLinkTarget(next, returnFinalTarget: true) is { } target
                    ? Resolved(target.FullName, depth + 1)
                    : next;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                current = next;
            }
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    /// <summary><paramref name="name"/> inside <paramref name="folder"/>, or null when it is not a plain single path component.</summary>
    private static string? ChildPath(string folder, string name) =>
        ExplorerPaths.ValidName(name, Windows) == name ? ExplorerPaths.FolderPrefix(folder, Windows) + name : null;

    /// <summary>True when something is at <paramref name="path"/>: a file, a folder or a link (even a broken one).</summary>
    private static bool Exists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void Enqueue(Action job)
    {
        lock (_gate)
            _tail = _tail.ContinueWith(_ => job(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
