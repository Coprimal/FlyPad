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
    #if DEBUG
    private var debugHooks: DebugHooks?
    #endif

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
        let panel = PanelController(button: button)
        button.onClick = { [weak panel] in panel?.toggle() }
        button.onDragStart = { [weak panel] in panel?.hide() }
        button.show()
        floatingButton = button
        panelController = panel
        // Before `updater.start()`, so Sparkle sees the badge listener before its launch check.
        statusItem = StatusItemController(updater: updater, onTogglePanel: { [weak panel] in panel?.toggle() })
        #if DEBUG
        hooks.panel = panel
        hooks.readyWait = { [weak panel] _ in await panel?.editor.waitUntilReady() }
        panel.showsWithoutKey = DebugOptions.showWithoutKey
        Log.panel.notice("data dir=\(AppPaths.dataDirectory.path, privacy: .public)")
        if DebugOptions.openPanelOnLaunch { panel.show() }
        #endif
        updater.start()
    }

    func applicationWillTerminate(_ notification: Notification) {
        #if DEBUG
        debugHooks?.stop()
        debugHooks = nil
        #endif
        panelController?.hide()
        panelController = nil
        statusItem?.remove()
        statusItem = nil
        floatingButton?.remove()
        floatingButton = nil
    }

    // MARK: Main menu

    @objc private func checkForUpdates() { updater.checkForUpdates() }

    /// Disabled while the updater is off (no `SUPublicEDKey` yet).
    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        menuItem.action == #selector(checkForUpdates) ? updater.canCheck : true
    }

    /// App and Edit menus: without the Edit menu, ⌘C, ⌘V and ⌘Z never reach the editor.
    private func makeMainMenu() -> NSMenu {
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "Check for Updates…", action: #selector(checkForUpdates), keyEquivalent: "")
            .target = self
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Hide FlyPad", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        appMenu.addItem(withTitle: "Hide Others", action: #selector(NSApplication.hideOtherApplications(_:)),
                        keyEquivalent: "h").keyEquivalentModifierMask = [.command, .option]
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Quit FlyPad", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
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
        for submenu in [appMenu, editMenu] {
            let item = NSMenuItem()
            item.submenu = submenu
            mainMenu.addItem(item)
        }
        return mainMenu
    }
}
