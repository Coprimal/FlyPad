import Foundation
import Testing

@Suite struct SessionStoreTests {
    /// A base folder that does not exist yet, so the store's own folder creation is exercised.
    private func makeBase() -> URL {
        FileManager.default.temporaryDirectory
            .appending(path: "FlyPadTests-\(UUID().uuidString)", directoryHint: .isDirectory)
    }

    @Test func sessionAndScratchTextRoundTrip() throws {
        let base = makeBase()
        defer { try? FileManager.default.removeItem(at: base) }
        let scratch = Document(kind: .scratch, mode: .wysiwyg)
        let file = Document(kind: .file, path: "/tmp/notes.md", mode: .source)
        let code = Document(kind: .file, path: "/tmp/main.swift")
        let settings = Document(kind: .settings)
        let session = Session(tabs: [scratch, file, code, settings], activeTab: code.id)
        let text = "# Ghi chú\r\nđã lưu ✓\n"

        let store = SessionStore(base: base)
        try store.save(session)
        try store.writeScratch(text, for: scratch.id)

        let reopened = SessionStore(base: base)
        #expect(reopened.load() == session)
        #expect(try reopened.readScratch(scratch.id) == text)
    }

    @Test func corruptSessionFallsBackToEmptyAndKeepsScratch() throws {
        let base = makeBase()
        defer { try? FileManager.default.removeItem(at: base) }
        let store = SessionStore(base: base)
        let id = UUID()
        try store.writeScratch("keep me", for: id)
        try Data("{\"tabs\": [ not json".utf8).write(to: store.sessionURL)

        #expect(store.load() == .empty)
        #expect(FileManager.default.fileExists(atPath: store.scratchURL(for: id).path(percentEncoded: false)))
        #expect(try store.readScratch(id) == "keep me")
    }
}
