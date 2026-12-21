import CoreGraphics
import Foundation
import Testing

@Suite struct TabOrderTests {
    /// Tabs named by letter; an uppercase letter is pinned.
    private func tabs(_ names: String) -> [Document] {
        names.map { Document(kind: .scratch, title: $0.lowercased(), pinned: $0.isUppercase) }
    }

    private func names(_ tabs: [Document]) -> String {
        String(tabs.map { Character($0.pinned ? $0.title.uppercased() : $0.title) })
    }

    @Test func normalizedPutsPinnedFirstKeepingEachGroupsOrder() {
        #expect(names(TabOrder.normalized(tabs("aBcDe"))) == "BDace")
    }

    @Test func pinningMovesToTheEndOfThePinnedGroup() {
        #expect(names(TabOrder.settingPinned(tabs("ABcde"), at: 3, true)) == "ABDce")
        #expect(names(TabOrder.settingPinned(tabs("abc"), at: 2, true)) == "Cab")
    }

    @Test func unpinningMovesToTheStartOfTheUnpinnedGroup() {
        #expect(names(TabOrder.settingPinned(tabs("ABCde"), at: 0, false)) == "BCade")
        #expect(names(TabOrder.settingPinned(tabs("AB"), at: 1, false)) == "Ab")
    }

    @Test func movesStayInsideTheirGroup() {
        // An unpinned tab never goes before the pinned ones, a pinned one never after them.
        #expect(names(TabOrder.moving(tabs("ABcde"), from: 4, to: 0)) == "ABecd")
        #expect(names(TabOrder.moving(tabs("ABcde"), from: 0, to: 4)) == "BAcde")
        #expect(names(TabOrder.moving(tabs("ABcde"), from: 2, to: 3)) == "ABdce")
    }

    @Test func dropIndexCountsTheGroupsOtherTabsLeftOfTheCursor() {
        let order = tabs("Abcd")
        let midXs: [CGFloat] = [10, 30, 50, 70]
        // Dragging b (index 1).
        #expect(TabOrder.dropIndex(dragging: 1, cursorX: 5, midXs: midXs, tabs: order) == 1)
        #expect(TabOrder.dropIndex(dragging: 1, cursorX: 55, midXs: midXs, tabs: order) == 2)
        #expect(TabOrder.dropIndex(dragging: 1, cursorX: 90, midXs: midXs, tabs: order) == 3)
        // The pinned tab stays in its group of one.
        #expect(TabOrder.dropIndex(dragging: 0, cursorX: 90, midXs: midXs, tabs: order) == 0)
    }

    @Test func thePreviewSlotIsThePreviewTab() {
        let order = [Document(kind: .scratch), Document(kind: .file, path: "/r/a.md", preview: true),
                     Document(kind: .scratch)]
        #expect(TabOrder.previewSlot(tabs: order, unsaved: [], excluding: []) == 1)
    }

    @Test func anUnsavedPinnedOrReplacingPreviewIsNeverTheSlot() {
        let preview = Document(kind: .file, path: "/r/a.md", preview: true)
        let order = [Document(kind: .scratch), preview]
        #expect(TabOrder.previewSlot(tabs: order, unsaved: [preview.id], excluding: []) == nil)
        #expect(TabOrder.previewSlot(tabs: order, unsaved: [], excluding: [preview.id]) == nil)
        let pinned = Document(kind: .file, path: "/r/a.md", pinned: true, preview: true)
        #expect(TabOrder.previewSlot(tabs: [pinned], unsaved: [], excluding: []) == nil)
    }
}
