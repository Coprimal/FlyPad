// The tab order rules: pinned tabs first, moves and pins inside those groups.
namespace FlyPad.Core;

/// <summary>
/// Where tabs go when they are pinned, unpinned or dragged. Pinned tabs always sit first; a tab moves only within its own
/// group (pinned or not).
/// </summary>
public static class TabOrder
{
    /// <summary>
    /// The pinned tabs first, each group in its current order. For a restored session, which an older build (or a hand edit)
    /// may have mixed.
    /// </summary>
    public static IReadOnlyList<Document> Normalized(IReadOnlyList<Document> tabs) =>
        [.. tabs.Where(tab => tab.Pinned), .. tabs.Where(tab => !tab.Pinned)];

    /// <summary>The first and last index the tab at <paramref name="index"/> may move to: its group's.</summary>
    public static (int First, int Last) GroupRange(int index, IReadOnlyList<Document> tabs)
    {
        var pinnedCount = tabs.Count(tab => tab.Pinned);
        return tabs[index].Pinned ? (0, pinnedCount - 1) : (pinnedCount, tabs.Count - 1);
    }

    /// <summary>
    /// The tabs with the one at <paramref name="from"/> moved to <paramref name="to"/>, clamped to its group. The same order
    /// when it does not move.
    /// </summary>
    public static IReadOnlyList<Document> Moving(IReadOnlyList<Document> tabs, int from, int to)
    {
        var (first, last) = GroupRange(from, tabs);
        var target = Math.Clamp(to, first, last);
        if (target == from) return tabs;
        var result = tabs.ToList();
        result.RemoveAt(from);
        result.Insert(target, tabs[from]);
        return result;
    }

    /// <summary>
    /// The tabs with the one at <paramref name="index"/> pinned (moved to the end of the pinned group) or unpinned (moved to
    /// the start of the unpinned group). The same tabs when it already is.
    /// </summary>
    public static IReadOnlyList<Document> SettingPinned(IReadOnlyList<Document> tabs, int index, bool pinned)
    {
        if (tabs[index].Pinned == pinned) return tabs;
        var result = tabs.ToList();
        result.RemoveAt(index);
        // Without the tab, the pinned group ends at the first unpinned tab: the end of one, the start of the other.
        var boundary = result.FindIndex(tab => !tab.Pinned);
        result.Insert(boundary < 0 ? result.Count : boundary, tabs[index] with { Pinned = pinned });
        return result;
    }

    /// <summary>
    /// The index a dragged tab goes to for the cursor at <paramref name="cursorX"/>: its group's first index plus the number
    /// of the group's other tabs whose middle is left of the cursor. <paramref name="midXs"/> are the tabs' middles when the
    /// drag started (one per tab, in tab order), so the target never flips back and forth as tabs of different widths trade
    /// places.
    /// </summary>
    public static int DropIndex(int dragging, double cursorX, IReadOnlyList<double> midXs, IReadOnlyList<Document> tabs)
    {
        var (first, last) = GroupRange(dragging, tabs);
        return first + Enumerable.Range(first, last - first + 1).Count(i => i != dragging && midXs[i] < cursorX);
    }

    /// <summary>
    /// The index a new tab (never pinned) dropped with the cursor at <paramref name="cursorX"/> goes to: after the pinned
    /// tabs, plus the number of unpinned tabs whose middle is left of the cursor. <paramref name="midXs"/> are the tabs'
    /// middles, one per tab.
    /// </summary>
    public static int InsertionIndex(double cursorX, IReadOnlyList<double> midXs, IReadOnlyList<Document> tabs)
    {
        var pinnedCount = tabs.Count(tab => tab.Pinned);
        return pinnedCount + Enumerable.Range(pinnedCount, tabs.Count - pinnedCount).Count(i => midXs[i] < cursorX);
    }

    /// <summary>
    /// The index of the preview tab a new preview replaces in place: a preview that is not pinned, not in
    /// <paramref name="unsaved"/> and not in <paramref name="excluding"/> (previews already being replaced). Null when there
    /// is none (the new preview goes at the end).
    /// </summary>
    public static int? PreviewSlot(IReadOnlyList<Document> tabs, IReadOnlySet<Guid> unsaved, IReadOnlySet<Guid> excluding)
    {
        for (var i = 0; i < tabs.Count; i++)
            if (tabs[i].Preview && !tabs[i].Pinned && !unsaved.Contains(tabs[i].Id) && !excluding.Contains(tabs[i].Id)) return i;
        return null;
    }
}
