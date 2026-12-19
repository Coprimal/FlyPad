// The panel's pure logic (no GTK): what the tab row, the tab menu and the toolbar show for a document, and the tab
// shortcuts' index math. Mac: App/Panel/TabBarView.swift (TabMenu, TabItem), PanelRootView.swift (toolbar, TOC).
using FlyPad.Core;
using FlyPad.Core.Bridge;

namespace FlyPad.Linux.Core.Panel;

/// <summary>One tab capsule as drawn. Value equality, so the tab row is rebuilt only when a snapshot differs.</summary>
public sealed record TabChip(Guid Id, string Title, bool Active, bool Unsaved, bool Missing, bool Pinned)
{
    /// <summary>The "Unsaved changes" dot (an unsaved, not missing tab), as VS Code marks it.</summary>
    public bool ShowsDot => Unsaved && !Missing;

    /// <summary>The tooltip of the capsule's trailing mark; null when it has none (an unpinned tab's close button has its own).</summary>
    public string? Label => Missing ? "Missing" : Unsaved ? "Not saved" : null;
}

/// <summary>The tab row's content: compared by value.</summary>
public sealed record TabRowState(IReadOnlyList<TabChip> Tabs)
{
    public bool Equals(TabRowState? other) => other is not null && Tabs.SequenceEqual(other.Tabs);

    public override int GetHashCode() => HashCode.Combine(Tabs.Count, Tabs.Count > 0 ? Tabs[0] : null);

    /// <summary>The chips for the tabs in order.</summary>
    public static TabRowState From(IReadOnlyList<Document> tabs, Guid? activeId, IReadOnlySet<Guid> unsaved) =>
        new([.. tabs.Select(tab => new TabChip(
            tab.Id,
            tab.Title,
            tab.Id == activeId,
            unsaved.Contains(tab.Id),
            tab.State is DocumentState.Missing or DocumentState.Unavailable { Reason: UnavailableReason.Missing },
            tab.Pinned))]);
}

public enum TabMenuAction { Rename, Save, SaveAs, TogglePin, CopyPath, CopyRelativePath, ShowInFiles, Close, CloseOthers }

/// <summary>One line of the tab menu: an action, or a separator (<see cref="Action"/> null).</summary>
public sealed record TabMenuEntry(TabMenuAction? Action, string Label, bool Enabled = true)
{
    public static readonly TabMenuEntry Separator = new(null, "");
}

/// <summary>The tab menu (right-click and the toolbar's More) with macOS's items; "Reveal in Finder" is "Show in Files".</summary>
public static class TabMenuModel
{
    /// <param name="document">The tab the menu is for.</param>
    /// <param name="hasEditor">The tab shows an editor (<c>TabStore.EditorKind</c> is not null).</param>
    /// <param name="canCloseOthers">Another tab that is not pinned exists.</param>
    public static IReadOnlyList<TabMenuEntry> Build(Document document, bool hasEditor, bool canCloseOthers)
    {
        var isFile = document.Kind == DocumentKind.File;
        var fileOk = isFile && document.State is DocumentState.Ok;
        var isScratch = document.Kind == DocumentKind.Scratch;
        List<TabMenuEntry> items = [];
        if (isScratch || fileOk)
        {
            items.Add(new(TabMenuAction.Rename, "Rename\u2026"));
            items.Add(TabMenuEntry.Separator);
        }
        if (isScratch) items.Add(new(TabMenuAction.Save, "Save\u2026"));
        if (hasEditor)
        {
            items.Add(new(TabMenuAction.SaveAs, "Save As\u2026"));
            items.Add(TabMenuEntry.Separator);
        }
        items.Add(new(TabMenuAction.TogglePin, document.Pinned ? "Unpin Tab" : "Pin Tab"));
        if (isFile)
        {
            items.Add(TabMenuEntry.Separator);
            items.Add(new(TabMenuAction.CopyPath, "Copy Path"));
            items.Add(new(TabMenuAction.CopyRelativePath, "Copy Relative Path"));
            if (fileOk) items.Add(new(TabMenuAction.ShowInFiles, "Show in Files"));
        }
        items.Add(TabMenuEntry.Separator);
        items.Add(new(TabMenuAction.Close, "Close", Enabled: !document.Pinned));
        items.Add(new(TabMenuAction.CloseOthers, "Close Others", canCloseOthers));
        return items;
    }
}

/// <summary>Which tab a tab shortcut selects.</summary>
public static class TabNavigation
{
    /// <summary>Ctrl+1 to Ctrl+8 select that tab, Ctrl+9 the last one; null when there is no such tab.</summary>
    public static int? IndexForNumber(int number, int count)
    {
        var index = number == 9 ? count - 1 : number - 1;
        return index >= 0 && index < count ? index : null;
    }

    /// <summary>Ctrl+Tab (+1) and Ctrl+Shift+Tab (-1) wrap around; null with fewer than two tabs.</summary>
    public static int? Adjacent(int current, int offset, int count) =>
        count < 2 || current < 0 || current >= count ? null : ((current + offset) % count + count) % count;
}

/// <summary>What the toolbar and the content card show for the active tab.</summary>
public static class PanelText
{
    /// <summary>Why the active tab has no editor (shown on the card); null when it has one.</summary>
    public static string? UnavailableMessage(DocumentState? state) => (state as DocumentState.Unavailable)?.Reason switch
    {
        UnavailableReason.NotUtf8 => "This file is not UTF-8 text.",
        UnavailableReason.TooLarge => "This file is larger than 10 MB.",
        UnavailableReason.Missing => "This file is missing.",
        UnavailableReason.Unreadable => "This file cannot be read.",
        // A file deleted while open keeps its editor (its name is struck through).
        _ => null,
    };

    /// <summary>The path as the toolbar shows it: "~/..." under <paramref name="home"/>, else as it is. Never touches the disk.</summary>
    public static string ToolbarPath(string path, string home) => RelativePath.Display(path, home, _ => false);

    /// <summary>A table-of-contents row's left indent in px: 12 per level below the shallowest heading.</summary>
    public static int TocIndent(EditorHeading heading, IReadOnlyList<EditorHeading> all) =>
        (heading.Level - all.Min(item => item.Level)) * 12;

    /// <summary>Wrap applies to Source mode and code tabs, never to WYSIWYG or Settings.</summary>
    public static bool WrapEnabled(EditorMode? markdownMode, bool settingsActive) => markdownMode != EditorMode.Wysiwyg && !settingsActive;
}
