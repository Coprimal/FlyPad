import os

/// The app's loggers, one per area. Verification policy: events a check reads are logged at `.notice`, and every
/// checked value (edge, frame, kind, reason, rev, bytes, path, pid, version) is interpolated with
/// `privacy: .public`, or `log show` prints `<private>`. User text is never logged.
enum Log {
    static let subsystem = "com.math2it.flypad"

    static let panel = Logger(subsystem: subsystem, category: "panel")
    static let tabs = Logger(subsystem: subsystem, category: "tabs")
    static let io = Logger(subsystem: subsystem, category: "io")
    static let watch = Logger(subsystem: subsystem, category: "watch")
    static let bridge = Logger(subsystem: subsystem, category: "bridge")
    static let hotkey = Logger(subsystem: subsystem, category: "hotkey")
    static let update = Logger(subsystem: subsystem, category: "update")
}
