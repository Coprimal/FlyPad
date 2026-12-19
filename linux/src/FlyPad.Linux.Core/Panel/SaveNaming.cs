// The save dialog's names (no GTK). Windows: PanelWindow.xaml.cs SuggestedFilename; macOS: PanelRootView.suggestedFilename.
using FlyPad.Core.Bridge;

namespace FlyPad.Linux.Core.Panel;

public static class SaveNaming
{
    /// <summary>A real file's name, else the tab's title without the characters a file name cannot hold, plus ".md".</summary>
    public static string SuggestedFilename(string? path, string title)
    {
        if (path is not null) return Path.GetFileName(path);
        var clean = new string([.. title.Select(c => c is '/' or '\0' || char.IsControl(c) ? '-' : c)]).Trim();
        return (clean.Length == 0 ? "Untitled" : clean) + ".md";
    }

    public static bool IsMarkdownName(string name) =>
        Path.GetExtension(name) is { } extension
        && (extension.Equals(".md", StringComparison.OrdinalIgnoreCase) || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase));

    /// <summary>The chosen path with ".md" added when a Markdown tab's name does not end in .md or .markdown; other kinds keep the name.</summary>
    public static string ForceExtension(string path, EditorTabKind kind) =>
        kind == EditorTabKind.Markdown && !IsMarkdownName(path) ? path + ".md" : path;

    /// <summary>The dialog only checked the typed name: when adding the extension changed the path and that file exists, it must be confirmed.</summary>
    public static bool NeedsOverwriteConfirm(string chosen, string final, bool finalExists) =>
        finalExists && !string.Equals(chosen, final, StringComparison.Ordinal);

    /// <summary>How many characters (code points, as Gtk.Entry counts them) of a tab title the rename field selects: the name without its extension ("notes.md" gives 5).</summary>
    public static int RenameSelectionLength(string title)
    {
        var dot = title.LastIndexOf('.');
        var end = dot > 0 && dot < title.Length - 1 ? dot : title.Length;
        return title[..end].EnumerateRunes().Count();
    }
}
