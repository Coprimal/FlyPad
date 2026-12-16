// The editor panel: a floating, non-activating glass window anchored to the floating button.
import AppKit
import SwiftUI
import WebKit

/// A titled, resizable, non-activating panel with its title and traffic lights hidden: it takes the keyboard without
/// activating FlyPad, floats over other apps (also full-screen ones) and opens on the active Space. It never moves
/// on its own (`isMovable = false`): `PanelController` places it at the button. During a live resize every frame
/// AppKit proposes goes through `liveResizeFrame`, which keeps the button-side edge anchored.
@MainActor
final class EditorPanel: NSPanel {
    /// Esc on the panel outside the editor web view (closes it, pinned or not). The web view's own Esc never calls
    /// it: the page posts `escape` itself when no editor menu, picker or tooltip used the key.
    var onEscape: (() -> Void)?
    /// A double-click on the top strip (the hidden title bar).
    var onResetSize: (() -> Void)?
    /// Maps the frame AppKit proposes during a live resize to the frame to use.
    var liveResizeFrame: ((CGRect) -> CGRect)?

    init() {
        super.init(
            contentRect: CGRect(origin: .zero, size: EdgeSnap.defaultPanelSize),
            styleMask: [.nonactivatingPanel, .titled, .resizable, .fullSizeContentView],
            backing: .buffered, defer: false)
        isFloatingPanel = true
        // After `isFloatingPanel`, which sets its own level.
        level = .floating
        // `.stationary`: "click wallpaper to reveal desktop" would slide the pinned panel off to the screen edge.
        collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .stationary]
        titleVisibility = .hidden
        titlebarAppearsTransparent = true
        for button in [NSWindow.ButtonType.closeButton, .miniaturizeButton, .zoomButton] {
            standardWindowButton(button)?.isHidden = true
        }
        // The app is rarely active: NSPanel's default would hide the panel whenever another app is.
        hidesOnDeactivate = false
        isReleasedWhenClosed = false
        // Neither by its background nor by its transparent title strip.
        isMovableByWindowBackground = false
        isMovable = false
        isOpaque = false
        backgroundColor = .clear
        // A click reacts first: no fade on show or hide.
        animationBehavior = .none
        minSize = EdgeSnap.minPanelSize
    }

    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }

    /// Shows `content` over the window glass, filling the panel (title strip included).
    func setContent<Content: View>(_ content: Content) {
        let root = ZStack {
            WindowGlass().ignoresSafeArea()
            content
        }
        let hosting = GlassHostingView(rootView: AnyView(root))
        // The panel's size is the user's (and EdgeSnap's), never the SwiftUI content's.
        hosting.sizingOptions = []
        contentView = hosting
    }

    override func setFrame(_ frameRect: NSRect, display flag: Bool) {
        let frame = inLiveResize ? liveResizeFrame?(frameRect) ?? frameRect : frameRect
        super.setFrame(frame, display: flag)
    }

    /// A double-click on the top strip resets the size; it never reaches the title bar (no zoom or minimise).
    override func sendEvent(_ event: NSEvent) {
        if event.type == .leftMouseDown, event.clickCount == 2,
           event.locationInWindow.y >= contentLayoutRect.maxY {
            onResetSize?()
            return
        }
        super.sendEvent(event)
    }

    /// Esc that no view handled. The web view passes up every Esc its page did not prevent, also one that closed the
    /// language picker: with the focus in the web view the page owns Esc (it posts `escape` itself), so the key is
    /// swallowed here, without `super`'s beep.
    override func cancelOperation(_ sender: Any?) {
        if !webViewHasFocus { onEscape?() }
    }

    override func keyDown(with event: NSEvent) {
        if event.keyCode == 53 {
            if !webViewHasFocus { onEscape?() }
        } else {
            super.keyDown(with: event)
        }
    }

    /// Whether the first responder is a `WKWebView` or a view inside one.
    private var webViewHasFocus: Bool {
        var view = firstResponder as? NSView
        while let current = view {
            if current is WKWebView { return true }
            view = current.superview
        }
        return false
    }
}

/// Hosts the panel's SwiftUI content and keeps the window glass's material active: `WindowGlass` follows the window's
/// active state, and FlyPad is rarely active, so the glass would draw flat.
private final class GlassHostingView: NSHostingView<AnyView> {
    private weak var glass: NSVisualEffectView?

    override func layout() {
        super.layout()
        if glass?.superview == nil {
            glass = Self.firstEffectView(in: self)
        }
        if let glass, glass.state != .active {
            glass.state = .active
        }
    }

    /// The first `NSVisualEffectView` under `view`, breadth-first (the glass is the bottom layer).
    private static func firstEffectView(in view: NSView) -> NSVisualEffectView? {
        var queue = view.subviews[...]
        while let next = queue.popFirst() {
            if let effect = next as? NSVisualEffectView { return effect }
            queue.append(contentsOf: next.subviews)
        }
        return nil
    }
}
