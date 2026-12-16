// What an open real file's tab does after its file changed on disk. Pure (compiled into the test target): the caller
// reads the file and keeps the baseline.
import Foundation

enum FileSync {
    /// The file as read again after a watcher event.
    enum Read: Equatable, Sendable {
        case bytes(Data)
        case notFound
        /// Over `DocumentIO.maxFileBytes` (not read).
        case tooLarge
        case unreadable
    }

    enum Decision: Equatable, Sendable {
        /// The disk holds the baseline: FlyPad's own write, or a change that left the bytes as they were.
        case ignore
        /// Someone else changed the file: the tab takes this text.
        case reload(String)
        /// The file is gone (deleted, or moved away): the tab keeps its text but is never written.
        case missing
        /// The new content cannot be edited (not UTF-8, too large, unreadable): the tab loses its editor and is never
        /// written, so the next autosave can never overwrite what the other app wrote.
        case unavailable(Document.UnavailableReason)
    }

    /// `baseline`: the bytes FlyPad last read or wrote for the tab; nil when it has none (the file was missing or
    /// unavailable), so any readable content reloads.
    static func decide(baseline: Data?, read: Read) -> Decision {
        switch read {
        case .notFound:
            return .missing
        case .tooLarge:
            return .unavailable(.tooLarge)
        case .unreadable:
            return .unavailable(.unreadable)
        case .bytes(let data):
            if data == baseline { return .ignore }
            guard let text = String(data: data, encoding: .utf8) else { return .unavailable(.notUTF8) }
            return .reload(text)
        }
    }
}
