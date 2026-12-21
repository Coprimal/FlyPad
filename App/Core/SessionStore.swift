// The open tabs and the untitled tabs' text on disk. Pure Foundation (compiled into the test target).
import Foundation

/// The tabs in order, the active one and the Explorer sidebar's state.
struct Session: Equatable, Codable, Sendable {
    var tabs: [Document]
    var activeTab: UUID?
    /// Nil (left out of the JSON) when the sidebar has nothing to keep. Optional, so an older session still loads.
    var explorer: ExplorerSession?

    static let empty = Session(tabs: [], activeTab: nil)
}

/// The Explorer sidebar's state. Every key is optional and left out of the JSON when nil, so each is set only when
/// it differs from its default.
struct ExplorerSession: Equatable, Codable, Sendable {
    /// The open folder's path.
    var folder: String?
    /// The expanded folders, relative to `folder` with "/" separators.
    var expanded: [String]?
    /// Set only when it differs from "shown iff a folder is open".
    var visible: Bool?
    /// The sidebar's width in points; nil: the default width.
    var width: Double?
}

/// Reads and writes `<base>/session.json` and `<base>/Scratch/<id>.md`. Stateless and synchronous, so it can run on
/// the I/O queue and also on the main thread at quit. Every write is atomic: a crash leaves the old file or the new
/// one.
struct SessionStore: Sendable {
    let base: URL

    init(base: URL) {
        self.base = base
    }

    var sessionURL: URL { base.appending(path: "session.json", directoryHint: .notDirectory) }
    var scratchDirectory: URL { base.appending(path: "Scratch", directoryHint: .isDirectory) }

    var draftsDirectory: URL { base.appending(path: "Drafts", directoryHint: .isDirectory) }

    func draftURL(for id: UUID) -> URL {
        draftsDirectory.appending(path: "\(id.uuidString).txt", directoryHint: .notDirectory)
    }

    func scratchURL(for id: UUID) -> URL {
        scratchDirectory.appending(path: "\(id.uuidString).md", directoryHint: .notDirectory)
    }

    /// The saved session, or an empty one when there is none or it cannot be read or decoded. Never writes or
    /// deletes anything, so a corrupt file costs the tab list but no scratch text.
    func load() -> Session {
        guard let data = try? Data(contentsOf: sessionURL),
              let session = try? JSONDecoder().decode(Session.self, from: data) else { return .empty }
        return session
    }

    func save(_ session: Session) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(session)
        // `.atomic` writes into the parent folder, which does not exist on first launch.
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        try data.write(to: sessionURL, options: .atomic)
    }

    /// An untitled tab gets its file at its first edit, so no file yet means empty text.
    func readScratch(_ id: UUID) throws -> String {
        let url = scratchURL(for: id)
        guard FileManager.default.fileExists(atPath: url.path(percentEncoded: false)) else { return "" }
        return try String(contentsOf: url, encoding: .utf8)
    }

    func writeScratch(_ text: String, for id: UUID) throws {
        try FileManager.default.createDirectory(at: scratchDirectory, withIntermediateDirectories: true)
        try Data(text.utf8).write(to: scratchURL(for: id), options: .atomic)
    }

    /// A real file's unsaved text, kept beside the session so a relaunch brings it back. Nil when there is none.
    func readDraft(_ id: UUID) -> String? {
        try? String(contentsOf: draftURL(for: id), encoding: .utf8)
    }

    func writeDraft(_ text: String, for id: UUID) throws {
        try FileManager.default.createDirectory(at: draftsDirectory, withIntermediateDirectories: true)
        try Data(text.utf8).write(to: draftURL(for: id), options: .atomic)
    }

    func deleteDraft(_ id: UUID) {
        try? FileManager.default.removeItem(at: draftURL(for: id))
    }
}
