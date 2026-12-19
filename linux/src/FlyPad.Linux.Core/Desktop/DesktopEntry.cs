// The two .desktop files FlyPad writes: the user's launcher entry (portal registration needs one) and the XDG autostart entry.
using System.Text;

namespace FlyPad.Linux.Core.Desktop;

/// <summary>Text of the desktop files, and the rules for touching them.</summary>
public static class DesktopEntry
{
    public const string AppId = "com.math2it.flypad";

    /// <summary>A line only the files this app generated have: it never rewrites or removes a file without it.</summary>
    public const string GeneratedMarker = "X-FlyPad-Generated=true";

    /// <summary>The user's launcher entry for an AppImage or an unpackaged run (<c>Exec</c> takes the files <c>%F</c>).</summary>
    public static string Launcher(string executable) => $"""
        [Desktop Entry]
        Type=Application
        Name=FlyPad
        Comment=A floating editor for quickly jotting down notes
        Exec={QuoteExec(executable)} %F
        Icon={AppId}
        Terminal=false
        StartupWMClass=FlyPad
        Categories=Utility;TextEditor;
        {GeneratedMarker}

        """;

    /// <summary>The autostart entry: starts the app, which lives in the button and the tray, so it opens no window.</summary>
    public static string Autostart(string executable) => $"""
        [Desktop Entry]
        Type=Application
        Name=FlyPad
        Exec={QuoteExec(executable)}
        Icon={AppId}
        Terminal=false
        StartupWMClass=FlyPad
        X-GNOME-Autostart-enabled=true
        {GeneratedMarker}

        """;

    /// <summary>True for a file this app generated.</summary>
    public static bool IsGenerated(string? text) =>
        text is not null && text.Split('\n').Any(line => line.TrimEnd('\r') == GeneratedMarker);

    /// <summary>True when an autostart entry exists but is switched off (GNOME Tweaks and others write these keys instead of deleting the file).</summary>
    public static bool IsAutostartDisabled(string? text) =>
        text is not null && text.Split('\n').Select(line => line.Trim()).Any(line => line is "Hidden=true" or "X-GNOME-Autostart-enabled=false");

    /// <summary>
    /// One <c>Exec</c> argument per the Desktop Entry spec: in double quotes, with <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c>
    /// backslash-escaped; then the string-value escape (every <c>\</c> doubled) and <c>%</c> as <c>%%</c> (not a field code).
    /// A control character cannot be written: it throws.
    /// </summary>
    public static string QuoteExec(string argument)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in argument)
        {
            if (char.IsControl(c)) throw new ArgumentException("The path has a control character.", nameof(argument));
            switch (c)
            {
                case '"' or '`' or '$':
                    quoted.Append(@"\\").Append(c);
                    break;
                case '\\':
                    quoted.Append(@"\\\\");
                    break;
                case '%':
                    quoted.Append("%%");
                    break;
                default:
                    quoted.Append(c);
                    break;
            }
        }
        return quoted.Append('"').ToString();
    }
}
