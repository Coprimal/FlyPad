// The tab order rules: pinned tabs first, moves and pins inside those groups. Pure Foundation/CoreGraphics (compiled
// into the test target).
import CoreGraphics
import Foundation

/// Where tabs go when they are pinned, unpinned or dragged. Pinned tabs always sit first; a tab moves only within its
/// own group (pinned or not).
enum TabOrder {
    /// The pinned tabs first, each group in its current order. For a restored session, which an older build (or a
    /// hand edit) may have mixed.
    static func normalized(_ tabs: [Document]) -> [Document] {
        tabs.filter(\.pinned) + tabs.filter { !$0.pinned }
    }

    /// The indices the tab at `index` may move to: its group's.
    static func groupRange(of index: Int, in tabs: [Document]) -> ClosedRange<Int> {
        let pinnedCount = tabs.filter(\.pinned).count
        return tabs[index].pinned ? 0...(pinnedCount - 1) : pinnedCount...(tabs.count - 1)
    }

    /// The tabs with the one at `from` moved to `to`, clamped to its group. The same order when it does not move.
    static func moving(_ tabs: [Document], from: Int, to: Int) -> [Document] {
        let range = groupRange(of: from, in: tabs)
        let target = min(max(to, range.lowerBound), range.upperBound)
        guard target != from else { return tabs }
        var result = tabs
        let tab = result.remove(at: from)
        result.insert(tab, at: target)
        return result
    }

    /// The tabs with the one at `index` pinned (moved to the end of the pinned group) or unpinned (moved to the start
    /// of the unpinned group). The same tabs when it already is.
    static func settingPinned(_ tabs: [Document], at index: Int, _ pinned: Bool) -> [Document] {
        guard tabs[index].pinned != pinned else { return tabs }
        var result = tabs
        var tab = result.remove(at: index)
        tab.pinned = pinned
        // Without the tab, the pinned group ends at the first unpinned tab: the end of one, the start of the other.
        let boundary = result.firstIndex { !$0.pinned } ?? result.count
        result.insert(tab, at: boundary)
        return result
    }

    /// The index a dragged tab goes to for the cursor at `x`: its group's first index plus the number of the group's
    /// other tabs whose middle is left of the cursor. `midXs` are the tabs' middles when the drag started (one per tab,
    /// in tab order), so the target never flips back and forth as tabs of different widths trade places.
    static func dropIndex(dragging index: Int, cursorX x: CGFloat, midXs: [CGFloat], tabs: [Document]) -> Int {
        let range = groupRange(of: index, in: tabs)
        let before = range.filter { $0 != index && midXs[$0] < x }.count
        return range.lowerBound + before
    }

    /// The index a new tab (never pinned) dropped with the cursor at `x` goes to: after the pinned tabs, plus the
    /// number of unpinned tabs whose middle is left of the cursor. `midXs` are the tabs' middles, one per tab.
    static func insertionIndex(cursorX x: CGFloat, midXs: [CGFloat], tabs: [Document]) -> Int {
        let pinnedCount = tabs.filter(\.pinned).count
        return pinnedCount + (pinnedCount..<tabs.count).filter { midXs[$0] < x }.count
    }

    /// The index of the preview tab a new preview replaces in place: a preview that is not pinned, not in `unsaved`
    /// and not in `excluding` (previews already being replaced). Nil when there is none (the new preview goes at the
    /// end).
    static func previewSlot(tabs: [Document], unsaved: Set<UUID>, excluding: Set<UUID>) -> Int? {
        tabs.firstIndex { $0.preview && !$0.pinned && !unsaved.contains($0.id) && !excluding.contains($0.id) }
    }
}
