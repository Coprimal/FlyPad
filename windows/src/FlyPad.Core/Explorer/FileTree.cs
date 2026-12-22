// The Explorer's tree of one root folder: the loaded folders' entries, which are expanded, and the rows shown. No file
// I/O: the caller lists folders on disk and passes the listings in.
namespace FlyPad.Core.Explorer;

/// <summary>
/// One root folder's loaded folders, for the Explorer sidebar. A folder is loaded once its listing was merged in; only
/// expanded and loaded folders show their children. Paths are absolute. With <c>windows</c> true, path keys take "\" and
/// "/" alike and ignore case, and child paths are joined with "\"; otherwise with "/" (see <see cref="ExplorerPaths"/>).
/// Every member is called on one thread.
/// </summary>
public sealed class FileTree
{
    /// <summary>One entry of a folder's listing.</summary>
    public sealed record Entry(string Name, bool IsDirectory);

    /// <summary>One shown row. <see cref="Depth"/> is 0 for the root's children.</summary>
    public sealed record Row(string Path, string Name, int Depth, bool IsDirectory, bool Expanded);

    /// <summary>Names never shown (VS Code's <c>files.exclude</c> defaults). Other dotfiles show.</summary>
    public static readonly IReadOnlySet<string> HiddenNames =
        new HashSet<string>([".git", ".svn", ".hg", "CVS", ".DS_Store", "Thumbs.db"], StringComparer.Ordinal);

    private readonly bool _windows;
    private readonly Dictionary<string, IReadOnlyList<Entry>> _entries;

    public FileTree(string root, bool windows)
    {
        Root = root;
        _windows = windows;
        _entries = new Dictionary<string, IReadOnlyList<Entry>>(ExplorerPaths.PathComparer(windows));
        Expanded = new HashSet<string>(ExplorerPaths.PathComparer(windows));
    }

    /// <summary>The root folder's path.</summary>
    public string Root { get; }

    /// <summary>Each loaded folder's entries: folders first, then names in natural order; hidden names left out.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Entry>> Entries => _entries;

    /// <summary>The expanded folders' paths (the root's children show whenever the root is loaded).</summary>
    public HashSet<string> Expanded { get; }

    /// <summary>
    /// The shown rows: the root's children, and the children of every expanded and loaded folder under them. A row's
    /// <see cref="Row.Expanded"/> tells whether its folder is in <see cref="Expanded"/>, loaded or not yet.
    /// </summary>
    public IReadOnlyList<Row> Rows
    {
        get
        {
            var result = new List<Row>();
            AppendRows(Root, 0, result);
            return result;
        }
    }

    /// <summary>
    /// The rows whose name contains <paramref name="query"/> (ignoring case) among all loaded entries, expanded or not, with
    /// the folders above each match kept. A kept row's <see cref="Row.Expanded"/> tells whether rows under it are shown. An
    /// empty query gives <see cref="Rows"/>.
    /// </summary>
    public IReadOnlyList<Row> Filter(string query)
    {
        if (query.Length == 0) return Rows;
        var result = new List<Row>();
        AppendMatches(Root, 0, query, result);
        return result;
    }

    /// <summary>
    /// Replaces <paramref name="folder"/>'s entries with <paramref name="listing"/> (hidden names left out, sorted) and
    /// marks it loaded. Folders under it whose child of <paramref name="folder"/> is no longer a folder in the listing leave
    /// <see cref="Expanded"/> and the loaded folders, with everything under them; the others keep their state.
    /// </summary>
    public void Merge(IEnumerable<Entry> listing, string folder)
    {
        var kept = listing.Where(entry => !HiddenNames.Contains(entry.Name)).ToList();
        kept.Sort(InOrder);
        _entries[folder] = kept;
        var folderNames = new HashSet<string>(kept.Where(entry => entry.IsDirectory).Select(entry => entry.Name),
            _windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var prefix = ExplorerPaths.FolderPrefix(folder, _windows);
        bool Survives(string path)
        {
            if (path.Length <= prefix.Length || !ExplorerPaths.StartsWithPath(path, prefix, _windows)) return true;
            var rest = path[prefix.Length..];
            var end = _windows ? rest.IndexOfAny(['/', '\\']) : rest.IndexOf('/', StringComparison.Ordinal);
            return folderNames.Contains(end < 0 ? rest : rest[..end]);
        }
        Expanded.RemoveWhere(path => !Survives(path));
        foreach (var key in _entries.Keys.Where(key => !Survives(key)).ToList()) _entries.Remove(key);
    }

    /// <summary>
    /// The row of the folder holding the row at <paramref name="path"/>, in <paramref name="rows"/> (shown or filtered): the
    /// nearest row above it one level up. Null for the root's children and for a path not in <paramref name="rows"/>.
    /// </summary>
    public static Row? ParentRow(string path, IReadOnlyList<Row> rows, bool windows)
    {
        var index = IndexOf(path, rows, windows);
        if (index < 0) return null;
        var depth = rows[index].Depth;
        for (var i = index - 1; i >= 0; i--)
            if (rows[i].Depth == depth - 1) return rows[i];
        return null;
    }

    /// <summary>
    /// The first row under the expanded folder at <paramref name="path"/>, in <paramref name="rows"/> (shown or filtered).
    /// Null when the row is not an expanded folder, shows no children or is not in <paramref name="rows"/>.
    /// </summary>
    public static Row? FirstChild(string path, IReadOnlyList<Row> rows, bool windows)
    {
        var index = IndexOf(path, rows, windows);
        if (index < 0 || !rows[index].IsDirectory || !rows[index].Expanded || index + 1 >= rows.Count
            || rows[index + 1].Depth != rows[index].Depth + 1)
            return null;
        return rows[index + 1];
    }

    /// <summary>
    /// Natural name order: runs of ASCII digits compare by value ("file2" before "file10"), everything else ignoring case
    /// (ordinal). Never culture APIs: Linux runs with invariant globalization, where they fall back to plain ordinal.
    /// </summary>
    internal static int CompareNames(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var startA = i;
                var startB = j;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                // By value without parsing (any length): leading zeros off, then the longer run is larger.
                var digitsA = a.AsSpan(startA, i - startA).TrimStart('0');
                var digitsB = b.AsSpan(startB, j - startB).TrimStart('0');
                var order = digitsA.Length != digitsB.Length
                    ? digitsA.Length.CompareTo(digitsB.Length)
                    : digitsA.SequenceCompareTo(digitsB);
                if (order != 0) return order;
                continue;
            }
            var chars = string.Compare(a, i, b, j, 1, StringComparison.OrdinalIgnoreCase);
            if (chars != 0) return chars;
            i++;
            j++;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    // Helpers

    private static int IndexOf(string path, IReadOnlyList<Row> rows, bool windows)
    {
        for (var i = 0; i < rows.Count; i++)
            if (ExplorerPaths.SamePath(rows[i].Path, path, windows)) return i;
        return -1;
    }

    private void AppendRows(string folder, int depth, List<Row> result)
    {
        if (!_entries.TryGetValue(folder, out var entries)) return;
        foreach (var entry in entries)
        {
            var path = ChildPath(folder, entry.Name);
            var open = entry.IsDirectory && Expanded.Contains(path);
            result.Add(new Row(path, entry.Name, depth, entry.IsDirectory, open));
            if (open) AppendRows(path, depth + 1, result);
        }
    }

    /// <summary>Appends <paramref name="folder"/>'s matching rows and the folders holding matches; true when it appended any.</summary>
    private bool AppendMatches(string folder, int depth, string query, List<Row> result)
    {
        if (!_entries.TryGetValue(folder, out var entries)) return false;
        var found = false;
        foreach (var entry in entries)
        {
            var path = ChildPath(folder, entry.Name);
            var rowIndex = result.Count;
            var below = entry.IsDirectory && AppendMatches(path, depth + 1, query, result);
            if (!below && !entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            result.Insert(rowIndex, new Row(path, entry.Name, depth, entry.IsDirectory, below));
            found = true;
        }
        return found;
    }

    /// <summary>Folders first, then names in natural order; names equal in it go in ordinal order.</summary>
    internal static int InOrder(Entry a, Entry b)
    {
        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
        var order = CompareNames(a.Name, b.Name);
        return order != 0 ? order : string.CompareOrdinal(a.Name, b.Name);
    }

    /// <summary><paramref name="name"/> inside <paramref name="folder"/>, with one separator between them.</summary>
    private string ChildPath(string folder, string name) => ExplorerPaths.FolderPrefix(folder, _windows) + name;
}
