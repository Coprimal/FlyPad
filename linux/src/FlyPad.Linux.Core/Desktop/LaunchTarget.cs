namespace FlyPad.Linux.Core.Desktop;

/// <summary>How this process was installed.</summary>
public enum InstallKind
{
    /// <summary>Run from an AppImage (its <c>APPIMAGE</c> file).</summary>
    AppImage,

    /// <summary>Run from the .deb: <c>/usr/share/applications</c> has the launcher entry.</summary>
    Deb,

    /// <summary>Neither: a published folder or a Debug build.</summary>
    Loose,
}

/// <summary>The install kind and the command that starts this app again (the launcher and autostart entries' <c>Exec</c>).</summary>
public sealed record LaunchTarget(InstallKind Kind, string Executable)
{
    public const string DebBinary = "/usr/bin/flypad";

    /// <summary>
    /// <c>APPIMAGE</c> counts only when it names an existing absolute path AND this process runs from the image
    /// (<paramref name="processPath"/> under <c>APPDIR</c>): the variable leaks into the children of an AppImage. Null when
    /// no executable path is known.
    /// </summary>
    public static LaunchTarget? Resolve(string? appImage, string? appDir, bool appImageExists, bool systemEntryExists,
        bool debBinaryExists, string? processPath)
    {
        if (!string.IsNullOrEmpty(appImage) && Path.IsPathRooted(appImage) && appImageExists && RunsFrom(processPath, appDir))
            return new(InstallKind.AppImage, appImage);
        if (systemEntryExists && debBinaryExists) return new(InstallKind.Deb, DebBinary);
        if (!string.IsNullOrEmpty(processPath)) return new(systemEntryExists ? InstallKind.Deb : InstallKind.Loose, processPath);
        return null;
    }

    private static bool RunsFrom(string? processPath, string? appDir)
    {
        if (string.IsNullOrEmpty(processPath) || string.IsNullOrEmpty(appDir) || !Path.IsPathRooted(appDir)) return false;
        var root = Path.TrimEndingDirectorySeparator(appDir) + Path.DirectorySeparatorChar;
        return processPath.StartsWith(root, StringComparison.Ordinal);
    }
}
