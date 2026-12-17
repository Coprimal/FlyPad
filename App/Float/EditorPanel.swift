// The editor panel: a floating, non-activating glass window anchored to the floating button.
import AppKit
import SwiftUI
import WebKit

/// A titled, resizable, non-activating panel with its title and traffic lights hidden: it takes the keyboard without
/// activating FlyPad, floats over other apps (also full-screen ones) and opens on the active Space. It never moves
/// on its own (`isMovable = false`): `PanelController` places it at the button. During a live resize every frame
/// AppKit proposes goes through `liveResizeFrame`, which keeps the button-side edge anchored. The content runs up to
/// the top edge, over the hidden title bar; a double-click there never zooms, minimises or expands the panel.
@MainActor
final class EditorPanel: NSPanel {
    /// Esc on the panel outside the editor web view (closes it, pinned or not). The web view's own Esc never calls
    /// it: the page posts `escape` itself when no editor menu, picker or tooltip used the key.
    var onEscape: (() -> Void)?
    /// A double-click on the tab row's top or side inset (`sendEvent`).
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

    /// Never below `.floating`: when an app-modal alert ends (the shortcut recorder's "already used" alert), AppKit
    /// puts the panel back at the normal level, under other apps' windows.
    override var level: NSWindow.Level {
        get { super.level }
        set {
            if newValue.rawValue < NSWindow.Level.floating.rawValue {
                #if DEBUG
                Log.panel.notice("panel level kept floating asked=\(newValue.rawValue)")
                #endif
                super.level = .floating
            } else {
                super.level = newValue
            }
        }
    }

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

    /// A double-click on the tab row's top or side inset resets the size and goes no further: there AppKit would take
    /// it as a double-click on the resize border (or the hidden title bar) and grow the panel to the screen's edges.
    /// The rest of the row gets it (`PanelRootView`): a tab, a button, or the empty space, which resets the size too.
    override func sendEvent(_ event: NSEvent) {
        if event.type == .leftMouseDown, event.clickCount >= 2, isInTabRowInset(event.locationInWindow) {
            onResetSize?()
            return
        }
        super.sendEvent(event)
    }

    /// In the hidden title bar, and above the tab row or beside it (`PanelRootView.tabRowInsets`).
    private func isInTabRowInset(_ point: CGPoint) -> Bool {
        let insets = PanelRootView.tabRowInsets
        return point.y >= contentLayoutRect.maxY
            && (point.y >= frame.height - insets.top || point.x < insets.leading
                || point.x > frame.width - insets.trailing)
    }

    /// The hidden title bar's double-click action (the user's "Double-click a window's title bar" setting) does
    /// nothing: the tab row sits over it, and its double-click resets the size instead (`PanelRootView`).
    override func zoom(_ sender: Any?) {
        #if DEBUG
        Log.panel.notice("panel zoom ignored")
        #endif
    }

    override func miniaturize(_ sender: Any?) {
        #if DEBUG
        Log.panel.notice("panel miniaturize ignored")
        #endif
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
