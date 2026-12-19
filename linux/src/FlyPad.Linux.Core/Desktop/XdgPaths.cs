namespace FlyPad.Linux.Core.Desktop;

/// <summary>The XDG folders FlyPad writes to. An XDG variable counts only when it is an absolute path (XDG Base Directory spec).</summary>
public static class XdgPaths
{
    private const string File = DesktopEntry.AppId + ".desktop";

    public static string DataHome(string? xdgDataHome, string home) => Base(xdgDataHome, Path.Combine(home, ".local", "share"));

    public static string ConfigHome(string? xdgConfigHome, string home) => Base(xdgConfigHome, Path.Combine(home, ".config"));

    /// <summary>The user's launcher entry, <c>$XDG_DATA_HOME/applications/com.math2it.flypad.desktop</c>.</summary>
    public static string LauncherEntry(string dataHome) => Path.Combine(dataHome, "applications", File);

    /// <summary>The icon the launcher entry names.</summary>
    public static string LauncherIcon(string dataHome) => Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", DesktopEntry.AppId + ".png");

    /// <summary>The autostart entry, <c>$XDG_CONFIG_HOME/autostart/com.math2it.flypad.desktop</c>.</summary>
    public static string AutostartEntry(string configHome) => Path.Combine(configHome, "autostart", File);

    /// <summary>The .deb's launcher entry.</summary>
    public static string SystemLauncherEntry => Path.Combine("/usr/share/applications", File);

    private static string Base(string? variable, string fallback) =>
        !string.IsNullOrEmpty(variable) && Path.IsPathRooted(variable) ? variable : fallback;
}
