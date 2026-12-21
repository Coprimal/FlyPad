import CoreGraphics
import Testing

// App/Core is compiled into this hostless bundle, so its types are used directly.

/// A secondary display's visible frame (non-zero origin): x 100...1100, y 50...750.
private let visible = CGRect(x: 100, y: 50, width: 1000, height: 700)
private let buttonSize = CGSize(width: 40, height: 40)

@Suite struct EdgeSnapTests {
    @Test func aDropStaysWhereItIsKeptInsideTheScreen() {
        // y track: 66...694 (628 long), so y 380 is its middle.
        let middleRight = EdgeSnap.placement(droppedFrame: CGRect(x: 2000, y: 380, width: 40, height: 40), in: visible)
        #expect(middleRight == ButtonPlacement(xFraction: 1, yFraction: 0.5, edge: .top))
        #expect(EdgeSnap.buttonFrame(for: middleRight, buttonSize: buttonSize, in: visible)
            == CGRect(x: 1044, y: 380, width: 40, height: 40))

        let offBottomLeft = EdgeSnap.placement(droppedFrame: CGRect(x: 0, y: -100, width: 40, height: 40), in: visible)
        #expect(offBottomLeft == ButtonPlacement(xFraction: 0, yFraction: 0, edge: .bottom))
        #expect(EdgeSnap.buttonFrame(for: offBottomLeft, buttonSize: buttonSize, in: visible)
            == CGRect(x: 116, y: 66, width: 40, height: 40))
    }

    @Test func aButtonCanSitInTheDockStripAndStaysThere() {
        // The screen reaches 50 below `visible` (a Dock strip): y 0...800.
        let screen = CGRect(x: 100, y: 0, width: 1000, height: 800)
        let limit = EdgeSnap.buttonArea(screen: screen, visible: visible)
        #expect(limit == CGRect(x: 116, y: 16, width: 968, height: 718))

        let dropped = EdgeSnap.placement(droppedFrame: CGRect(x: 600, y: 20, width: 40, height: 40), in: visible,
                                         limit: limit)
        #expect(dropped.yFraction < 0)
        #expect(EdgeSnap.buttonFrame(for: dropped, buttonSize: buttonSize, in: visible, limit: limit)
            == CGRect(x: 600, y: 20, width: 40, height: 40))

        // Below the screen it is kept at the inset; the default placement is unchanged.
        let low = EdgeSnap.placement(droppedFrame: CGRect(x: 600, y: -90, width: 40, height: 40), in: visible,
                                     limit: limit)
        #expect(EdgeSnap.buttonFrame(for: low, buttonSize: buttonSize, in: visible, limit: limit).minY == 16)
        #expect(EdgeSnap.buttonFrame(for: .defaultPlacement, buttonSize: buttonSize, in: visible, limit: limit)
            == EdgeSnap.buttonFrame(for: .defaultPlacement, buttonSize: buttonSize, in: visible))
    }

    @Test func thePanelOpensTowardsTheScreensLargerHalf() {
        // Centre 400: a button at y 380 (centre 400) opens the panel below it, one at 300 above it.
        let upper = CGRect(x: 600, y: 380, width: 40, height: 40)
        #expect(EdgeSnap.edge(forButton: upper, in: visible) == .top)
        #expect(EdgeSnap.edge(forButton: CGRect(x: 600, y: 300, width: 40, height: 40), in: visible) == .bottom)

        // Below the button, capped by the room under it (380 - 8 - 66 = 306).
        let panel = EdgeSnap.panelFrame(size: CGSize(width: 520, height: 420), button: upper, edge: .top, in: visible)
        #expect(panel == CGRect(x: 360, y: 66, width: 520, height: 306))
    }

    @Test func aBottomRightButtonOpensThePanelAboveKeptOffTheRightEdge() {
        let button = EdgeSnap.buttonFrame(for: .defaultPlacement, buttonSize: buttonSize, in: visible)
        #expect(button == CGRect(x: 1044, y: 66, width: 40, height: 40))

        let panel = EdgeSnap.panelFrame(size: CGSize(width: 520, height: 420), button: button, edge: .bottom, in: visible)
        // The panel keeps 16 pt from the right edge (1100) instead of touching it.
        #expect(panel == CGRect(x: 564, y: 114, width: 520, height: 420))

        // Too small: grows to the minimum size, the bottom edge stays above the button.
        let small = EdgeSnap.panelFrame(size: CGSize(width: 100, height: 100), button: button, edge: .bottom, in: visible)
        #expect(small == CGRect(x: 724, y: 114, width: 360, height: 240))
    }

    @Test func aTopLeftButtonOpensThePanelBelowKeptOffTheLeftAndBottomEdges() {
        let button = EdgeSnap.buttonFrame(for: ButtonPlacement(xFraction: 0, yFraction: 1, edge: .top), buttonSize: buttonSize, in: visible)
        #expect(button == CGRect(x: 116, y: 694, width: 40, height: 40))

        // Too tall: the height is capped by the room below the button, the top edge stays below it.
        let panel = EdgeSnap.panelFrame(size: CGSize(width: 520, height: 2000), button: button, edge: .top, in: visible)
        #expect(panel == CGRect(x: 116, y: 66, width: 520, height: 620))
    }

    @Test func aLiveResizeKeepsTheButtonSideAndTheNonDraggedXEdgeFixed() {
        let button = EdgeSnap.buttonFrame(for: .defaultPlacement, buttonSize: buttonSize, in: visible)

        // Left edge dragged: the right edge stays at 1084, not re-centred on the button.
        let left = EdgeSnap.liveResizedPanelFrame(CGRect(x: 300, y: 114, width: 784, height: 420),
                                                  button: button, edge: .bottom, in: visible)
        #expect(left == CGRect(x: 300, y: 114, width: 784, height: 420))

        // Bottom-left corner dragged past the screen: cut 16 pt inside both sides, the bottom edge back above the button.
        let corner = EdgeSnap.liveResizedPanelFrame(CGRect(x: 50, y: 80, width: 1050, height: 500),
                                                    button: button, edge: .bottom, in: visible)
        #expect(corner == CGRect(x: 116, y: 114, width: 968, height: 500))
    }

    @Test func aSidebarGoesLeftOfAnEditorPartThatKeepsItsFrame() {
        let button = CGRect(x: 580, y: 66, width: 40, height: 40)
        let size = CGSize(width: 520, height: 420)
        let plain = EdgeSnap.panelFrame(size: size, button: button, edge: .bottom, in: visible)
        let panel = EdgeSnap.panelFrame(size: size, button: button, edge: .bottom, in: visible, sidebar: 200)
        #expect(plain == CGRect(x: 340, y: 114, width: 520, height: 420))
        #expect(panel == CGRect(x: 140, y: 114, width: 720, height: 420))
        // The editor part is the sidebar-less frame; the sidebar is the 200 pt left of it.
        #expect(panel.maxX == plain.maxX && panel.minX == plain.minX - 200)
    }

    @Test func nearTheLeftEdgeASidebarPanelStaysInsideAndGrowsRight() {
        let button = EdgeSnap.buttonFrame(for: ButtonPlacement(xFraction: 0, yFraction: 0, edge: .bottom),
                                          buttonSize: buttonSize, in: visible)
        let panel = EdgeSnap.panelFrame(size: CGSize(width: 520, height: 420), button: button, edge: .bottom,
                                        in: visible, sidebar: 200)
        // Kept 16 pt from the left edge (100), the editor part (316...836) pushed right of the button.
        #expect(panel == CGRect(x: 116, y: 114, width: 720, height: 420))
    }

    @Test func theMinimumWidthIncludesTheSidebar() {
        let button = EdgeSnap.buttonFrame(for: .defaultPlacement, buttonSize: buttonSize, in: visible)
        let small = EdgeSnap.panelFrame(size: CGSize(width: 100, height: 100), button: button, edge: .bottom,
                                        in: visible, sidebar: 200)
        #expect(small.width == 560)

        // A live resize cut to 184 pt by the right edge is shifted back in at 360 + 200.
        let cut = EdgeSnap.liveResizedPanelFrame(CGRect(x: 900, y: 114, width: 400, height: 420), button: button,
                                                 edge: .bottom, in: visible, sidebar: 200)
        #expect(cut == CGRect(x: 524, y: 114, width: 560, height: 420))
    }

    @Test func aButtonAtTheEditorMidXReopensTheSameSidebarFrame() {
        let moved = CGRect(x: 300, y: 114, width: 720, height: 420)
        let midX = EdgeSnap.editorMidX(moved, sidebar: 200)
        let button = CGRect(x: midX - 20, y: 66, width: 40, height: 40)
        #expect(EdgeSnap.panelFrame(size: CGSize(width: 520, height: 420), button: button, edge: .bottom,
                                    in: visible, sidebar: 200) == moved)
    }
}
