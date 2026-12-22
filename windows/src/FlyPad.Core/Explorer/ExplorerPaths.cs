// The Explorer's path rules: valid names, re-basing paths after a move, staying inside the root, copy names, and which
// moves and copies are refused. No file I/O: the caller passes in the names that exist.
namespace FlyPad.Core.Explorer;

/// <summary>
/// Path rules for the Explorer sidebar's file operations. Paths are absolute and standardized, with no trailing separator
/// (except a root such as "/" or "C:\"). The checks are lexical. A path lies under a folder only at a separator boundary:
/// "/a/bc" is not under "/a/b". With <c>windows</c> true, "\" and "/" are both separators and paths compare ignoring case;
/// otherwise only "/" is one ("\" is a name character) and paths compare exactly. Callers pass
/// <see cref="OperatingSystem.IsWindows"/>; never the OS's own path APIs here, which would answer for the Mac in tests.
/// </summary>
public static class ExplorerPaths
{
    /// <summary>Why a move or copy is refused.</summary>
    public enum Refusal
    {
        /// <summary>The target folder is outside the root.</summary>
        OutsideRoot,

        /// <summary>The target folder is the source folder or lies under it.</summary>
        IntoItself,

        /// <summary>The target folder already holds the source (a move there would do nothing).</summary>
        SameFolder,

        /// <summary>The target folder already holds an entry of the source's name.</summary>
        NameTaken,
    }

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>
    /// <paramref name="name"/> trimmed of whitespace and newlines, or null when it is empty, "." or "..", or holds "/" or
    /// ":" (the rule <c>TabStore.RenameFile</c> applies). With <paramref name="windows"/> true it is also null when it holds
    /// one of <c>&lt;&gt;:"/\|?*</c> or a character below 32, is a reserved device name (CON, PRN, AUX, NUL, COM1–9,
    /// LPT1–9, with or without an extension) or ends with a dot or a space.
    /// </summary>
    public static string? ValidName(string name, bool windows)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed == "." || trimmed == ".." || trimmed.Contains('/', StringComparison.Ordinal) || trimmed.Contains(':', StringComparison.Ordinal))
            return null;
        if (!windows) return trimmed;
        if (trimmed.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c, StringComparison.Ordinal))) return null;
        if (trimmed.EndsWith('.') || trimmed.EndsWith(' ')) return null;
        var dot = trimmed.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? trimmed : trimmed[..dot]).TrimEnd(' ');
        if (ReservedNames.Any(reserved => reserved.Equals(stem, StringComparison.OrdinalIgnoreCase))) return null;
        return trimmed;
    }

    /// <summary>
    /// <paramref name="path"/> re-based from <paramref name="from"/> onto <paramref name="to"/> when it is
    /// <paramref name="from"/> or lies under it; null otherwise (it does not move).
    /// </summary>
    public static string? Relocated(string path, string from, string to, bool windows)
    {
        if (SamePath(path, from, windows)) return to;
        var prefix = FolderPrefix(from, windows);
        if (!StartsWithPath(path, prefix, windows)) return null;
        return FolderPrefix(to, windows) + path[prefix.Length..];
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or lies under it.</summary>
    public static bool IsInside(string path, string root, bool windows) =>
        SamePath(path, root, windows) || StartsWithPath(path, FolderPrefix(root, windows), windows);

    /// <summary>
    /// A name for a copy of <paramref name="name"/> that is not in <paramref name="taken"/> (compared ignoring case):
    /// "name copy.ext", then "name copy 2.ext", "name copy 3.ext"… The extension is the part after the last "." when that
    /// dot is neither first nor last; a folder, a dotfile such as ".env" or a name without one gets "name copy".
    /// </summary>
    public static string CopyName(string name, IEnumerable<string> taken, bool isDirectory = false)
    {
        var stem = name;
        var extension = "";
        var dot = name.LastIndexOf('.');
        if (!isDirectory && dot > 0 && dot < name.Length - 1)
        {
            stem = name[..dot];
            extension = name[dot..];
        }
        var used = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        var candidate = stem + " copy" + extension;
        for (var number = 2; used.Contains(candidate); number++)
            candidate = $"{stem} copy {number}{extension}";
        return candidate;
    }

    /// <summary>
    /// Why moving <paramref name="source"/> into <paramref name="targetFolder"/> is refused, or null when it may move.
    /// <paramref name="existing"/> holds the names in <paramref name="targetFolder"/> (compared ignoring case). Checked in
    /// order: a target outside <paramref name="root"/>, a target that is the source or under it, the source's own folder (a
    /// no-op), a name already in the target.
    /// </summary>
    public static Refusal? MoveCheck(string source, string targetFolder, string root, IEnumerable<string> existing,
        bool windows)
    {
        if (CopyCheck(source, targetFolder, root, windows) is { } refusal) return refusal;
        var cut = LastSeparator(source, windows) + 1;
        if (SamePath(source[..cut], FolderPrefix(targetFolder, windows), windows)) return Refusal.SameFolder;
        var name = source[cut..];
        if (existing.Any(entry => entry.Equals(name, StringComparison.OrdinalIgnoreCase))) return Refusal.NameTaken;
        return null;
    }

    /// <summary>
    /// Why copying <paramref name="source"/> into <paramref name="targetFolder"/> is refused, or null when it may be copied:
    /// a target outside <paramref name="root"/>, or a target that is the source or under it. A name clash is no refusal:
    /// the copy takes <see cref="CopyName"/>.
    /// </summary>
    public static Refusal? CopyCheck(string source, string targetFolder, string root, bool windows)
    {
        if (!IsInside(targetFolder, root, windows)) return Refusal.OutsideRoot;
        if (IsInside(targetFolder, source, windows)) return Refusal.IntoItself;
        return null;
    }

    /// <summary>
    /// True when <paramref name="source"/> may be moved or copied by the Explorer: a plain absolute path (from "/"; on
    /// Windows from a drive such as "C:\" or a UNC "\\server\share", no empty, "." or ".." segment) inside
    /// <paramref name="root"/> and not <paramref name="root"/> itself. A dragged path comes from data any app can write.
    /// </summary>
    public static bool IsMovableSource(string source, string root, bool windows)
    {
        int start;
        if (!windows && source.StartsWith('/'))
            start = 1;
        else if (windows && source.Length > 2 && char.IsAsciiLetter(source[0]) && source[1] == ':' && IsSeparator(source[2], windows))
            start = 3;
        else if (windows && source.Length > 1 && IsSeparator(source[0], windows) && IsSeparator(source[1], windows))
            start = 2;
        else
            return false;
        if (source.Length == start || SamePath(source, root, windows) || !IsInside(source, root, windows)) return false;
        var segments = windows ? source[start..].Split('/', '\\') : source[start..].Split('/');
        return !segments.Any(segment => segment.Length == 0 || segment == "." || segment == "..");
    }

    // Helpers shared with FileTree.

    /// <summary>True when <paramref name="c"/> separates names: "/", and also "\" on Windows.</summary>
    internal static bool IsSeparator(char c, bool windows) => c == '/' || (windows && c == '\\');

    /// <summary><paramref name="folder"/> with one trailing separator: the prefix of every path under it.</summary>
    internal static string FolderPrefix(string folder, bool windows) =>
        folder.Length > 0 && IsSeparator(folder[^1], windows) ? folder : folder + (windows ? '\\' : '/');

    /// <summary>The index of the last separator in <paramref name="path"/>, or -1.</summary>
    internal static int LastSeparator(string path, bool windows) =>
        windows ? path.LastIndexOfAny(['/', '\\']) : path.LastIndexOf('/');

    /// <summary>True when both paths are the same, "\" and "/" alike and ignoring case on Windows.</summary>
    internal static bool SamePath(string a, string b, bool windows) =>
        windows
            ? Native(a).Equals(Native(b), StringComparison.OrdinalIgnoreCase)
            : a.Equals(b, StringComparison.Ordinal);

    /// <summary>True when <paramref name="path"/> starts with <paramref name="prefix"/>, compared as <see cref="SamePath"/>.</summary>
    internal static bool StartsWithPath(string path, string prefix, bool windows) =>
        windows
            ? Native(path).StartsWith(Native(prefix), StringComparison.OrdinalIgnoreCase)
            : path.StartsWith(prefix, StringComparison.Ordinal);

    /// <summary>A comparer for path keys, matching <see cref="SamePath"/>.</summary>
    internal static IEqualityComparer<string> PathComparer(bool windows) =>
        windows ? WindowsPathComparer.Instance : StringComparer.Ordinal;

    private static string Native(string path) => path.Replace('/', '\\');

    private sealed class WindowsPathComparer : IEqualityComparer<string>
    {
        public static readonly WindowsPathComparer Instance = new();

        public bool Equals(string? x, string? y) =>
            x is null || y is null ? x == y : Native(x).Equals(Native(y), StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(string obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(Native(obj));
    }
}
