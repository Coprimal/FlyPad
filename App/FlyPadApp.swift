// The app entry: an AppKit delegate that owns the menu bar item, the updater and the main menu.
import AppKit

/// AppKit entry point: no SwiftUI `App`. No Dock icon (LSUIElement): FlyPad lives in the menu bar.
@main
@MainActor
enum FlyPadApp {
    // NSApplication.delegate is weak; keep the delegate alive for the app lifetime.
    private static let delegate = AppDelegate()

    static func main() {
        let app = NSApplication.shared
        app.delegate = delegate
        app.run()
    }
}

/// Lives for the app lifetime.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuItemValidation {
    /// Sparkle; stays off until `SUPublicEDKey` is set.
    private let updater = Updater()
    private var statusItem: StatusItemController?
    private var floatingButton: FloatingButton?
    private var panelController: PanelController?
    /// The settings that act at once: theme, the floating button and wrap.
    private var preferencesObserver: DefaultsObserver?
    #if DEBUG
    private var debugHooks: DebugHooks?
    #endif
    /// The quit request's 1 s cap; set once a quit started.
    private var quitCap: Timer?
    private var quitReplied = false
    private static let quitWriteCap: TimeInterval = 1

    func applicationDidFinishLaunching(_ notification: Notification) {
        #if DEBUG
        // Before the `launched` line, which checks wait for before sending commands. Commands run only once this
        // method returns, so the panel is set by then.
        let hooks = DebugHooks()
        hooks.start()
        debugHooks = hooks
        #endif
        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "?"
        Log.update.notice("launched version=\(version, privacy: .public)")
        Preferences.registerDefaults()
        // Before any window.
        AppearanceMode.current.apply()
        NSApp.mainMenu = makeMainMenu()
        let button = FloatingButton()
        let panel = PanelController(button: button, updater: updater)
        button.onClick = { [weak panel] in panel?.toggle() }
        button.onDragStart = { [weak panel] in panel?.buttonDragStarted() }
        button.onDragMove = { [weak panel] in panel?.buttonDragged() }
        button.onDragEnd = { [weak panel] in panel?.buttonDropped() }
        button.isHidden = !Preferences.showFloatingButton
        button.show()
        floatingButton = button
        panelController = panel
        preferencesObserver = DefaultsObserver(
            keys: [AppearanceMode.storageKey, Preferences.showFloatingButtonKey, Preferences.wordWrapKey]
        ) {
            [weak self] key in self?.preferenceChanged(key)
        }
        // Before `updater.start()`, so Sparkle sees the badge listener before its launch check.
        statusItem = StatusItemController(updater: updater, onTogglePanel: { [weak panel] in panel?.toggle() },
                                          onNewTab: { [weak self] in self?.newTab() },
                                          onShowSettings: { [weak panel] in panel?.showSettings() })
        Hotkeys.register { [weak panel] in panel?.toggle() }
        #if DEBUG
        hooks.panel = panel
        hooks.updater = updater
        hooks.readyWait = { [weak panel] _ in await panel?.editor.waitUntilReady() }
        panel.showsWithoutKey = DebugOptions.showWithoutKey
        Log.panel.notice("data dir=\(AppPaths.dataDirectory.path, privacy: .public)")
        if DebugOptions.openPanelOnLaunch { panel.show() }
        #endif
        updater.start()
    }

    /// Quit: the editor's unsent edits (only in the page, up to 400 ms of typing) are taken and written first, for at
    /// most `quitWriteCap`.
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard let editor = panelController?.editor else { return .terminateNow }
        // A second request while waiting: the first one replies.
        guard quitCap == nil else { return .terminateLater }
        // In the common modes, so it also fires in the run loop mode AppKit uses while it waits for the reply.
        let cap = Timer(timeInterval: Self.quitWriteCap, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated { self?.replyToTerminate(capped: true) }
        }
        RunLoop.main.add(cap, forMode: .common)
        quitCap = cap
        editor.flushForQuit { [weak self] in self?.replyToTerminate(capped: false) }
        return .terminateLater
    }

    /// Once, from whichever comes first: the writes or the cap.
    private func replyToTerminate(capped: Bool) {
        guard !quitReplied else { return }
        quitReplied = true
        quitCap?.invalidate()
        if capped { Log.io.notice("quit write cap reached") }
        NSApp.reply(toApplicationShouldTerminate: true)
    }

    /// Theme: the app's appearance, which the editor page follows (`setTheme`). Wrap: every tab, at once. The default
    /// Markdown mode needs nothing here: new tabs read it when they open.
    private func preferenceChanged(_ key: String) {
        switch key {
        case AppearanceMode.storageKey:
            AppearanceMode.current.apply()
        case Preferences.showFloatingButtonKey:
            floatingButton?.isHidden = !Preferences.showFloatingButton
        case Preferences.wordWrapKey:
            panelController?.editor.wrapPreferenceChanged()
        default:
            break
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        #if DEBUG
        debugHooks?.stop()
        debugHooks = nil
        #endif
        // A change inside the 0.3 s save delay would be lost otherwise.
        panelController?.editor.store.saveNow()
        preferencesObserver = nil
        panelController?.hide()
        panelController = nil
        statusItem?.remove()
        statusItem = nil
        floatingButton?.remove()
        floatingButton = nil
    }

    // MARK: Main menu

    @objc private func checkForUpdates() { updater.checkForUpdates() }

    /// A new untitled tab; opens the panel when it is hidden (status menu).
    @objc private func newTab() {
        guard let panelController else { return }
        panelController.editor.newTab()
        if !panelController.isVisible { panelController.show() }
    }

    @objc private func showAbout() { AboutPanel.show() }
    @objc private func closeTab() { panelController?.editor.closeActive() }
    @objc private func saveTab() { panelController?.editor.saveActive() }
    @objc private func reopenClosedTab() { panelController?.editor.reopenClosedTab() }
    @objc private func selectNextTab() { panelController?.editor.selectAdjacent(1) }
    @objc private func selectPreviousTab() { panelController?.editor.selectAdjacent(-1) }
    @objc private func selectTab(_ sender: NSMenuItem) { panelController?.editor.select(number: sender.tag) }
    @objc private func openFolder() { panelController?.editor.chooseFolder() }
    @objc private func closeFolder() { panelController?.editor.explorer.closeFolder() }
    @objc private func toggleSidebar() { panelController?.editor.explorer.toggleSidebar() }

    /// Updates: disabled while the updater is off (no `SUPublicEDKey` yet). File: only while the panel is shown.
    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        switch menuItem.action {
        case #selector(checkForUpdates): updater.canCheck
        case #selector(reopenClosedTab):
            panelController?.isVisible == true && panelController?.editor.canReopenClosedTab == true
        case #selector(newTab), #selector(closeTab), #selector(saveTab), #selector(selectNextTab), #selector(selectPreviousTab),
             #selector(selectTab(_:)), #selector(openFolder), #selector(toggleSidebar):
            panelController?.isVisible == true
        case #selector(closeFolder):
            panelController?.isVisible == true && panelController?.editor.explorer.root != nil
        default: true
        }
    }

    /// App, File and Edit menus: without the Edit menu, ⌘C, ⌘V and ⌘Z never reach the editor. The panel's key
    /// monitor (`PanelEditorModel`) handles the File shortcuts first while the panel is key, so the page never takes
    /// them and ⌘W never closes the panel window.
    private func makeMainMenu() -> NSMenu {
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "About FlyPad", action: #selector(showAbout), keyEquivalent: "").target = self
        appMenu.addItem(withTitle: "Check for Updates…", action: #selector(checkForUpdates), keyEquivalent: "")
            .target = self
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Hide FlyPad", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        appMenu.addItem(withTitle: "Hide Others", action: #selector(NSApplication.hideOtherApplications(_:)),
                        keyEquivalent: "h").keyEquivalentModifierMask = [.command, .option]
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Quit FlyPad", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let fileMenu = NSMenu(title: "File")
        for (title, action, key, modifiers) in [
            ("New Tab", #selector(newTab), "t", NSEvent.ModifierFlags.command),
            ("Close Tab", #selector(closeTab), "w", .command),
            ("Save…", #selector(saveTab), "s", .command),
            ("Reopen Closed Tab", #selector(reopenClosedTab), "t", [.command, .shift]),
            ("Show Next Tab", #selector(selectNextTab), "\t", .control),
            // Shift+Tab types the back-tab character.
            ("Show Previous Tab", #selector(selectPreviousTab), "\u{19}", [.control, .shift]),
        ] {
            let item = fileMenu.addItem(withTitle: title, action: action, keyEquivalent: key)
            item.keyEquivalentModifierMask = modifiers
            item.target = self
        }
        fileMenu.addItem(.separator())
        for number in 1...9 {
            let item = fileMenu.addItem(withTitle: number == 9 ? "Last Tab" : "Tab \(number)",
                                        action: #selector(selectTab(_:)), keyEquivalent: "\(number)")
            item.tag = number
            item.target = self
        }
        fileMenu.addItem(.separator())
        for (title, action, key, modifiers) in [
            ("Open Folder…", #selector(openFolder), "o", NSEvent.ModifierFlags([.command, .shift])),
            ("Close Folder", #selector(closeFolder), "", []),
            ("Toggle Sidebar", #selector(toggleSidebar), "e", [.command, .shift]),
        ] {
            let item = fileMenu.addItem(withTitle: title, action: action, keyEquivalent: key)
            item.keyEquivalentModifierMask = modifiers
            item.target = self
        }
        let editMenu = NSMenu(title: "Edit")
        // No typed selectors for these: the responder chain (the web view, text fields) answers them.
        editMenu.addItem(withTitle: "Undo", action: Selector(("undo:")), keyEquivalent: "z")
        editMenu.addItem(withTitle: "Redo", action: Selector(("redo:")), keyEquivalent: "Z")
        editMenu.addItem(.separator())
        editMenu.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        let mainMenu = NSMenu()
        for submenu in [appMenu, fileMenu, editMenu] {
            let item = NSMenuItem()
            item.submenu = submenu
            mainMenu.addItem(item)
        }
        return mainMenu
    }
}
