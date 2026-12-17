import CoreGraphics

/// The screen edge the floating button sits on.
enum ButtonEdge: String, Codable, Sendable {
    case top
    case bottom
}

/// Where the floating button sits on one display: its edge and its x position along that edge,
/// 0 at the left end of the track and 1 at the right end.
struct ButtonPlacement: Equatable, Codable, Sendable {
    var edge: ButtonEdge
    var xFraction: CGFloat

    /// Bottom-right.
    static let defaultPlacement = ButtonPlacement(edge: .bottom, xFraction: 1)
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

    /// The button's frame for `placement`, with the x fraction clamped to 0...1.
    static func buttonFrame(for placement: ButtonPlacement, buttonSize: CGSize, in visible: CGRect) -> CGRect {
        let track = xTrack(buttonWidth: buttonSize.width, in: visible)
        let fraction = min(max(placement.xFraction, 0), 1)
        let x = track.minX + fraction * track.length
        let y = switch placement.edge {
        case .bottom: visible.minY + screenInset
        case .top: visible.maxY - screenInset - buttonSize.height
        }
        return CGRect(x: x, y: y, width: buttonSize.width, height: buttonSize.height)
    }

    /// The placement for a button dropped at `frame`: the nearer of the top and bottom edges, and the
    /// x fraction of the frame along the track (clamped to 0...1).
    static func snap(droppedFrame frame: CGRect, in visible: CGRect) -> ButtonPlacement {
        let edge: ButtonEdge = frame.midY >= visible.midY ? .top : .bottom
        let track = xTrack(buttonWidth: frame.width, in: visible)
        let fraction = track.length > 0 ? (frame.minX - track.minX) / track.length : 0
        return ButtonPlacement(edge: edge, xFraction: min(max(fraction, 0), 1))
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

    /// The span the button's left edge can move along.
    private static func xTrack(buttonWidth: CGFloat, in visible: CGRect) -> (minX: CGFloat, length: CGFloat) {
        let minX = visible.minX + screenInset
        let maxX = visible.maxX - screenInset - buttonWidth
        return (minX, max(maxX - minX, 0))
    }
}
