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
/// and `clearUpdate` set and clear `Updater.availableUpdateVersion` (menu bar badge, panel Update button). After a batch,
/// `com.math2it.flypad.debug.done` is posted with `batch` and `timeouts`.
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
            default:
                Log.panel.notice("debug unsupported \(name, privacy: .public)")
            }
            // The command word only: an argument may be user text (`insert`).
            Log.panel.notice("debug done \(name, privacy: .public)")
        }
        postDone(batch: batch, timeouts: timeouts)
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
