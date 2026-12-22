// Watches the Explorer's root folder for entries added, removed or renamed by FlyPad or other apps.
import CoreServices
import Foundation
import os

/// One FSEvents stream over the Explorer's root, with folder-level events (each event names the folder whose entries
/// changed, checked: create, delete, rename and move of files and folders all report the parent folder) and a 0.15 s
/// latency, so a burst of changes arrives as one batch. FSEvents reports real paths (`/private/tmp/…`), so the root is
/// resolved with `realpath` first and every event path is mapped back onto the root as the caller gave it. The changed
/// folders that the caller has loaded (`loaded`, read on the main queue) are reported once per batch, deduplicated, on
/// the main queue. Dropped events (`MustScanSubDirs`) and a root renamed or deleted (`RootChanged`) report every
/// loaded folder. Nothing is reported after `stop()` (Close Folder) or once the watcher is gone.
@MainActor
final class FolderWatcher {
    private let stream: FolderEventStream
    private let loaded: @MainActor @Sendable () -> Set<String>
    private let onChange: @MainActor @Sendable (Set<String>) -> Void
    private var stopped = false

    /// Starts watching `root` (an absolute path, as the tree spells it). `loaded` gives the loaded folders' paths
    /// (spelled under `root`); `onChange` gets the changed ones among them.
    init(root: String, loaded: @escaping @MainActor @Sendable () -> Set<String>,
         onChange: @escaping @MainActor @Sendable (_ folders: Set<String>) -> Void) {
        self.loaded = loaded
        self.onChange = onChange
        stream = FolderEventStream()
        stream.start(root: root) { [weak self] folders, all in
            self?.deliver(folders, all: all)
        }
    }

    /// Stops the stream for good (Close Folder).
    func stop() {
        guard !stopped else { return }
        stopped = true
        stream.stop()
    }

    deinit {
        stream.stop()
    }

    private func deliver(_ folders: Set<String>, all: Bool) {
        guard !stopped else { return }
        let loaded = loaded()
        let changed = all ? loaded : folders.intersection(loaded)
        guard !changed.isEmpty else { return }
        onChange(changed)
    }
}

/// The FSEvents stream and its root paths, confined to one serial queue, hence `@unchecked Sendable`. The stream's
/// context retains this object until the stream is released, so a callback never outlives it.
private final class FolderEventStream: @unchecked Sendable {
    static let latency: CFTimeInterval = 0.15

    private let queue = DispatchQueue(label: "com.math2it.flypad.folderwatch", qos: .utility)
    // Queue-confined.
    private var stream: FSEventStreamRef?
    private var root = ""
    private var resolvedRoot = ""
    private var report: (@Sendable (Set<String>, Bool) -> Void)?

    /// `report` gets the changed folders (spelled under `root`) and whether every loaded folder may have changed.
    func start(root: String, report: @escaping @MainActor @Sendable (Set<String>, Bool) -> Void) {
        queue.async {
            self.root = root
            self.resolvedRoot = Self.realPath(root) ?? root
            self.report = { folders, all in
                DispatchQueue.main.async { MainActor.assumeIsolated { report(folders, all) } }
            }
            self.create()
        }
    }

    func stop() {
        queue.async {
            self.report = nil
            guard let stream = self.stream else { return }
            FSEventStreamStop(stream)
            FSEventStreamInvalidate(stream)
            FSEventStreamRelease(stream)
            self.stream = nil
            Log.watch.notice("folder watcher stopped root=\(self.root, privacy: .public)")
        }
    }

    private func create() {
        var context = FSEventStreamContext(
            version: 0, info: Unmanaged.passUnretained(self).toOpaque(),
            retain: { info in
                guard let info else { return nil }
                return UnsafeRawPointer(Unmanaged<FolderEventStream>.fromOpaque(info).retain().toOpaque())
            },
            release: { info in
                guard let info else { return }
                Unmanaged<FolderEventStream>.fromOpaque(info).release()
            },
            copyDescription: nil)
        let flags = FSEventStreamCreateFlags(kFSEventStreamCreateFlagWatchRoot | kFSEventStreamCreateFlagUseCFTypes)
        let created = FSEventStreamCreate(
            nil,
            { _, info, count, eventPaths, eventFlags, _ in
                guard let info else { return }
                let stream = Unmanaged<FolderEventStream>.fromOpaque(info).takeUnretainedValue()
                // `UseCFTypes`: a CFArray of CFStrings.
                let paths = Unmanaged<CFArray>.fromOpaque(eventPaths).takeUnretainedValue() as? [String] ?? []
                let rescanMask = FSEventStreamEventFlags(
                    kFSEventStreamEventFlagMustScanSubDirs | kFSEventStreamEventFlagRootChanged)
                let all = UnsafeBufferPointer(start: eventFlags, count: count).contains { $0 & rescanMask != 0 }
                stream.received(paths, all: all)
            },
            &context, [resolvedRoot] as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow), Self.latency,
            flags)
        guard let created else {
            Log.watch.error("folder watcher create failed root=\(self.root, privacy: .public)")
            return
        }
        FSEventStreamSetDispatchQueue(created, queue)
        guard FSEventStreamStart(created) else {
            FSEventStreamInvalidate(created)
            FSEventStreamRelease(created)
            Log.watch.error("folder watcher start failed root=\(self.root, privacy: .public)")
            return
        }
        stream = created
        Log.watch.notice(
            "folder watcher started root=\(self.root, privacy: .public) resolved=\(self.resolvedRoot, privacy: .public)")
    }

    /// On the queue. Folder-level event paths end in "/" (the root's own `RootChanged` event does not); paths outside
    /// the root are dropped.
    private func received(_ paths: [String], all: Bool) {
        guard let report else { return }
        var folders: Set<String> = []
        for path in paths {
            var path = path
            while path.count > 1, path.hasSuffix("/") { path.removeLast() }
            if let mapped = ExplorerPaths.relocated(path, from: resolvedRoot, to: root) { folders.insert(mapped) }
        }
        guard all || !folders.isEmpty else { return }
        report(folders, all)
    }

    private static func realPath(_ path: String) -> String? {
        guard let resolved = realpath(path, nil) else { return nil }
        defer { free(resolved) }
        return String(cString: resolved)
    }
}
