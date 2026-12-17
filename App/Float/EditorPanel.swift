// The editor panel: a floating, non-activating glass window anchored to the floating button.
import AppKit
import SwiftUI
import WebKit

/// What a press on the tab row starts (`EditorPanel.tabRowPress`).
enum TabRowPress: Equatable {
    /// The row's empty space or its buttons: a drag moves the panel.
    case panel
    /// A tab: a drag moves the tab among the others.
    case tab(UUID)
    /// Nothing (the tab being renamed: its text field takes the press).
    case none
}

/// A titled, resizable, non-activating panel with its title and traffic lights hidden: it takes the keyboard without
/// activating FlyPad, floats over other apps (also full-screen ones) and opens on the active Space. AppKit never moves
/// it (`isMovable = false`): `PanelController` places it at the button, and a drag on the tab row's empty space or
/// buttons moves it (with the button) through `onMoveStart` / `onMove` / `onMoveEnd`; a drag on a tab reorders the
/// tabs through `onTabDragStart` / `onTabDrag` / `onTabDragEnd`. During a live resize every frame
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
    /// A press on the tab row moved `moveSlop` or more: the panel follows the cursor from now on.
    var onMoveStart: (() -> Void)?
    /// The cursor's offset from the press, in screen points.
    var onMove: ((CGVector) -> Void)?
    /// The press that moved the panel was released.
    var onMoveEnd: (() -> Void)?
    /// What a press at a point of the tab row starts; the point is in the content view, y down (SwiftUI's global
    /// space). Nil: every press there moves the panel.
    var tabRowPress: ((CGPoint) -> TabRowPress)?
    /// A press on a tab moved `moveSlop` or more: the tab follows the cursor among the others from now on.
    var onTabDragStart: ((UUID) -> Void)?
    /// The cursor's x in the window during a tab drag.
    var onTabDrag: ((CGFloat) -> Void)?
    /// The press that moved a tab was released.
    var onTabDragEnd: (() -> Void)?
    /// A middle-button click (press and release) on a tab: closes it, as in browsers.
    var onTabMiddleClick: ((UUID) -> Void)?
    /// Files dragged from another app over the tab row: the cursor's x in the content view (SwiftUI's global space).
    /// The hidden title bar lies over the row, so these drags reach the window, never the SwiftUI views under it.
    var onTabRowFileDrag: ((CGFloat) -> Void)?
    /// The file drag left the tab row, or ended.
    var onTabRowFileDragEnd: (() -> Void)?
    /// Files dropped on the tab row.
    var onTabRowFileDrop: (([URL]) -> Void)?

    /// Movement under this, in points, between press and release keeps a press on the tab row a click.
    static let moveSlop: CGFloat = 3
    /// The cursor at a press on the tab row, in screen coordinates; nil for any other press.
    private var movePress: CGPoint?
    private var moving = false
    /// The pressed tab and the press in window coordinates; nil for any other press.
    private var tabPress: (id: UUID, location: CGPoint)?
    private var draggingTab = false
    /// The tab under a middle-button press; nil for any other press.
    private var middlePress: UUID?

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
        // Files dropped on the tab row; the editor's web view takes its own.
        registerForDraggedTypes([.fileURL])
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
    ///
    /// A press on a tab that moves `moveSlop` or more drags the tab among the others (`onTabDrag`); a press on the
    /// rest of the tab row (its empty space and buttons) moves the panel (`onMove`). Either way the drag events never
    /// reach the row, and the release reaches it far outside, so the tab or button that took the press cancels
    /// instead of acting. The row's top and side insets are not part of it: the resize border lies there, and a press
    /// on it resizes (also never moved while a live resize runs).
    override func sendEvent(_ event: NSEvent) {
        switch event.type {
        case .leftMouseDown:
            if event.clickCount >= 2, isInTabRowInset(event.locationInWindow) {
                onResetSize?()
                return
            }
            movePress = nil
            tabPress = nil
            moving = false
            draggingTab = false
            if isInTabRow(event.locationInWindow) {
                switch tabRowPress?(contentPoint(event.locationInWindow)) ?? .panel {
                case .panel: movePress = NSEvent.mouseLocation
                case .tab(let id): tabPress = (id, event.locationInWindow)
                case .none: break
                }
            }
        case .leftMouseDragged:
            if let press = tabPress, !inLiveResize {
                let location = event.locationInWindow
                if !draggingTab, hypot(location.x - press.location.x, location.y - press.location.y) >= Self.moveSlop {
                    draggingTab = true
                    onTabDragStart?(press.id)
                }
                if draggingTab {
                    onTabDrag?(location.x)
                    return
                }
            }
            if let press = movePress, !inLiveResize {
                let mouse = NSEvent.mouseLocation
                let offset = CGVector(dx: mouse.x - press.x, dy: mouse.y - press.y)
                if !moving, hypot(offset.dx, offset.dy) >= Self.moveSlop {
                    moving = true
                    onMoveStart?()
                }
                if moving {
                    onMove?(offset)
                    return
                }
            }
        case .leftMouseUp:
            movePress = nil
            tabPress = nil
            if moving || draggingTab {
                if moving {
                    moving = false
                    onMoveEnd?()
                } else {
                    draggingTab = false
                    onTabDragEnd?()
                }
                if let cancel = NSEvent.mouseEvent(
                    with: .leftMouseUp, location: CGPoint(x: -10_000, y: -10_000), modifierFlags: event.modifierFlags,
                    timestamp: event.timestamp, windowNumber: event.windowNumber, context: nil,
                    eventNumber: event.eventNumber, clickCount: event.clickCount, pressure: 0) {
                    super.sendEvent(cancel)
                }
                return
            }
        case .otherMouseDown where event.buttonNumber == 2:
            middlePress = tab(at: event.locationInWindow)
        case .otherMouseUp where event.buttonNumber == 2:
            if let id = middlePress, tab(at: event.locationInWindow) == id { onTabMiddleClick?(id) }
            middlePress = nil
        default:
            break
        }
        super.sendEvent(event)
    }

    /// On the tab row itself: under its top inset, inside its side insets, above the hairline under it
    /// (`PanelRootView.tabRowInsets`). The insets along the panel's edges stay the resize border's.
    private func isInTabRow(_ point: CGPoint) -> Bool {
        let insets = PanelRootView.tabRowInsets
        return point.y >= frame.height - PanelRootView.tabRowBandHeight && point.y < frame.height - insets.top
            && point.x >= insets.leading && point.x <= frame.width - insets.trailing
    }

    /// The tab at a window point on the tab row, if any.
    private func tab(at point: CGPoint) -> UUID? {
        guard isInTabRow(point), case .tab(let id) = tabRowPress?(contentPoint(point)) else { return nil }
        return id
    }

    /// A window point (y up) in the content view's space with y down, where SwiftUI's global frames are: the content
    /// view fills the panel (full-size content, hidden title bar).
    private func contentPoint(_ point: CGPoint) -> CGPoint {
        CGPoint(x: point.x, y: (contentView?.bounds.height ?? frame.height) - point.y)
    }

    /// In the hidden title bar, and above the tab row or beside it (`PanelRootView.tabRowInsets`).
    private func isInTabRowInset(_ point: CGPoint) -> Bool {
        let insets = PanelRootView.tabRowInsets
        return point.y >= contentLayoutRect.maxY
            && (point.y >= frame.height - insets.top || point.x < insets.leading
                || point.x > frame.width - insets.trailing)
    }

    // MARK: Files dropped on the tab row

    private static let fileURLsOnly: [NSPasteboard.ReadingOptionKey: Any] = [.urlReadingFileURLsOnly: true]

    @objc func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation { tabRowFileDrag(sender) }

    @objc func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation { tabRowFileDrag(sender) }

    @objc func draggingExited(_ sender: NSDraggingInfo?) { onTabRowFileDragEnd?() }

    /// A drag cancelled over the row (Esc) gets no exit: the line goes here too.
    @objc func draggingEnded(_ sender: NSDraggingInfo) { onTabRowFileDragEnd?() }

    @objc func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let urls = sender.draggingPasteboard.readObjects(forClasses: [NSURL.self], options: Self.fileURLsOnly)
            as? [URL] ?? []
        guard isInTabRow(sender.draggingLocation), !urls.isEmpty else {
            onTabRowFileDragEnd?()
            return false
        }
        onTabRowFileDrop?(urls)
        return true
    }

    /// Copy over the tab row when the drag carries files (the model marks where their tabs open); nothing elsewhere.
    private func tabRowFileDrag(_ sender: NSDraggingInfo) -> NSDragOperation {
        guard isInTabRow(sender.draggingLocation),
              sender.draggingPasteboard.canReadObject(forClasses: [NSURL.self], options: Self.fileURLsOnly) else {
            onTabRowFileDragEnd?()
            return []
        }
        onTabRowFileDrag?(contentPoint(sender.draggingLocation).x)
        return .copy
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
