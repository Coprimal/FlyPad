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

    @Test func sessionWithoutPinnedOrCustomTitleStillLoads() throws {
        let id = UUID()
        let json = """
            {"activeTab": "\(id.uuidString)",
             "tabs": [{"id": "\(id.uuidString)", "kind": "scratch", "mode": "wysiwyg"},
                      {"id": "\(UUID().uuidString)", "kind": "file", "path": "/tmp/a.md"}]}
            """
        let session = try JSONDecoder().decode(Session.self, from: Data(json.utf8))
        #expect(session.tabs.count == 2)
        #expect(session.activeTab == id)
        #expect(session.tabs.allSatisfy { !$0.pinned && $0.customTitle == nil })
        #expect(session.tabs[1].path == "/tmp/a.md")
    }

    @Test func pinnedAndCustomTitleRoundTrip() throws {
        let base = makeBase()
        defer { try? FileManager.default.removeItem(at: base) }
        let pinned = Document(kind: .settings, pinned: true)
        let named = Document(kind: .scratch, mode: .source, customTitle: "Groceries")
        let plain = Document(kind: .file, path: "/tmp/b.md")
        let session = Session(tabs: [pinned, named, plain], activeTab: named.id)

        let store = SessionStore(base: base)
        try store.save(session)
        #expect(store.load() == session)
        // The defaults are left out of the file.
        let text = try String(contentsOf: store.sessionURL, encoding: .utf8)
        #expect(text.components(separatedBy: "pinned").count == 2)
        #expect(text.components(separatedBy: "customTitle").count == 2)
    }

    @Test func sessionWithoutPreviewOrExplorerStillLoads() throws {
        let id = UUID()
        let json = """
            {"activeTab": "\(id.uuidString)",
             "tabs": [{"id": "\(id.uuidString)", "kind": "file", "path": "/tmp/a.md"}]}
            """
        let session = try JSONDecoder().decode(Session.self, from: Data(json.utf8))
        #expect(session.explorer == nil)
        #expect(session.tabs.map(\.preview) == [false])
    }

    @Test func previewAndExplorerRoundTripAndAreLeftOutWhenDefault() throws {
        let base = makeBase()
        defer { try? FileManager.default.removeItem(at: base) }
        let preview = Document(kind: .file, path: "/tmp/r/a.md", preview: true)
        let explorer = ExplorerSession(folder: "/tmp/r", expanded: ["src", "src/lib"], visible: false, width: 240)
        let session = Session(tabs: [preview], activeTab: preview.id, explorer: explorer)

        let store = SessionStore(base: base)
        try store.save(session)
        #expect(store.load() == session)

        try store.save(Session(tabs: [Document(kind: .file, path: "/tmp/r/b.md")], activeTab: nil))
        let text = try String(contentsOf: store.sessionURL, encoding: .utf8)
        #expect(!text.contains("preview"))
        #expect(!text.contains("explorer"))
    }

    @Test func draftRoundTripAndDelete() throws {
        let base = makeBase()
        defer { try? FileManager.default.removeItem(at: base) }
        let store = SessionStore(base: base)
        let id = UUID()
        #expect(store.readDraft(id) == nil)

        try store.writeDraft("chưa lưu ✓\n", for: id)
        #expect(SessionStore(base: base).readDraft(id) == "chưa lưu ✓\n")

        store.deleteDraft(id)
        #expect(store.readDraft(id) == nil)
    }
}
