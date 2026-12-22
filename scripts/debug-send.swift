// Sends debug commands to a running Debug build of FlyPad (App/DebugHooks.swift) as a distributed notification.
//
// Usage:
//   swiftc -O scripts/debug-send.swift -o <dir>/debug-send     (once per session)
//   debug-send [--wait] <command> [arg...]
//   debug-send [--wait] --batch <file>                         (one command per line, run in order)
//
// Commands: show, hide, toggle, wait <ms>, quit, newTab, selectTab <i>, closeTab <i>, insert <text>,
// mode <wysiwyg|source>, open <absolute path> (spaces allowed), settings (opens or activates the Settings tab),
// fakeUpdate <version> (shows an available update: menu bar badge, panel Update button), clearUpdate,
// openFolder <absolute path> (spaces allowed), closeFolder, sidebar <on|off|toggle>, treeClick <path relative to the
// open folder>, treeDoubleClick <relative path>, explorerState (logs folder, expanded, selection, visible, width,
// active and preview tab ids).
//
// Without --wait it exits 0 once posted. With --wait it waits for `com.math2it.flypad.debug.done` of its batch
// (timeout 10 s per command, at least 30 s): exit 0 when done, 3 when a command timed out in the app, 2 when no done
// notification arrived in time. Exit 64 on bad usage.
import Foundation

let commandName = Notification.Name("com.math2it.flypad.debug")
let doneName = Notification.Name("com.math2it.flypad.debug.done")

func usage() -> Never {
    FileHandle.standardError.write(Data("usage: debug-send [--wait] (<command> [arg...] | --batch <file>)\n".utf8))
    exit(64)
}

/// Receives the done notification of one batch.
final class DoneWaiter: NSObject {
    let batch: String
    private(set) var timeouts: Int?

    init(batch: String) {
        self.batch = batch
        super.init()
        DistributedNotificationCenter.default().addObserver(
            self, selector: #selector(done(_:)), name: doneName, object: nil, suspensionBehavior: .deliverImmediately)
    }

    @objc private func done(_ notification: Notification) {
        guard notification.userInfo?["batch"] as? String == batch else { return }
        timeouts = (notification.userInfo?["timeouts"] as? NSNumber)?.intValue ?? 0
    }
}

var arguments = Array(CommandLine.arguments.dropFirst())
let wait = arguments.first == "--wait"
if wait { arguments.removeFirst() }
guard let first = arguments.first else { usage() }

let commands: [String]
if first == "--batch" {
    guard arguments.count == 2, let text = try? String(contentsOfFile: arguments[1], encoding: .utf8) else { usage() }
    commands = text.split(whereSeparator: \.isNewline).map(String.init)
        .filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
} else {
    commands = [arguments.joined(separator: " ")]
}
guard !commands.isEmpty else { usage() }

let batch = UUID().uuidString
// Registered before posting, so a fast reply is never missed.
let waiter = wait ? DoneWaiter(batch: batch) : nil
DistributedNotificationCenter.default().postNotificationName(
    commandName, object: nil, userInfo: ["batch": batch, "commands": commands.joined(separator: "\n")],
    deliverImmediately: true)

guard let waiter else { exit(0) }
let deadline = Date(timeIntervalSinceNow: max(10 * Double(commands.count), 30))
while waiter.timeouts == nil, Date() < deadline {
    _ = RunLoop.current.run(mode: .default, before: min(deadline, Date(timeIntervalSinceNow: 0.5)))
}
guard let timeouts = waiter.timeouts else {
    FileHandle.standardError.write(Data("debug-send: no done notification for batch \(batch)\n".utf8))
    exit(2)
}
print("done batch=\(batch) timeouts=\(timeouts)")
exit(timeouts > 0 ? 3 : 0)
