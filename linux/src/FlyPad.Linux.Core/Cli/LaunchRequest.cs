namespace FlyPad.Linux.Core.Cli;

/// <summary>
/// What a command line asks of the running app: <c>--toggle</c>, <c>--show</c>, <c>--new-tab</c> and files (the desktop's
/// <c>%F</c>, or <c>flypad &lt;path&gt;...</c>). Unknown options are ignored. The Debug options that take a value are skipped
/// with it, so a value is never read as a file.
/// </summary>
public sealed record LaunchRequest(bool Toggle, bool Show, bool NewTab, IReadOnlyList<string> Paths)
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal) { "--debug", "--data-dir", "--idle-release-seconds" };

    public bool IsEmpty => !Toggle && !Show && !NewTab && Paths.Count == 0;

    /// <param name="args">The arguments after the program name.</param>
    /// <param name="cwd">The directory of the process that was started: relative paths are relative to it, not to the running app's.</param>
    public static LaunchRequest Parse(IReadOnlyList<string> args, string cwd)
    {
        bool toggle = false, show = false, newTab = false, onlyPaths = false;
        List<string> paths = [];
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (onlyPaths || !arg.StartsWith('-') || arg == "-")
            {
                if (arg.Length > 0 && arg != "-" && ToPath(arg, cwd) is { } path) paths.Add(path);
                continue;
            }
            switch (arg)
            {
                case "--": onlyPaths = true; break;
                case "--toggle": toggle = true; break;
                case "--show": show = true; break;
                case "--new-tab": newTab = true; break;
                default:
                    if (ValueOptions.Contains(arg)) i++;
                    break;
            }
        }
        return new(toggle, show, newTab, paths);
    }

    private static string? ToPath(string arg, string cwd)
    {
        if (arg.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(arg, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            return uri.LocalPath;
        }
        try
        {
            return Path.IsPathRooted(arg) || !Path.IsPathRooted(cwd) ? Path.GetFullPath(arg) : Path.GetFullPath(arg, cwd);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
