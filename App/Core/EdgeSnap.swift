import CoreGraphics

/// The button's side of the panel: `.bottom` opens the panel above the button, `.top` below it.
enum ButtonEdge: String, Codable, Sendable {
    case top
    case bottom
}

/// Where the floating button sits on one display, anywhere on it: its x and y positions along the visible frame,
/// 0 at the left (bottom) end of the track and 1 at the right (top) end, and its side of the panel.
struct ButtonPlacement: Equatable, Codable, Sendable {
    var xFraction: CGFloat
    var yFraction: CGFloat
    var edge: ButtonEdge

    /// Bottom-right.
    static let defaultPlacement = ButtonPlacement(xFraction: 1, yFraction: 0, edge: .bottom)
}

/// Pure placement math for the floating button and its panel. All rects are in AppKit screen
/// coordinates (y grows upward) and `visible` is the screen's `visibleFrame` (above the Dock, below
/// the menu bar), which may have a non-zero or negative origin on secondary displays.
enum EdgeSnap {
    /// Distance from the visible frame's edges that the button and the panel keep.
    static let screenInset: CGFloat = 16
    /// Space between the button and the panel.
    static let panelGap: CGFloat = 8
    /// Smallest panel size.
    static let minPanelSize = CGSize(width: 360, height: 240)
    /// The panel's size until the user resizes it, and after a double-click on the empty part of its tab row.
    static let defaultPanelSize = CGSize(width: 520, height: 420)

    /// The button's frame for `placement`, with both fractions clamped to 0...1.
    static func buttonFrame(for placement: ButtonPlacement, buttonSize: CGSize, in visible: CGRect) -> CGRect {
        let xTrack = track(min: visible.minX, max: visible.maxX, length: buttonSize.width)
        let yTrack = track(min: visible.minY, max: visible.maxY, length: buttonSize.height)
        let x = xTrack.start + min(max(placement.xFraction, 0), 1) * xTrack.length
        let y = yTrack.start + min(max(placement.yFraction, 0), 1) * yTrack.length
        return CGRect(x: x, y: y, width: buttonSize.width, height: buttonSize.height)
    }

    /// The placement for a button dropped at `frame`: where it is, kept `screenInset` inside `visible`, on `edge` (when
    /// nil, the side `edge(forButton:in:)` gives).
    static func placement(droppedFrame frame: CGRect, in visible: CGRect, edge: ButtonEdge? = nil) -> ButtonPlacement {
        let xTrack = track(min: visible.minX, max: visible.maxX, length: frame.width)
        let yTrack = track(min: visible.minY, max: visible.maxY, length: frame.height)
        let x = xTrack.length > 0 ? (frame.minX - xTrack.start) / xTrack.length : 0
        let y = yTrack.length > 0 ? (frame.minY - yTrack.start) / yTrack.length : 0
        return ButtonPlacement(xFraction: min(max(x, 0), 1), yFraction: min(max(y, 0), 1),
                               edge: edge ?? Self.edge(forButton: frame, in: visible))
    }

    /// The button's side of the panel for a button at `button`: the panel opens towards the screen's larger half.
    static func edge(forButton button: CGRect, in visible: CGRect) -> ButtonEdge {
        button.midY >= visible.midY ? .top : .bottom
    }

    /// The button's side of a panel moved to `panel`: the side facing the nearer screen edge (above the panel in the
    /// upper half, below it in the lower half), or the other one when only that one has room for a button of
    /// `buttonHeight` inside `visible`, `screenInset` from its edges. So the panel opens where it was dropped.
    static func edge(forPanel panel: CGRect, buttonHeight: CGFloat, in visible: CGRect) -> ButtonEdge {
        let area = visible.insetBy(dx: screenInset, dy: screenInset)
        let fitsAbove = panel.maxY + panelGap + buttonHeight <= area.maxY
        let fitsBelow = panel.minY - panelGap - buttonHeight >= area.minY
        let above = panel.midY > visible.midY ? fitsAbove || !fitsBelow : fitsAbove && !fitsBelow
        return above ? .top : .bottom
    }

    /// The panel's frame for a wanted `size`, anchored to `button` on `edge`: it opens upward from a
    /// bottom button and downward from a top one, centred on the button's x, and stays inside
    /// `visible`, `screenInset` from its edges. The size is clamped to at least `minPanelSize`, at most
    /// that inset width and the height left beyond the button (so the panel never covers it). Used on open.
    static func panelFrame(size: CGSize, button: CGRect, edge: ButtonEdge, in visible: CGRect) -> CGRect {
        let area = panelArea(visible)
        let width = min(max(size.width, minPanelSize.width), area.width)
        let x = min(max(button.midX - width / 2, area.minX), area.maxX - width)
        let (y, height) = anchoredSpan(height: size.height, button: button, edge: edge, in: visible)
        return CGRect(x: x, y: y, width: width, height: height)
    }

    /// The panel's frame during a live resize, from the frame AppKit `proposed` for the drag: the
    /// button-side edge goes back to its anchor (so a drag of that edge grows the far one instead),
    /// the height is clamped as in `panelFrame`, and the x edges stay where AppKit put them (the
    /// non-dragged one fixed, not re-centred on the button), cut `screenInset` inside the visible frame's
    /// sides. A panel left narrower than `minPanelSize` by that cut (only one pushed off-screen) is shifted back in.
    static func liveResizedPanelFrame(_ proposed: CGRect, button: CGRect, edge: ButtonEdge,
                                      in visible: CGRect) -> CGRect {
        let area = panelArea(visible)
        var minX = max(proposed.minX, area.minX)
        var maxX = min(proposed.maxX, area.maxX)
        if maxX - minX < minPanelSize.width {
            let width = min(minPanelSize.width, area.width)
            minX = min(max(proposed.minX, area.minX), area.maxX - width)
            maxX = minX + width
        }
        let (y, height) = anchoredSpan(height: proposed.height, button: button, edge: edge, in: visible)
        return CGRect(x: minX, y: y, width: maxX - minX, height: height)
    }

    /// The panel's y and height for a wanted `height`: at least `minPanelSize.height`, at most the room
    /// beyond the button and the visible height, starting `panelGap` past the button, `screenInset`
    /// inside `visible`.
    private static func anchoredSpan(height wanted: CGFloat, button: CGRect, edge: ButtonEdge,
                                     in visible: CGRect) -> (y: CGFloat, height: CGFloat) {
        let area = panelArea(visible)
        let room = switch edge {
        case .bottom: area.maxY - (button.maxY + panelGap)
        case .top: (button.minY - panelGap) - area.minY
        }
        let height = min(max(wanted, minPanelSize.height), max(room, minPanelSize.height), area.height)
        let anchoredY = switch edge {
        case .bottom: button.maxY + panelGap
        case .top: button.minY - panelGap - height
        }
        return (min(max(anchoredY, area.minY), area.maxY - height), height)
    }

    /// The part of `visible` the panel stays in: `screenInset` from each edge, or all of it on a
    /// display too small for the inset and `minPanelSize`.
    private static func panelArea(_ visible: CGRect) -> CGRect {
        let area = visible.insetBy(dx: screenInset, dy: screenInset)
        return area.width >= minPanelSize.width && area.height >= minPanelSize.height ? area : visible
    }

    /// The span the button's left (bottom) edge can move along, between `min` and `max`.
    private static func track(min: CGFloat, max: CGFloat, length: CGFloat) -> (start: CGFloat, length: CGFloat) {
        let low = min + screenInset
        let high = max - screenInset - length
        return (low, Swift.max(high - low, 0))
    }
}
