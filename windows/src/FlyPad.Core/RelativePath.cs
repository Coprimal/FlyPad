// "Copy Relative Path": a file's path from its git repository's root.
namespace FlyPad.Core;

/// <summary>The relative path "Copy Relative Path" puts on the clipboard.</summary>
public static class RelativePath
{
    /// <summary>
    /// <paramref name="path"/> relative to the nearest ancestor folder holding a <c>.git</c> entry (a folder, or a file in a
    /// worktree or a submodule); else under <paramref name="home"/> as "~/…"; else <paramref name="path"/> itself. The
    /// result keeps the path's own separators. <paramref name="exists"/> tells whether something (a file or a folder) is at
    /// a path, so tests need no real repository.
    /// </summary>
    public static string Display(string path, string home, Func<string, bool> exists)
    {
        // Told by the path, not the OS: a path from "/" has only "/" as separator ("\" is a valid character in its names),
        // any other one (C:\…, \\server\share\…) has both and ignores case.
        var posix = path.StartsWith('/');
        bool IsSeparator(char c) => c == '/' || (c == '\\' && !posix);

        // Folders from the file's own up to the root; for a UNC path up to the share, as "\\server\.git" would ask the
        // network for another share.
        var root = 0;
        if (path.Length > 1 && IsSeparator(path[0]) && IsSeparator(path[1]))
        {
            root = 2;
            for (var names = 0; root < path.Length; root++)
                if (IsSeparator(path[root]) && ++names == 2) break;
        }
        for (var i = path.Length - 1; i >= root; i--)
            if (IsSeparator(path[i]) && exists(path[..(i + 1)] + ".git")) return path[(i + 1)..];

        var homeFolder = home.Length > 0 && IsSeparator(home[^1]) ? home[..^1] : home;
        if (homeFolder.Length > 0 && path.Length > homeFolder.Length && IsSeparator(path[homeFolder.Length]))
        {
            var start = path[..homeFolder.Length];
            var underHome = posix
                ? start == homeFolder
                : start.Replace('/', '\\').Equals(homeFolder.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
            if (underHome) return "~" + path[homeFolder.Length..];
        }
        return path;
    }
}
