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
    /// The panel's and the button's origins when a drag on the tab row, or on the button with the panel open, started.
    private var moveStart: (panel: CGPoint, button: CGPoint)?
    /// The button's side of the panel while the tab row moves it.
    private var moveEdge: ButtonEdge?

    init(button: FloatingButton, updater: Updater) {
        self.button = button
        super.init()
        panel.delegate = self
        panel.onEscape = { [weak self] in self?.handleEscape() }
        editor.onEscape = { [weak self] in self?.handleEscape() }
        editor.onSidebarChanged = { [weak self] in self?.sidebarChanged() }
        editor.onSidebarResizeEnded = { [weak self] in self?.sidebarResizeEnded() }
        let resetSize: () -> Void = { [weak self] in self?.resetSize() }
        panel.setContent(PanelRootView(model: editor, updater: updater, onResetSize: resetSize,
                                       onMinimize: { [weak self] in self?.hide() }))
        panel.onResetSize = resetSize
        panel.onMoveStart = { [weak self] in self?.moveStarted() }
        panel.onMove = { [weak self] offset in self?.move(by: offset) }
        panel.onMoveEnd = { [weak self] in self?.moveEnded() }
        panel.tabRowPress = { [weak self] point in self?.editor.tabRowPress(at: point) ?? .panel }
        panel.onTabDragStart = { [weak self] id in self?.editor.beginTabDrag(id) }
        panel.onTabDrag = { [weak self] x in self?.editor.dragTab(toX: x) }
        panel.onTabDragEnd = { [weak self] in self?.editor.endTabDrag() }
        panel.onTabMiddleClick = { [weak self] id in self?.editor.close(id) }
        panel.onTabRowFileDrag = { [weak self] x in self?.editor.tabDropMoved(toX: x) }
        panel.onTabRowFileDragEnd = { [weak self] in self?.editor.tabDropEnded() }
        panel.onTabRowFileDrop = { [weak self] urls in self?.editor.dropOnTabRow(urls) }
        panel.liveResizeFrame = { [weak self] proposed in
            guard let self else { return proposed }
            return EdgeSnap.liveResizedPanelFrame(proposed, button: self.button.frame, edge: self.button.edge,
                                                  in: self.button.visibleFrame, sidebar: self.editor.sidebarWidth)
        }
    }

    func toggle() {
        if panel.isVisible { hide() } else { show() }
    }

    /// Opens the panel anchored to the button at the saved size (the default one when none is saved).
    func show() {
        let frame = anchoredFrame()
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

    /// Esc (on the panel, or the editor's `escape` message): closes the panel, pinned or not. While a tab is being
    /// renamed it only ends the rename.
    func handleEscape() {
        if editor.cancelRename() { return }
        #if DEBUG
        Log.panel.notice("panel escape")
        #endif
        hide()
    }

    /// The panel's frame at the button with the saved editor size (the default one when none is saved) plus the
    /// visible sidebar. Also sets its largest size: the visible width, the room beyond the button; AppKit stops a
    /// resize there. And its smallest: `minPanelSize` with the sidebar's width added.
    private func anchoredFrame() -> CGRect {
        let visible = button.visibleFrame
        let sidebar = editor.sidebarWidth
        panel.maxSize = EdgeSnap.panelFrame(size: visible.size, button: button.frame, edge: button.edge,
                                            in: visible, sidebar: sidebar).size
        updateMinSize()
        return EdgeSnap.panelFrame(size: Preferences.panelSize ?? EdgeSnap.defaultPanelSize,
                                   button: button.frame, edge: button.edge, in: visible, sidebar: sidebar)
    }

    /// AppKit stops a resize at `minPanelSize` with the visible sidebar's width added.
    private func updateMinSize() {
        panel.minSize = CGSize(width: EdgeSnap.minPanelSize.width + editor.sidebarWidth,
                               height: EdgeSnap.minPanelSize.height)
    }

    // MARK: Sidebar

    /// The sidebar was shown or hidden: an open panel is placed again at the saved editor size plus the sidebar, in
    /// one animation (a hidden one is placed by the next `show()`). The saved size is left alone, so toggles never
    /// add up.
    private func sidebarChanged() {
        guard panel.isVisible else { return }
        let frame = anchoredFrame()
        NSAnimationContext.runAnimationGroup { _ in
            panel.animator().setFrame(frame, display: true)
        }
        Log.panel.notice("panel sidebar frame=\(NSStringFromRect(frame), privacy: .public)")
    }

    /// The divider drag ended: the panel frame stays, the editor's part of it is saved as the panel size (the
    /// Explorer saves the sidebar width), so the next open has the same total width. The saved height stays.
    private func sidebarResizeEnded() {
        updateMinSize()
        var size = Preferences.panelSize ?? EdgeSnap.defaultPanelSize
        size.width = panel.frame.width - editor.sidebarWidth
        Preferences.panelSize = size
        Log.panel.notice("panel sidebar resized frame=\(NSStringFromRect(self.panel.frame), privacy: .public)")
    }

    // MARK: Moving by the tab row

    /// A drag on the tab row moves the panel and the button together.
    private func moveStarted() {
        moveStart = (panel.frame.origin, button.frame.origin)
        Log.panel.notice("panel move started")
    }

    /// The panel follows the cursor, anywhere on the screen. The button goes along centred on it, on the panel's side
    /// that faces the nearer screen edge, or the other side when only that one has room (`EdgeSnap.edge(forPanel:)`):
    /// where it has to be for the panel to open there again.
    private func move(by offset: CGVector) {
        guard let start = moveStart else { return }
        panel.setFrameOrigin(CGPoint(x: start.panel.x + offset.dx, y: start.panel.y + offset.dy))
        let frame = panel.frame
        let edge = EdgeSnap.edge(forPanel: frame, buttonHeight: FloatingButton.size.height, in: screenUnderCursor)
        moveEdge = edge
        let buttonY = edge == .top
            ? frame.maxY + EdgeSnap.panelGap
            : frame.minY - EdgeSnap.panelGap - FloatingButton.size.height
        button.drag(to: CGPoint(x: EdgeSnap.editorMidX(frame, sidebar: editor.sidebarWidth)
                                    - FloatingButton.size.width / 2, y: buttonY))
    }

    /// The visible frame of the screen under the cursor (the button's while the cursor is off every screen).
    private var screenUnderCursor: CGRect {
        let mouse = NSEvent.mouseLocation
        return NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) }?.visibleFrame ?? button.visibleFrame
    }

    /// The button stays where it went, on the panel's side it took (and saves both); the panel opens at it again,
    /// which keeps it where it was dropped unless the button had to be kept inside the screen.
    private func moveEnded() {
        moveStart = nil
        button.drop(edge: moveEdge)
        moveEdge = nil
        let frame = anchoredFrame()
        panel.setFrame(frame, display: true)
        Log.panel.notice("panel moved frame=\(NSStringFromRect(frame), privacy: .public)")
    }

    // MARK: Moving by the button

    /// A drag on the button never opens or closes the panel: an open one goes along with the button.
    func buttonDragStarted() {
        moveStart = panel.isVisible ? (panel.frame.origin, button.frame.origin) : nil
        Log.panel.notice("button drag panelVisible=\(self.panel.isVisible, privacy: .public)")
    }

    /// The panel opens at the button as it goes: on its side that faces the middle of the screen (above it in the
    /// lower half, below it in the upper half), as it will once the button is dropped.
    func buttonDragged() {
        guard moveStart != nil, panel.isVisible else { return }
        let visible = screenUnderCursor
        let frame = EdgeSnap.panelFrame(size: Preferences.panelSize ?? EdgeSnap.defaultPanelSize,
                                        button: button.frame,
                                        edge: EdgeSnap.edge(forButton: button.frame, in: visible), in: visible,
                                        sidebar: editor.sidebarWidth)
        panel.setFrame(frame, display: true)
    }

    /// The button was dropped (`FloatingButton.drop`): an open panel opens at it again.
    func buttonDropped() {
        guard moveStart != nil else { return }
        moveStart = nil
        guard panel.isVisible else { return }
        let frame = anchoredFrame()
        panel.setFrame(frame, display: true)
        Log.panel.notice("panel moved with button frame=\(NSStringFromRect(frame), privacy: .public)")
    }

    /// Back to the default size, anchored to the button; the saved size is dropped.
    private func resetSize() {
        Preferences.panelSize = nil
        let frame = EdgeSnap.panelFrame(size: EdgeSnap.defaultPanelSize, button: button.frame, edge: button.edge,
                                        in: button.visibleFrame, sidebar: editor.sidebarWidth)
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
        // The editor's part: the sidebar is added on every placement.
        Preferences.panelSize = CGSize(width: panel.frame.width - editor.sidebarWidth, height: panel.frame.height)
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
