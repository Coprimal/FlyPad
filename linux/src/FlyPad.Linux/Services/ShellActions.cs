// What FlyPad asks of the desktop: the browser and mail client, the clipboard, the file manager and the trash.
using FlyPad.Core;

namespace FlyPad.Linux.Services;

internal static class ShellActions
{
    /// <summary>The window the launcher portals attach their dialogs to (the panel, once it exists).</summary>
    public static Gtk.Window? Parent { get; set; }

    /// <summary>
    /// A link the editor page posted (untrusted): opened only when <see cref="LinkPolicy"/> allows it, by the parsed URL's
    /// <see cref="Uri.AbsoluteUri"/> through <c>Gtk.UriLauncher</c> (the portal), never by the raw string.
    /// </summary>
    public static void OpenLink(string href)
    {
        switch (LinkPolicy.Decide(href))
        {
            case LinkPolicy.Decision.Open(var url):
                Log.Event("link opened", ("scheme", url.Scheme));
                LaunchAsync(url.AbsoluteUri);
                break;
            case LinkPolicy.Decision.Refuse(var scheme):
                Log.Event("link refused", ("scheme", scheme));
                break;
        }
    }

    /// <summary>Puts plain text on the clipboard (the page's <c>copy</c> is untrusted: text only, no other format).</summary>
    public static void CopyText(string text)
    {
        try
        {
            Gdk.Display.GetDefault()?.GetClipboard().SetText(text);
            Log.Event("copy", ("chars", text.Length));
        }
        catch (Exception error)
        {
            Log.Event("copy failed", ("error", error.GetType().Name));
        }
    }

    private static async void LaunchAsync(string uri)
    {
        try
        {
            await Gtk.UriLauncher.New(uri).LaunchAsync(Parent);
        }
        catch (Exception error)
        {
            Log.Event("link not opened", ("error", error.GetType().Name));
        }
    }

    /// <summary>The file manager with the file selected ("open containing folder", through the portal).</summary>
    public static async void ShowInFiles(string path)
    {
        try
        {
            await Gtk.FileLauncher.New(Gio.Functions.FileNewForPath(path)).OpenContainingFolderAsync(Parent);
            Log.Event("show in files");
        }
        catch (Exception error)
        {
            Log.Event("show in files failed", ("error", error.GetType().Name));
        }
    }

    /// <summary>The error beep (a refused close, a failed save).</summary>
    public static void Beep()
    {
        try
        {
            Gdk.Display.GetDefault()?.Beep();
        }
        catch (Exception error)
        {
            Log.Event("beep failed", ("error", error.GetType().Name));
        }
    }

    /// <summary>Moves a file to the trash (TabStore's trash for closed untitled tabs). Throws on failure.</summary>
    public static void MoveToTrash(string path) => Gio.Functions.FileNewForPath(path).Trash(null);
}
