// Launch at login: an XDG autostart entry. Mac: SMAppService in App/Panel/SettingsTabView.swift; Windows: Services/LaunchAtLogin.cs.
using FlyPad.Linux.Core.Desktop;

namespace FlyPad.Linux.Platform;

/// <summary>
/// <c>$XDG_CONFIG_HOME/autostart/com.math2it.flypad.desktop</c> (<c>~/.config</c> when unset): on while it exists and is not
/// switched off (<c>Hidden</c>, <c>X-GNOME-Autostart-enabled=false</c>). Its <c>Exec</c> starts the AppImage file, the .deb's
/// <c>/usr/bin/flypad</c>, or the running binary. Calls do blocking file work on the caller's thread (one small file) and may
/// throw <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>; Settings shows a short message.
/// </summary>
internal static class LaunchAtLogin
{
    private static string EntryPath() => XdgPaths.AutostartEntry(DesktopRegistration.ConfigHome());

    /// <summary>Whether the desktop will start FlyPad at login.</summary>
    public static bool IsEnabled()
    {
        var path = EntryPath();
        return File.Exists(path) && !DesktopEntry.IsAutostartDisabled(File.ReadAllText(path));
    }

    /// <summary>Writes the entry; a file without the generated marker is the user's and is never overwritten (an <see cref="IOException"/>).</summary>
    public static void Enable(LaunchTarget target)
    {
        var path = EntryPath();
        if (File.Exists(path) && !DesktopEntry.IsGenerated(File.ReadAllText(path)))
            throw new IOException("The autostart entry is not FlyPad's own.");
        DesktopRegistration.WriteAtomic(path, DesktopEntry.Autostart(target.Executable));
    }

    /// <summary>Removes the entry FlyPad generated; no file is not an error, and a file without the marker is left alone (an <see cref="IOException"/> when it still enables autostart).</summary>
    public static void Disable()
    {
        var path = EntryPath();
        if (!File.Exists(path)) return;
        var text = File.ReadAllText(path);
        if (DesktopEntry.IsGenerated(text)) File.Delete(path);
        else if (!DesktopEntry.IsAutostartDisabled(text)) throw new IOException("The autostart entry is not FlyPad's own.");
    }

    /// <summary>
    /// At startup: an entry this app generated that is not what <see cref="Enable"/> would write now (the AppImage moved, or
    /// the app was installed another way) is written again. An entry without the generated marker is the user's: left alone.
    /// Returns true when it rewrote the file.
    /// </summary>
    public static bool RewriteIfStale(LaunchTarget target)
    {
        var path = EntryPath();
        if (!File.Exists(path)) return false;
        var text = File.ReadAllText(path);
        var expected = DesktopEntry.Autostart(target.Executable);
        if (!DesktopEntry.IsGenerated(text) || text == expected || DesktopEntry.IsAutostartDisabled(text)) return false;
        DesktopRegistration.WriteAtomic(path, expected);
        return true;
    }
}
