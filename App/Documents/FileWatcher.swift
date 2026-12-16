// Watches the open real files for changes made by other apps.
import CoreServices
import Foundation
import os

/// One FSEvents stream over the exact paths of the open real files (never their folders, which FSEvents would watch
/// recursively), with file-level events and a 0.1 s latency. FSEvents reports real paths (`/private/tmp`, not `/tmp`),
/// so each path is resolved with `realpath` when the set is built, on the watcher's queue; the callback passes on only
/// the events whose path is an open file, as the tab's own spelling, on the main queue. The stream exists only while a
/// path is watched. The stream and the paths are confined to the watcher's queue, hence `@unchecked Sendable`. The
/// stream holds the watcher unretained: its owner (`TabStore`) lives as long as the app.
final class FileWatcher: @unchecked Sendable {
    static let latency: CFTimeInterval = 0.1

    private let queue = DispatchQueue(label: "com.math2it.flypad.watch", qos: .utility)
    private let onChange: @MainActor @Sendable (String) -> Void
    // Queue-confined.
    private var stream: FSEventStreamRef?
    /// Resolved path → the tabs' spellings of it.
    private var watched: [String: Set<String>] = [:]

    /// `onChange` gets a watched path (as given to `watch`) on the main queue after its file changed.
    init(onChange: @escaping @MainActor @Sendable (_ path: String) -> Void) {
        self.onChange = onChange
    }

    /// Watches exactly `paths` from now on: the stream is rebuilt when their resolved set changed, and stopped when it
    /// is empty.
    func watch(_ paths: Set<String>) {
        queue.async { self.rebuild(paths) }
    }

    private func rebuild(_ paths: Set<String>) {
        var map: [String: Set<String>] = [:]
        for path in paths where Self.isWatchable(path) { map[Self.resolve(path), default: []].insert(path) }
        let rootsChanged = Set(map.keys) != Set(watched.keys)
        watched = map
        guard rootsChanged else { return }
        if let stream {
            FSEventStreamStop(stream)
            FSEventStreamInvalidate(stream)
            FSEventStreamRelease(stream)
            self.stream = nil
        }
        guard !map.isEmpty else {
            Log.watch.notice("watcher stopped")
            return
        }
        var context = FSEventStreamContext(version: 0, info: Unmanaged.passUnretained(self).toOpaque(), retain: nil,
                                           release: nil, copyDescription: nil)
        let flags = FSEventStreamCreateFlags(
            kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagNoDefer | kFSEventStreamCreateFlagWatchRoot
                | kFSEventStreamCreateFlagUseCFTypes)
        let created = FSEventStreamCreate(
            nil,
            { _, info, count, eventPaths, eventFlags, _ in
                guard let info else { return }
                let watcher = Unmanaged<FileWatcher>.fromOpaque(info).takeUnretainedValue()
                // `UseCFTypes`: a CFArray of CFStrings.
                let paths = Unmanaged<CFArray>.fromOpaque(eventPaths).takeUnretainedValue() as? [String] ?? []
                let flags = UnsafeBufferPointer(start: eventFlags, count: count)
                let rescan = flags.contains { $0 & FSEventStreamEventFlags(kFSEventStreamEventFlagMustScanSubDirs) != 0 }
                watcher.received(paths, rescan: rescan)
            },
            &context, Array(map.keys) as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow), Self.latency,
            flags)
        guard let created else {
            Log.watch.error("watcher create failed paths=\(map.count, privacy: .public)")
            return
        }
        FSEventStreamSetDispatchQueue(created, queue)
        guard FSEventStreamStart(created) else {
            FSEventStreamInvalidate(created)
            FSEventStreamRelease(created)
            Log.watch.error("watcher start failed paths=\(map.count, privacy: .public)")
            return
        }
        stream = created
        Log.watch.notice("watcher started paths=\(map.count, privacy: .public)")
    }

    /// On the watcher's queue. Events for other paths (FSEvents matches path prefixes, so `f.md.swp` too) are dropped
    /// here, before anything is logged. Dropped events (`MustScanSubDirs`) check every watched file.
    private func received(_ paths: [String], rescan: Bool) {
        var hits: Set<String> = []
        if rescan {
            for spellings in watched.values { hits.formUnion(spellings) }
        }
        for path in paths {
            if let spellings = watched[path] { hits.formUnion(spellings) }
        }
        guard !hits.isEmpty else { return }
        let onChange = onChange
        DispatchQueue.main.async {
            MainActor.assumeIsolated {
                for path in hits.sorted() { onChange(path) }
            }
        }
    }

    /// FSEvents opens each watched path (`WatchRoot`), which blocks forever on a FIFO without a writer and would
    /// stall this queue: only regular files, and paths with nothing there (a missing tab), are watched. `stat` follows
    /// symlinks and never opens the file.
    private static func isWatchable(_ path: String) -> Bool {
        var info = stat()
        guard stat(path, &info) == 0 else { return true }
        return info.st_mode & S_IFMT == S_IFREG
    }

    /// The real path; for a file that is not there (a missing tab), its folder's real path plus its name.
    private static func resolve(_ path: String) -> String {
        if let real = realPath(path) { return real }
        let name = (path as NSString).lastPathComponent
        guard let folder = realPath((path as NSString).deletingLastPathComponent) else { return path }
        return (folder as NSString).appendingPathComponent(name)
    }

    private static func realPath(_ path: String) -> String? {
        guard let resolved = realpath(path, nil) else { return nil }
        defer { free(resolved) }
        return String(cString: resolved)
    }
}
