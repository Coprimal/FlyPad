// Debug builds only: launch arguments and the distributed-notification commands that host checks drive the app with.
#if DEBUG
import AppKit
import os

/// Debug launch arguments (`-Key value`, read from the volatile argument domain of `UserDefaults`, never saved).
enum DebugOptions {
    /// `-FlyPadOpenPanelOnLaunch YES`: open the panel at launch.
    static var openPanelOnLaunch: Bool { UserDefaults.standard.bool(forKey: "FlyPadOpenPanelOnLaunch") }
    /// `-FlyPadDataDir <dir>`: the data folder instead of `~/Library/Application Support/FlyPad` (`AppPaths`).
    static var dataDirectory: URL? {
        guard let path = UserDefaults.standard.string(forKey: "FlyPadDataDir"), !path.isEmpty else { return nil }
        return URL(filePath: (path as NSString).expandingTildeInPath, directoryHint: .isDirectory)
    }
    /// `-FlyPadShowWithoutKey YES`: show the panel without making it key.
    static var showWithoutKey: Bool { UserDefaults.standard.bool(forKey: "FlyPadShowWithoutKey") }
    /// `-FlyPadIdleReleaseSeconds N`: the editor host's idle release delay (Task 3.4); nil when not given.
    static var idleReleaseSeconds: TimeInterval? {
        guard UserDefaults.standard.object(forKey: "FlyPadIdleReleaseSeconds") != nil else { return nil }
        let seconds = UserDefaults.standard.double(forKey: "FlyPadIdleReleaseSeconds")
        return seconds > 0 ? seconds : nil
    }
    /// `-FlyPadNoHotkey YES`: do not register the global hotkey (Task 5.1).
    static var noHotkey: Bool { UserDefaults.standard.bool(forKey: "FlyPadNoHotkey") }
}

/// Runs commands posted as the distributed notification `com.math2it.flypad.debug` (`scripts/debug-send.swift`).
/// userInfo: `batch` (an id) and `commands` (one command per line, `<name> [arg]`). Batches run strictly in order,
/// one after the other, and so do the commands of a batch; each logs `debug done <name>`. `show`, `newTab`,
/// `selectTab <i>` and `open <path>` (the rest of the line, spaces kept; opened as a drop of that file) wait for the
/// target tab's `ready` through `readyWait`, up to 5 s (`debug timeout <name>`); a tab with no editor is done at once.
/// `closeTab <i>`, `save` (⌘S on the active tab), `insert <text>` (a real user edit in the active tab) and `mode <wysiwyg|source>` act on the tabs at
/// once. `settings` opens (or activates) the Settings tab and shows the panel, with no wait. `fakeUpdate <version>`
/// and `clearUpdate` set and clear `Updater.availableUpdateVersion` (menu bar badge, panel Update button). Explorer:
/// `openFolder <path>` (spaces kept) and `closeFolder` act at once (the listing goes on after done); `sidebar
/// <on|off|toggle>` goes through `ExplorerModel.toggleSidebar`; `treeClick <relpath>` and `treeDoubleClick <relpath>`
/// (relative to the open root) wait up to 5 s per level for the row, expanding the folders above it, log
/// `debug treeClick path=…` right before the model's own click (and double click), then wait for `ready` like `open`;
/// `explorerState` logs one `debug explorerState …` line. After a batch, `com.math2it.flypad.debug.done` is posted
/// with `batch` and `timeouts`.
@MainActor
final class DebugHooks: NSObject {
    static let commandName = Notification.Name("com.math2it.flypad.debug")
    static let doneName = Notification.Name("com.math2it.flypad.debug.done")
    static let readyTimeout: Duration = .seconds(5)

    /// Owned by the app delegate; set once it exists (commands run after launch finishes).
    weak var panel: PanelController?
    /// `fakeUpdate` and `clearUpdate`; owned by the app delegate.
    weak var updater: Updater?
    /// Waits until the target tab of `command` is ready: the bridge's `ready` for it, or at once when `activate` found
    /// its editor live (`tab ready … live`), when nothing waits, or when nil (no editor host). Set by the app delegate
    /// to `PanelEditorModel.waitUntilReady`. It must return when its task is cancelled (the 5 s timeout cancels it).
    var readyWait: (@MainActor @Sendable (_ command: String) async -> Void)?

    private var observing = false
    /// The last batch queued; the next one starts after it.
    private var tail: Task<Void, Never>?

    func start() {
        guard !observing else { return }
        // The app is rarely active: suspended delivery would hold every command until it is.
        DistributedNotificationCenter.default().addObserver(
            self, selector: #selector(received(_:)), name: Self.commandName, object: nil,
            suspensionBehavior: .deliverImmediately)
        observing = true
    }

    func stop() {
        DistributedNotificationCenter.default().removeObserver(self, name: Self.commandName, object: nil)
        observing = false
        tail?.cancel()
        tail = nil
    }

    @objc private func received(_ notification: Notification) {
        let batch = notification.userInfo?["batch"] as? String ?? "?"
        let text = notification.userInfo?["commands"] as? String ?? ""
        let commands = text.split(whereSeparator: \.isNewline).map(String.init)
            .filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
        Log.panel.notice("debug batch \(batch, privacy: .public) commands=\(commands.count, privacy: .public)")
        let previous = tail
        tail = Task { [weak self] in
            await previous?.value
            await self?.run(commands, batch: batch)
        }
    }

    private func run(_ commands: [String], batch: String) async {
        var timeouts = 0
        for line in commands {
            let parts = line.trimmingCharacters(in: .whitespaces).split(separator: " ", maxSplits: 1)
            let name = String(parts[0])
            let argument = parts.count > 1 ? String(parts[1]) : ""
            switch name {
            case "show":
                panel?.show()
                let ready = await awaitReady(name)
                if !ready { timeouts += 1 }
            case "hide":
                panel?.hide()
            case "toggle":
                panel?.toggle()
            case "wait":
                let milliseconds = Int(argument) ?? 0
                try? await Task.sleep(for: .milliseconds(max(milliseconds, 0)))
            case "quit":
                Log.panel.notice("debug done \(name, privacy: .public)")
                postDone(batch: batch, timeouts: timeouts)
                // From the run loop, not from this main-queue job: AppKit's wait for the quit reply would run nested
                // in it, and the main queue does not drain re-entrantly, so the quit flush could never finish.
                RunLoop.main.perform(inModes: [.common]) {
                    MainActor.assumeIsolated { NSApp.terminate(nil) }
                }
                return
            case "newTab":
                panel?.editor.newTab()
                let ready = await awaitReady(name)
                if !ready { timeouts += 1 }
            case "selectTab", "closeTab":
                guard let editor = panel?.editor, let index = Int(argument),
                      editor.store.tabs.indices.contains(index) else {
                    Log.panel.notice("debug error \(name, privacy: .public) index=\(argument, privacy: .public)")
                    break
                }
                let id = editor.store.tabs[index].id
                if name == "closeTab" {
                    editor.close(id)
                } else {
                    editor.select(id)
                    let ready = await awaitReady(name)
                    if !ready { timeouts += 1 }
                }
            case "save":
                panel?.editor.saveActive()
            case "insert":
                if await panel?.editor.debugInsert(argument) != true {
                    Log.panel.notice("debug error insert no live editor")
                }
            case "mode":
                guard let mode = EditorMode(rawValue: argument) else {
                    Log.panel.notice("debug error mode value=\(argument, privacy: .public)")
                    break
                }
                _ = await panel?.editor.setMode(mode)?.value
            case "open":
                guard let editor = panel?.editor, argument.hasPrefix("/") else {
                    Log.panel.notice("debug error open path=\(argument, privacy: .public)")
                    break
                }
                editor.open([URL(filePath: argument)])
                let ready = await awaitReady(name)
                if !ready { timeouts += 1 }
            case "settings":
                // No editor, so nothing to wait for. Shown before the panel opens: one `tab ready`.
                panel?.showSettings()
            case "fakeUpdate":
                guard !argument.isEmpty else {
                    Log.panel.notice("debug error fakeUpdate no version")
                    break
                }
                updater?.debugSetAvailableUpdate(argument)
            case "clearUpdate":
                updater?.debugSetAvailableUpdate(nil)
            case "openFolder":
                guard let explorer = panel?.editor.explorer, argument.hasPrefix("/") else {
                    Log.panel.notice("debug error openFolder path=\(argument, privacy: .public)")
                    break
                }
                explorer.openFolder(argument)
            case "closeFolder":
                panel?.editor.explorer.closeFolder()
            case "sidebar":
                guard let explorer = panel?.editor.explorer, ["on", "off", "toggle"].contains(argument) else {
                    Log.panel.notice("debug error sidebar value=\(argument, privacy: .public)")
                    break
                }
                // Through the model's own toggle, so `onSidebarChanged` fires and the panel re-places.
                if argument == "toggle" || explorer.visible != (argument == "on") { explorer.toggleSidebar() }
            case "treeClick", "treeDoubleClick":
                guard let explorer = panel?.editor.explorer, let row = await treeRow(argument, in: explorer) else {
                    Log.panel.notice("debug error \(name, privacy: .public) path=\(argument, privacy: .public)")
                    break
                }
                // Logged right before the click, after any listing waits: the start of click → placeholder → content.
                Log.panel.notice("debug \(name, privacy: .public) path=\(argument, privacy: .public)")
                // As the view's gestures: the single tap always acts, the double tap adds to it.
                explorer.click(row)
                if name == "treeDoubleClick" { explorer.doubleClick(row) }
                let ready = await awaitReady(name)
                if !ready { timeouts += 1 }
            case "explorerState":
                logExplorerState()
            default:
                Log.panel.notice("debug unsupported \(name, privacy: .public)")
            }
            // The command word only: an argument may be user text (`insert`).
            Log.panel.notice("debug done \(name, privacy: .public)")
        }
        postDone(batch: batch, timeouts: timeouts)
    }

    /// The row at `relative` (to the open root, "/" separators). Folders above it are expanded first, shallowest
    /// first, each waited for until its row shows; nil when a row does not show within `readyTimeout`, an ancestor is
    /// not a folder, or the root changes meanwhile.
    private func treeRow(_ relative: String, in explorer: ExplorerModel) async -> FileTree.Row? {
        guard let root = explorer.root else { return nil }
        let segments = relative.split(separator: "/").map(String.init)
        guard !segments.isEmpty, !segments.contains("..") else { return nil }
        var path = root
        for (index, segment) in segments.enumerated() {
            path = path.hasSuffix("/") ? path + segment : path + "/" + segment
            guard let row = await shownRow(path, root: root, in: explorer) else { return nil }
            if index == segments.count - 1 { return row }
            guard row.isDirectory else { return nil }
            explorer.expand(path)
        }
        return nil
    }

    /// Waits (polling every 20 ms, up to `readyTimeout`) until `path`'s row shows under `root`.
    private func shownRow(_ path: String, root: String, in explorer: ExplorerModel) async -> FileTree.Row? {
        let deadline = ContinuousClock.now + Self.readyTimeout
        while explorer.root == root {
            if let row = explorer.rows.first(where: { $0.path == path }) { return row }
            guard ContinuousClock.now < deadline, !Task.isCancelled else { return nil }
            try? await Task.sleep(for: .milliseconds(20))
        }
        return nil
    }

    /// One line: the root, the expanded folders and the selection (root-relative, expanded sorted), the sidebar's
    /// visibility and width, the active tab id and the preview tab ids.
    private func logExplorerState() {
        guard let editor = panel?.editor else {
            Log.panel.notice("debug error explorerState no panel")
            return
        }
        let explorer = editor.explorer
        let root = explorer.root ?? ""
        let prefix = root.hasSuffix("/") ? root : root + "/"
        func relative(_ path: String) -> String {
            path.hasPrefix(prefix) ? String(path.dropFirst(prefix.count)) : path
        }
        let expanded = (explorer.tree?.expanded ?? []).map(relative).sorted().joined(separator: ",")
        let selection = explorer.selection.map(relative) ?? "-"
        let active = editor.store.activeId?.uuidString ?? "-"
        let previews = editor.store.tabs.filter(\.preview).map(\.id.uuidString).joined(separator: ",")
        Log.panel.notice("""
            debug explorerState folder=\(explorer.root ?? "-", privacy: .public) \
            expanded=[\(expanded, privacy: .public)] selection=\(selection, privacy: .public) \
            visible=\(explorer.visible, privacy: .public) width=\(Double(explorer.width), privacy: .public) \
            activeTabId=\(active, privacy: .public) previewTabIds=[\(previews, privacy: .public)]
            """)
    }

    /// True when the target tab got ready within `readyTimeout`; logs `debug timeout <command>` otherwise.
    private func awaitReady(_ command: String) async -> Bool {
        guard let readyWait else { return true }
        let ready = await withTaskGroup(of: Bool.self) { group in
            group.addTask { await readyWait(command); return true }
            group.addTask {
                try? await Task.sleep(for: Self.readyTimeout)
                return false
            }
            let first = await group.next() ?? false
            group.cancelAll()
            return first
        }
        if !ready { Log.panel.notice("debug timeout \(command, privacy: .public)") }
        return ready
    }

    private func postDone(batch: String, timeouts: Int) {
        DistributedNotificationCenter.default().postNotificationName(
            Self.doneName, object: nil, userInfo: ["batch": batch, "timeouts": timeouts], deliverImmediately: true)
        Log.panel.notice("debug batch done \(batch, privacy: .public) timeouts=\(timeouts, privacy: .public)")
    }
}
#endif
