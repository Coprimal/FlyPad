// Shows and hides the editor panel at the floating button, keeps its size and pin state, and closes it on a click
// outside.
import AppKit
import os

/// Owns the editor panel. `show()` anchors it to the button (above a bottom button, below a top one) at the saved
/// size; `hide()` orders it out. While it is shown, and only then, a global mouse monitor hides it on a click in
/// another app (a press and release outside the panel and the button that moved under `clickSlop`, so a drag from
/// Finder towards the panel keeps it open), unless it is pinned. Esc closes it even when pinned.
@MainActor
final class PanelController: NSObject, NSWindowDelegate {
    /// Movement under this, in points, between press and release counts as a click outside.
    static let clickSlop: CGFloat = 4

    /// Debug: order the panel front without making it key, so host checks never take the keyboard.
    var showsWithoutKey = false

    /// Whether a click outside keeps the panel open; saved.
    var isPinned: Bool {
        get { Preferences.panelPinned }
        set { Preferences.panelPinned = newValue }
    }

    var isVisible: Bool { panel.isVisible }

    /// The editor in the panel: its web view is created on the first show and released a while after a hide.
    let editor = PanelEditorModel()

    private let button: FloatingButton
    private let panel = EditorPanel()
    private var mouseMonitor: Any?
    /// Where the current outside press started, in screen coordinates.
    private var outsidePress: CGPoint?

    init(button: FloatingButton, updater: Updater) {
        self.button = button
        super.init()
        panel.delegate = self
        panel.onEscape = { [weak self] in self?.handleEscape() }
        editor.onEscape = { [weak self] in self?.handleEscape() }
        let resetSize: () -> Void = { [weak self] in self?.resetSize() }
        panel.setContent(PanelRootView(model: editor, updater: updater, onResetSize: resetSize))
        panel.onResetSize = resetSize
        panel.liveResizeFrame = { [weak self] proposed in
            guard let self else { return proposed }
            return EdgeSnap.liveResizedPanelFrame(proposed, button: self.button.frame, edge: self.button.edge,
                                                  in: self.button.visibleFrame)
        }
    }

    func toggle() {
        if panel.isVisible { hide() } else { show() }
    }

    /// Opens the panel anchored to the button at the saved size (the default one when none is saved).
    func show() {
        let visible = button.visibleFrame
        let frame = EdgeSnap.panelFrame(size: Preferences.panelSize ?? EdgeSnap.defaultPanelSize,
                                        button: button.frame, edge: button.edge, in: visible)
        // The largest anchored frame: the visible width, the room beyond the button. AppKit stops a resize there.
        panel.maxSize = EdgeSnap.panelFrame(size: visible.size, button: button.frame, edge: button.edge,
                                            in: visible).size
        // Before ordering in: the placeholder card shows in the first frame when the editor is not ready.
        editor.panelWillShow(focus: !showsWithoutKey)
        panel.setFrame(frame, display: true)
        if showsWithoutKey {
            panel.orderFrontRegardless()
        } else {
            panel.makeKeyAndOrderFront(nil)
        }
        addMouseMonitor()
        Log.panel.notice("panel shown frame=\(NSStringFromRect(frame), privacy: .public)")
    }

    /// The Settings tab, in the panel (status menu "Settings…", Debug's `settings`): activated before the panel
    /// shows, so it is the tab the show waits for.
    func showSettings() {
        editor.openSettings()
        if !panel.isVisible { show() }
    }

    /// Orders the panel out and drops the mouse monitor. Does nothing while it is hidden.
    func hide() {
        removeMouseMonitor()
        guard panel.isVisible else { return }
        panel.orderOut(nil)
        editor.panelDidHide()
        Log.panel.notice("panel hidden")
    }

    /// Esc (on the panel, or the editor's `escape` message): closes the panel, pinned or not.
    func handleEscape() {
        #if DEBUG
        Log.panel.notice("panel escape")
        #endif
        hide()
    }

    /// Back to the default size, anchored to the button; the saved size is dropped.
    private func resetSize() {
        Preferences.panelSize = nil
        let frame = EdgeSnap.panelFrame(size: EdgeSnap.defaultPanelSize, button: button.frame, edge: button.edge,
                                        in: button.visibleFrame)
        panel.setFrame(frame, display: true)
        Log.panel.notice("panel size reset frame=\(NSStringFromRect(frame), privacy: .public)")
    }

    // MARK: Live resize

    /// Safety net if AppKit ever resizes without `setFrame(_:display:)`: re-anchor once (a no-op when it did).
    func windowDidResize(_ notification: Notification) {
        guard panel.inLiveResize, let adjust = panel.liveResizeFrame else { return }
        let frame = adjust(panel.frame)
        if frame != panel.frame { panel.setFrame(frame, display: true) }
    }

    func windowDidEndLiveResize(_ notification: Notification) {
        Preferences.panelSize = panel.frame.size
        Log.panel.notice("panel resized frame=\(NSStringFromRect(self.panel.frame), privacy: .public)")
    }

    // MARK: Click outside

    private func addMouseMonitor() {
        guard mouseMonitor == nil else { return }
        // Global: only events sent to other apps, so presses on the panel and the button never get here.
        mouseMonitor = NSEvent.addGlobalMonitorForEvents(
            matching: [.leftMouseDown, .leftMouseUp, .rightMouseDown, .rightMouseUp]
        ) { [weak self] event in
            let isDown = event.type == .leftMouseDown || event.type == .rightMouseDown
            let location = NSEvent.mouseLocation
            MainActor.assumeIsolated { self?.outsideMouse(isDown: isDown, at: location) }
        }
    }

    private func removeMouseMonitor() {
        if let mouseMonitor { NSEvent.removeMonitor(mouseMonitor) }
        mouseMonitor = nil
        outsidePress = nil
    }

    private func outsideMouse(isDown: Bool, at location: CGPoint) {
        // Ordered out some other way (not through `hide()`): drop the monitor.
        guard panel.isVisible else { return removeMouseMonitor() }
        if isDown {
            outsidePress = location
            return
        }
        guard let press = outsidePress else { return }
        outsidePress = nil
        #if DEBUG
        // Tells a click in another app apart from a scripted `hide` (measure.sh's soak).
        Log.panel.notice("panel outside click pinned=\(self.isPinned, privacy: .public)")
        #endif
        guard hypot(location.x - press.x, location.y - press.y) < Self.clickSlop, !isPinned,
              !panel.frame.contains(location), button.isHidden || !button.frame.contains(location) else { return }
        hide()
    }
}
