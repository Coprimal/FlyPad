// Every read and write of the tabs' texts: restored files, autosaves, closed untitled tabs. One serial queue off the
// main thread, so a read never sees a half-written file and writes land in the order the edits were accepted.
import Foundation
import os

/// Runs the tabs' disk work on one serial queue. The per-tab disk state (the baseline bytes of real files, the
/// damaged flag, the held writes) is touched only on that queue, hence `@unchecked Sendable`. Results come back on the main queue in
/// the order the jobs ran.
///
/// Real files are written in place (the existing inode, through a symlink), so their permissions, extended
/// attributes and links stay; only when a successful read or write recorded a baseline for the tab (never `missing`,
/// `unavailable` or `settings` tabs), and only when the new bytes differ from it. A write first checks free space,
/// then reads the file again: when it no longer holds the baseline (another app changed it, and the watcher has not
/// reported it yet, or never will on that volume), the write is skipped and the change handled as a watcher event
/// would (the external change wins). Every write queued before the main queue applied an external decision (reload,
/// missing, unavailable) is dropped too, so a stale edit never lands over the new bytes. Else it truncates, writes
/// and reads back. A failure before the truncate leaves the file as it was; a failure after it marks the file
/// damaged: until a write succeeds, writes no longer truncate first, they write from offset 0 and cut the tail only
/// once all the new bytes are in, so a failing disk is never emptied again.
final class DocumentIO: @unchecked Sendable {
    /// Files larger than this open as `unavailable(.tooLarge)`.
    static let maxFileBytes = 10 * 1024 * 1024

    enum ReadResult: Sendable {
        case text(String)
        /// A real file whose unsaved text from an earlier launch differs from the disk: the draft, not the file.
        case draft(String)
        case unavailable(Document.UnavailableReason)
    }

    private struct Baseline {
        var data: Data
        var crlf: Bool
    }

    private enum WriteError: Error {
        case noSpace, readBack, notRegular
    }

    let store: SessionStore
    private let queue = DispatchQueue(label: "com.math2it.flypad.io", qos: .userInitiated)
    // Queue-confined.
    private var baselines: [UUID: Baseline] = [:]
    private var damaged: Set<UUID> = []
    /// External decisions per tab that the main queue has not applied yet. While one is pending, writes are dropped:
    /// they carry text accepted before the reload, and the baseline already holds the new bytes, so they would pass the
    /// pre-write check and overwrite the external change.
    private var held: [UUID: Int] = [:]

    init(store: SessionStore) {
        self.store = store
    }

    // MARK: Reads

    /// The texts of restored tabs: scratch files, or real files (which also sets their baseline).
    func read(_ entries: [(UUID, Document.Kind, String?)]) async -> [(UUID, ReadResult)] {
        await withCheckedContinuation { continuation in
            queue.async {
                continuation.resume(returning: entries.map { id, kind, path in (id, self.read(id, kind: kind, path: path)) })
            }
        }
    }

    private func read(_ id: UUID, kind: Document.Kind, path: String?) -> ReadResult {
        switch kind {
        case .settings:
            return .text("")
        case .scratch:
            guard let text = try? store.readScratch(id) else { return .unavailable(.unreadable) }
            return .text(text)
        case .file:
            guard let path else { return .unavailable(.missing) }
            let data: Data
            switch Self.readFile(path, limit: Self.maxFileBytes) {
            case .bytes(let bytes): data = bytes
            case .notFound: return .unavailable(.missing)
            case .tooLarge: return .unavailable(.tooLarge)
            case .unreadable: return .unavailable(.unreadable)
            }
            guard let text = String(data: data, encoding: .utf8) else { return .unavailable(.notUTF8) }
            let baseline = Baseline(data: data, crlf: Self.hasCRLF(data))
            baselines[id] = baseline
            damaged.remove(id)
            if let draft = store.readDraft(id) {
                if Self.encode(draft, crlf: baseline.crlf) != data { return .draft(draft) }
                store.deleteDraft(id)
            }
            return .text(text)
        }
    }

    // MARK: External changes

    /// Reads a watched file again after a watcher event and decides with `FileSync`. Queued behind every write, so an
    /// event for FlyPad's own write finds the bytes it just wrote (`ignore`), and never reads between a truncate and its
    /// write. A reload takes the new bytes (and their line endings) as the baseline; missing and unavailable drop it, so
    /// no write can recreate or overwrite the file and the file's return always reloads. A damaged file (a write of ours
    /// failed half way) is ignored: the next write puts the tab's text back. `done` runs on the main queue.
    func check(_ id: UUID, path: String, done: @escaping @MainActor @Sendable (FileSync.Decision) -> Void) {
        queue.async {
            let decision: FileSync.Decision
            if self.damaged.contains(id) {
                decision = .ignore
            } else {
                decision = self.decide(id, read: Self.readFile(path, limit: Self.maxFileBytes))
            }
            self.deliver(id, decision, to: done)
        }
    }

    /// Hands a decision to the main queue, then releases the hold `decide` took for it. The handler applies the
    /// decision synchronously (`beginReplace` for a reload), so every write queued after the release carries text
    /// accepted after it. Released even when the tab is gone meanwhile, so no hold outlives its decision.
    private func deliver(_ id: UUID, _ decision: FileSync.Decision,
                         to handler: @escaping @MainActor @Sendable (FileSync.Decision) -> Void) {
        DispatchQueue.main.async {
            MainActor.assumeIsolated { handler(decision) }
            guard decision != .ignore else { return }
            self.queue.async { self.release(id) }
        }
    }

    /// On the queue: one pending decision was applied. Never below zero (`forget` may have cleared the hold).
    private func release(_ id: UUID) {
        guard let count = held[id] else { return }
        held[id] = count > 1 ? count - 1 : nil
    }

    /// On the queue: `FileSync`'s decision for the file's new content, with its effect on the baseline. Any other
    /// decision than `ignore` holds the tab's writes until `deliver` released it.
    private func decide(_ id: UUID, read: FileSync.Read) -> FileSync.Decision {
        let decision = FileSync.decide(baseline: baselines[id]?.data, read: read)
        switch decision {
        case .ignore:
            return decision
        case .reload:
            if case .bytes(let data) = read { baselines[id] = Baseline(data: data, crlf: Self.hasCRLF(data)) }
        case .missing, .unavailable:
            baselines[id] = nil
        }
        held[id, default: 0] += 1
        return decision
    }

    /// Reads a file through any symlink, at most `limit` bytes. Only regular files: the type comes from the opened
    /// file (`fstat`), and the open never blocks (`O_NONBLOCK`), so a FIFO or a device never stalls the queue. The
    /// size is checked first, then the read stops after `limit + 1` bytes, so a file growing meanwhile is cut off too.
    private static func readFile(_ path: String, limit: Int) -> FileSync.Read {
        let fd = open(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { return errno == ENOENT || errno == ENOTDIR ? .notFound : .unreadable }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        guard isRegular(fd) else { return .unreadable }
        return read(handle, limit: limit)
    }

    /// The opened file is a regular file (`fstat` follows nothing: it is the file the descriptor points at).
    private static func isRegular(_ fd: Int32) -> Bool {
        var info = stat()
        return fstat(fd, &info) == 0 && info.st_mode & S_IFMT == S_IFREG
    }

    /// Reads `handle` from its current offset to the end, or `.tooLarge` past `limit` bytes.
    private static func read(_ handle: FileHandle, limit: Int) -> FileSync.Read {
        var info = stat()
        guard fstat(handle.fileDescriptor, &info) == 0 else { return .unreadable }
        guard Int(info.st_size) <= limit else { return .tooLarge }
        var data = Data()
        while data.count <= limit {
            let chunk: Data?
            do { chunk = try handle.read(upToCount: limit + 1 - data.count) } catch { return .unreadable }
            // nil or empty: end of file.
            guard let chunk, !chunk.isEmpty else { break }
            data.append(chunk)
        }
        return data.count > limit ? .tooLarge : .bytes(data)
    }

    // MARK: Writes

    /// Writes an untitled tab's text (atomic). `done(true)` on success.
    func writeScratch(_ id: UUID, text: String, rev: Int, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        queue.async {
            let path = self.store.scratchURL(for: id).path(percentEncoded: false)
            let ok: Bool
            do {
                try self.store.writeScratch(text, for: id)
                Log.io.notice(
                    "wrote path=\(path, privacy: .public) rev=\(rev, privacy: .public) bytes=\(text.utf8.count, privacy: .public)")
                ok = true
            } catch {
                Log.io.error(
                    "write failed path=\(path, privacy: .public) rev=\(rev, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
                ok = false
            }
            Self.report(ok, done)
        }
    }

    /// Writes a real file in place when `text` (with the baseline's line endings) differs from its baseline.
    /// Does nothing without a baseline (the file was never read). `done(true)` when the disk now holds the text.
    /// When the file no longer holds the baseline, nothing is written: `external` gets the decision on the main queue,
    /// as `check(_:path:done:)` would, and `done` is not called. While an external decision waits for the main queue,
    /// nothing is written and `done` is not called either: the text predates the decision (the external change wins).
    func writeFile(_ id: UUID, path: String, text: String, rev: Int,
                   done: @escaping @MainActor @Sendable (Bool) -> Void,
                   external: @escaping @MainActor @Sendable (FileSync.Decision) -> Void) {
        queue.async {
            if self.held[id] != nil {
                Log.io.notice("write skipped pending reload path=\(path, privacy: .public) rev=\(rev, privacy: .public)")
                return Self.report(false, done)
            }
            guard let baseline = self.baselines[id] else { return Self.report(false, done) }
            let data = Self.encode(text, crlf: baseline.crlf)
            let isDamaged = self.damaged.contains(id)
            if data == baseline.data, !isDamaged {
                Log.io.notice("write skipped unchanged path=\(path, privacy: .public) rev=\(rev, privacy: .public)")
                self.store.deleteDraft(id)
                return Self.report(true, done)
            }
            var truncated = false
            do {
                // A damaged file differs from its baseline by design: the write puts the tab's text back.
                if let changed = try Self.writeInPlace(data, path: path, expected: isDamaged ? nil : baseline.data,
                                                       truncated: &truncated) {
                    let decision = self.decide(id, read: changed)
                    Log.io.notice("write skipped external change path=\(path, privacy: .public) rev=\(rev, privacy: .public)")
                    self.deliver(id, decision, to: external)
                    return
                }
                self.baselines[id] = Baseline(data: data, crlf: baseline.crlf)
                self.damaged.remove(id)
                self.store.deleteDraft(id)
                Log.io.notice(
                    "wrote path=\(path, privacy: .public) rev=\(rev, privacy: .public) bytes=\(data.count, privacy: .public)")
                Self.report(true, done)
            } catch {
                if truncated || isDamaged { self.damaged.insert(id) }
                Log.io.error(
                    "write failed path=\(path, privacy: .public) rev=\(rev, privacy: .public) reason=\(Self.describe(error), privacy: .public) damaged=\(self.damaged.contains(id), privacy: .public)")
                Self.report(false, done)
            }
        }
    }

    /// Opens the existing regular file (through a symlink; never creates it, never blocks on a FIFO), checks free
    /// space, then truncates and writes (or, when damaged, writes from offset 0 and cuts the tail), and reads it back.
    /// With `expected` (not damaged), the file is read through the same descriptor right before the truncate, after
    /// the free-space check (which can take a while): when it no longer holds `expected`, nothing is written and its
    /// content is returned. Nil once written.
    private static func writeInPlace(_ data: Data, path: String, expected: Data?, truncated: inout Bool) throws
        -> FileSync.Read? {
        let url = URL(filePath: path)
        let fd = open(path, O_RDWR | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else {
            if expected != nil, errno == ENOENT || errno == ENOTDIR { return .notFound }
            throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
        }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? handle.close() }
        guard isRegular(fd) else {
            if expected != nil { return .unreadable }
            throw WriteError.notRegular
        }
        let values = try? url.resolvingSymlinksInPath()
            .resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey, .volumeAvailableCapacityKey])
        // Important usage is 0, not nil, where macOS can't tell (WebDAV, small APFS and ExFAT disks): then the plain
        // capacity counts. Some volumes report neither: then the write is attempted.
        let important = values?.volumeAvailableCapacityForImportantUsage ?? 0
        let available = important > 0 ? important : values?.volumeAvailableCapacity.map(Int64.init)
        if let available, available < Int64(data.count) { throw WriteError.noSpace }
        if let expected {
            let current = read(handle, limit: maxFileBytes)
            guard current == .bytes(expected) else { return current }
        }
        if expected == nil {
            try handle.seek(toOffset: 0)
            try handle.write(contentsOf: data)
            try handle.truncate(atOffset: UInt64(data.count))
        } else {
            truncated = true
            try handle.truncate(atOffset: 0)
            try handle.write(contentsOf: data)
        }
        try handle.close()
        // Capped at the new size: a text over `maxFileBytes` typed in the editor still reads back.
        guard readFile(path, limit: max(data.count, maxFileBytes)) == .bytes(data) else { throw WriteError.readBack }
        return nil
    }

    /// Keeps a real file's edited text as a draft (not the file itself): written when it differs from the baseline
    /// (with its line endings), deleted when it matches again. `done(dirty)` on the main queue. Without a baseline
    /// (the file was never read) nothing happens and `done` is not called.
    func writeDraft(_ id: UUID, text: String, rev: Int, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        queue.async {
            guard let baseline = self.baselines[id] else { return }
            let dirty = Self.encode(text, crlf: baseline.crlf) != baseline.data
            if dirty {
                do {
                    try self.store.writeDraft(text, for: id)
                    Log.io.notice("draft written tabId=\(id.uuidString, privacy: .public) rev=\(rev, privacy: .public)")
                } catch {
                    Log.io.error("draft failed reason=\(Self.describe(error), privacy: .public)")
                }
            } else {
                self.store.deleteDraft(id)
            }
            Self.report(dirty, done)
        }
    }

    // MARK: Rename and Save As

    /// Renames a real file's tab on disk (Rename), after every write already queued. Never replaces a file: a target
    /// that exists already (other than the same file with another case) fails. The baseline stays (same bytes).
    /// `done(true)` on the main queue once renamed.
    func rename(id: UUID, from: String, to: String, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        queue.async {
            let manager = FileManager.default
            let ok: Bool
            if manager.fileExists(atPath: to), !Self.isSameFile(from, to) {
                Log.io.error("rename failed from=\(from, privacy: .public) to=\(to, privacy: .public) reason=exists")
                ok = false
            } else {
                do {
                    try manager.moveItem(atPath: from, toPath: to)
                    Log.io.notice("renamed from=\(from, privacy: .public) to=\(to, privacy: .public)")
                    ok = true
                } catch {
                    Log.io.error(
                        "rename failed from=\(from, privacy: .public) to=\(to, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
                    ok = false
                }
            }
            Self.report(ok, done)
        }
    }

    /// Writes a tab's text to `path` (Save, Save As), after every write already queued: creates the file or replaces
    /// it (the save panel asked), LF line endings. On success the bytes become the tab's baseline, so its later edits
    /// write the file in place; the tab's earlier disk state (damaged, pending decisions) is dropped. `done(true)` on
    /// the main queue once written.
    func saveFile(_ id: UUID, path: String, text: String, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        queue.async {
            let data = Self.encode(text, crlf: false)
            let ok: Bool
            do {
                try data.write(to: URL(filePath: path), options: .atomic)
                self.baselines[id] = Baseline(data: data, crlf: false)
                self.damaged.remove(id)
                self.held[id] = nil
                self.store.deleteDraft(id)
                Log.io.notice("saved path=\(path, privacy: .public) bytes=\(data.count, privacy: .public)")
                ok = true
            } catch {
                Log.io.error("save failed path=\(path, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
                ok = false
            }
            Self.report(ok, done)
        }
    }

    /// An untitled tab saved as a real file: its scratch file is deleted, after every write already queued.
    func deleteScratch(_ id: UUID) {
        queue.async {
            let url = self.store.scratchURL(for: id)
            let path = url.path(percentEncoded: false)
            guard FileManager.default.fileExists(atPath: path) else { return }
            do {
                try FileManager.default.removeItem(at: url)
                Log.io.notice("deleted path=\(path, privacy: .public)")
            } catch {
                Log.io.error("delete failed path=\(path, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
            }
        }
    }

    /// Both paths name the same file (a rename that only changes case on a case-insensitive volume).
    private static func isSameFile(_ first: String, _ second: String) -> Bool {
        var a = stat()
        var b = stat()
        return stat(first, &a) == 0 && stat(second, &b) == 0 && a.st_dev == b.st_dev && a.st_ino == b.st_ino
    }

    // MARK: Closing

    /// A closed untitled tab: moved to the Trash when its file holds text, else deleted. `text`: the tab's last text
    /// (nil when it was never read); written first when the file lacks it (an earlier write failed).
    func closeScratch(_ id: UUID, text: String?) {
        queue.async {
            let url = self.store.scratchURL(for: id)
            let path = url.path(percentEncoded: false)
            let manager = FileManager.default
            let onDisk = manager.fileExists(atPath: path) ? try? self.store.readScratch(id) : nil
            if let text, !Self.isBlank(text), text != onDisk {
                try? self.store.writeScratch(text, for: id)
            }
            guard manager.fileExists(atPath: path) else { return }
            do {
                // Deleted only when read as blank; a file that cannot be read goes to the Trash too.
                if let disk = try? self.store.readScratch(id), Self.isBlank(disk) {
                    try manager.removeItem(at: url)
                    Log.io.notice("deleted path=\(path, privacy: .public)")
                } else {
                    var resulting: NSURL?
                    try manager.trashItem(at: url, resultingItemURL: &resulting)
                    Log.io.notice(
                        "trash resultingItemURL=\(resulting?.path ?? "?", privacy: .public) path=\(path, privacy: .public)")
                }
            } catch {
                Log.io.error(
                    "close failed path=\(path, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
            }
        }
    }

    /// A closed real-file tab: drops its disk state after the writes already queued.
    func forget(_ id: UUID) {
        queue.async {
            self.baselines[id] = nil
            self.damaged.remove(id)
            self.held[id] = nil
            self.store.deleteDraft(id)
        }
    }

    /// Calls `done` on the main queue once every job queued before it ran (quit).
    func whenIdle(_ done: @escaping @MainActor @Sendable () -> Void) {
        queue.async { DispatchQueue.main.async { MainActor.assumeIsolated { done() } } }
    }

    // MARK: Helpers

    private static func report(_ ok: Bool, _ done: @escaping @MainActor @Sendable (Bool) -> Void) {
        DispatchQueue.main.async { MainActor.assumeIsolated { done(ok) } }
    }

    /// UTF-8 bytes with LF line endings, or CRLF when the baseline used them. Works on bytes: in Swift "\r\n" is
    /// one `Character`, and the page may already return CRLF (Crepe's `preserveSource`), so this never makes
    /// "\r\r\n".
    static func encode(_ text: String, crlf: Bool) -> Data {
        let bytes = Array(text.utf8)
        var out: [UInt8] = []
        out.reserveCapacity(bytes.count + (crlf ? bytes.count / 16 : 0))
        for (index, byte) in bytes.enumerated() {
            if byte == 0x0D, index + 1 < bytes.count, bytes[index + 1] == 0x0A { continue }
            if byte == 0x0A, crlf { out.append(0x0D) }
            out.append(byte)
        }
        return Data(out)
    }

    private static func hasCRLF(_ data: Data) -> Bool {
        var previous: UInt8 = 0
        for byte in data {
            if previous == 0x0D, byte == 0x0A { return true }
            previous = byte
        }
        return false
    }

    private static func isBlank(_ text: String) -> Bool {
        text.allSatisfy(\.isWhitespace)
    }

    /// A short reason for the log (no user text: errors carry paths and codes only).
    private static func describe(_ error: Error) -> String {
        switch error {
        case WriteError.noSpace: return "noSpace"
        case WriteError.readBack: return "readBack"
        case WriteError.notRegular: return "notRegular"
        default:
            let error = error as NSError
            return "\(error.domain)#\(error.code)"
        }
    }
}
