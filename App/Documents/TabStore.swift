// The open tabs: their documents, their text (Swift owns it; the page keeps it only while a tab's editor is live),
// the active tab and the saved session.
import Foundation
import os

/// Owns the documents and their text. The tab list comes from `session.json` at once (a tiny file); the texts (scratch
/// files and real files) are read on `DocumentIO`'s queue, and `text(_:)` waits for them. Every accepted edit is
/// written there too (`DocumentIO` decides how). The session is saved 0.3 s after a change (one one-shot work item)
/// on its own serial queue, and synchronously by `saveNow()` at quit: kept apart from the text queue, so the
/// synchronous save at quit never waits behind a slow file write. There is always at least one tab.
@MainActor
@Observable
final class TabStore {
    static let saveDelay: TimeInterval = 0.3
    static let settingsTitle = "Settings"

    private(set) var tabs: [Document] = []
    private(set) var activeId: UUID?
    /// Tabs whose last write failed ("Not saved"): their text is only in memory.
    private(set) var unsaved: Set<UUID> = []

    var activeDocument: Document? { activeId.flatMap(document) }

    @ObservationIgnored private let sessionStore: SessionStore
    @ObservationIgnored private let io: DocumentIO
    @ObservationIgnored private var texts: [UUID: String] = [:]
    /// The last rev Swift saw or set per tab: a `changed` is applied only with a greater one.
    @ObservationIgnored private var revs: [UUID: Int] = [:]
    /// `replace` calls in flight per tab: `changed` is dropped until they resolve, so an edit posted while a replace
    /// waits on the page's queue never lands over the replaced text.
    @ObservationIgnored private var replacing: [UUID: Int] = [:]
    /// Tabs removed from the list whose editor is still being flushed: their last edit is still written.
    @ObservationIgnored private var closing: [UUID: Document] = [:]
    /// "Untitled N" of each untitled tab: the smallest number no other open untitled tab has, given again in tab order
    /// at restore (so numbers can shift after a relaunch when an earlier untitled tab was closed).
    @ObservationIgnored private var untitledNumbers: [UUID: Int] = [:]
    /// Reads the restored tabs' texts; nil once done.
    @ObservationIgnored private var loading: Task<Void, Never>?
    /// Reads of files opened since launch (drop, Debug `open`), per tab, until done.
    @ObservationIgnored private var reads: [UUID: Task<Void, Never>] = [:]
    @ObservationIgnored private var pendingSave: DispatchWorkItem?
    @ObservationIgnored private let saveQueue = DispatchQueue(label: "com.math2it.flypad.session", qos: .utility)
    /// Watches every real file's tab, whatever its state, so a missing or unreadable file coming back reloads.
    @ObservationIgnored private var watcher: FileWatcher?
    /// The paths last given to the watcher.
    @ObservationIgnored private var watchedPaths: Set<String> = []

    /// A file changed by another app was reloaded into the tab (Swift's text is not set yet): the panel model sends
    /// it to the page with `beginReplace` → `replace` → `endReplace`.
    @ObservationIgnored var onReload: ((_ id: UUID, _ text: String) -> Void)?
    /// A tab gained or lost its editor after an external change (unavailable ↔ ok).
    @ObservationIgnored var onEditorChange: ((_ id: UUID) -> Void)?

    init(sessionStore: SessionStore) {
        self.sessionStore = sessionStore
        io = DocumentIO(store: sessionStore)
        watcher = FileWatcher { [weak self] path in self?.fileChanged(path) }
        restore()
    }

    func document(_ id: UUID) -> Document? {
        tabs.first { $0.id == id }
    }

    func index(of id: UUID) -> Int? {
        tabs.firstIndex { $0.id == id }
    }

    /// The tab's text, once the launch reads and its own read (an opened file) are done.
    func text(_ id: UUID) async -> String {
        await loading?.value
        await reads[id]?.value
        return texts[id] ?? ""
    }

    func rev(_ id: UUID) -> Int {
        revs[id] ?? 0
    }

    /// The editor for a document: untitled tabs and `.md`/`.markdown` files are Markdown, other files code. Nil for a
    /// tab that never gets an editor (Settings, or a file that could not be read).
    func editorKind(_ document: Document) -> EditorTabKind? {
        // A missing file keeps its editor and text; it is just never written.
        guard Self.hasEditor(document.state) else { return nil }
        switch document.kind {
        case .scratch: return .markdown
        case .settings: return nil
        case .file:
            let ext = URL(filePath: document.path ?? "").pathExtension.lowercased()
            return ext == "md" || ext == "markdown" ? .markdown : .code
        }
    }

    // MARK: Changes

    /// A new untitled Markdown tab at the end, made active, in the default Markdown mode (Settings).
    @discardableResult
    func newTab() -> UUID {
        let document = Document(kind: .scratch, mode: Preferences.defaultMarkdownMode)
        insertUntitled(document, text: "")
        activeId = document.id
        scheduleSave()
        return document.id
    }

    /// A real file's tab, made active: the open tab whose path resolves to the same file, else a new tab at the end
    /// whose text is read on DocumentIO's queue like a restored one (same size limit and reasons, so a file that cannot
    /// be read becomes `unavailable` and gets no editor). Reading never writes: a write needs a later user edit.
    @discardableResult
    func open(_ url: URL) -> UUID {
        let path = url.standardized.path(percentEncoded: false)
        let resolved = Self.resolvedPath(path)
        if let existing = tabs.first(where: { $0.kind == .file && $0.path.map(Self.resolvedPath) == resolved }) {
            Log.tabs.notice(
                "open existing path=\(path, privacy: .public) tabId=\(existing.id.uuidString, privacy: .public)")
            select(existing.id)
            return existing.id
        }
        var document = Document(kind: .file, path: path, title: url.lastPathComponent)
        if editorKind(document) == .markdown { document.mode = Preferences.defaultMarkdownMode }
        let id = document.id
        tabs.append(document)
        activeId = id
        Log.tabs.notice("open path=\(path, privacy: .public) tabId=\(id.uuidString, privacy: .public)")
        let io = io
        reads[id] = Task { [weak self] in
            let results = await io.read([(id, .file, path)])
            self?.reads[id] = nil
            for (id, result) in results { self?.loaded(id, result) }
        }
        watchFiles()
        scheduleSave()
        return id
    }

    /// The Settings tab, made active: the open one (at most one), else a new one at the end.
    @discardableResult
    func openSettings() -> UUID {
        if let existing = tabs.first(where: { $0.kind == .settings }) {
            Log.tabs.notice("activate tabId=\(existing.id.uuidString, privacy: .public) kind=settings")
            select(existing.id)
            return existing.id
        }
        let document = Document(kind: .settings, title: Self.settingsTitle)
        tabs.append(document)
        activeId = document.id
        Log.tabs.notice("open kind=settings tabId=\(document.id.uuidString, privacy: .public)")
        scheduleSave()
        return document.id
    }

    func select(_ id: UUID) {
        guard id != activeId, document(id) != nil else { return }
        activeId = id
        scheduleSave()
    }

    /// Removes the tab from the list. When it was active, the tab now at its place (else the one before) becomes
    /// active; closing the last tab leaves one fresh untitled tab. Its text stays until `finishClose(_:)`, so the edit
    /// its editor still holds (flushed by the caller) is written first.
    func close(_ id: UUID) {
        guard let index = index(of: id) else { return }
        closing[id] = tabs.remove(at: index)
        unsaved.remove(id)
        untitledNumbers[id] = nil
        watchFiles()
        if tabs.isEmpty {
            newTab()
            return
        }
        if activeId == id {
            activeId = tabs[min(index, tabs.count - 1)].id
        }
        scheduleSave()
    }

    func setMode(_ id: UUID, _ mode: Document.Mode) {
        guard let index = index(of: id), tabs[index].mode != nil, tabs[index].mode != mode else { return }
        tabs[index].mode = mode
        scheduleSave()
    }

    /// After a closed tab's editor was flushed: its untitled file goes to the Trash (or is deleted when empty), a real
    /// file's disk state is dropped. Every write queued before runs first.
    func finishClose(_ id: UUID) {
        guard let document = closing.removeValue(forKey: id) else { return }
        let text = texts.removeValue(forKey: id)
        revs[id] = nil
        replacing[id] = nil
        switch document.kind {
        case .scratch: io.closeScratch(id, text: text)
        case .file: io.forget(id)
        case .settings: break
        }
    }

    /// Quit: closes still waiting for their flush finish now (the quit flush took their edits).
    func finishPendingCloses() {
        for id in Array(closing.keys) { finishClose(id) }
    }

    /// A user edit from the page (`changed`, a flush, an eviction), then written to disk. Dropped unless its rev is
    /// greater than the last one Swift saw or set, so a late push never undoes a newer text, and while a `replace` for
    /// the tab is in flight.
    func apply(_ edit: EditorEdit) {
        guard let id = UUID(uuidString: edit.tabId), let document = document(id) ?? closing[id] else { return }
        guard edit.rev > rev(id), replacing[id] == nil else {
            Log.tabs.notice(
                "changed dropped tabId=\(edit.tabId, privacy: .public) rev=\(edit.rev, privacy: .public) last=\(self.rev(id), privacy: .public) replacing=\(self.replacing[id] != nil, privacy: .public)")
            return
        }
        texts[id] = edit.text
        revs[id] = edit.rev
        Log.tabs.notice(
            "changed tabId=\(edit.tabId, privacy: .public) rev=\(edit.rev, privacy: .public) bytes=\(edit.text.utf8.count, privacy: .public)")
        if document.kind == .scratch, let index = index(of: id) { updateTitle(at: index) }
        write(document, text: edit.text, rev: edit.rev)
    }

    /// Sets an external text (a reload, Task 4.5) and returns the rev to pass to the page's `replace`. `changed` for
    /// the tab is dropped until `endReplace(_:)`, called once that `replace` resolved.
    func beginReplace(_ id: UUID, text: String) -> Int {
        let rev = rev(id) + 1
        texts[id] = text
        revs[id] = rev
        replacing[id, default: 0] += 1
        return rev
    }

    func endReplace(_ id: UUID) {
        guard let count = replacing[id] else { return }
        replacing[id] = count > 1 ? count - 1 : nil
    }

    /// Calls `done` once every queued read and write ran (quit).
    func whenWritten(_ done: @escaping @MainActor @Sendable () -> Void) {
        io.whenIdle(done)
    }

    // MARK: Disk

    /// Queues the write of an accepted edit: untitled tabs always, real files only while they are `ok`.
    private func write(_ document: Document, text: String, rev: Int) {
        let id = document.id
        let done: @MainActor @Sendable (Bool) -> Void = { [weak self] ok in self?.writeFinished(id, ok: ok) }
        switch document.kind {
        case .scratch:
            io.writeScratch(id, text: text, rev: rev, done: done)
        case .file:
            guard let path = document.path else { return }
            guard document.state == .ok else {
                // Never recreates a missing file or overwrites one that cannot be edited.
                Log.io.notice("write skipped state=\(Self.stateName(document.state), privacy: .public) path=\(path, privacy: .public) rev=\(rev, privacy: .public)")
                return
            }
            io.writeFile(id, path: path, text: text, rev: rev, done: done) { [weak self] decision in
                self?.externalChange(id, path: path, decision)
            }
        case .settings:
            break
        }
    }

    /// Results arrive in write order, so the last one decides the mark.
    private func writeFinished(_ id: UUID, ok: Bool) {
        guard document(id) != nil else { return }
        if ok {
            unsaved.remove(id)
        } else {
            unsaved.insert(id)
        }
    }

    // MARK: Session

    /// Writes the session now, after any save already queued. For quit: a change inside the 0.3 s delay is kept.
    func saveNow() {
        pendingSave?.cancel()
        pendingSave = nil
        let session = Session(tabs: tabs, activeTab: activeId)
        let store = sessionStore
        saveQueue.sync { Self.write(session, to: store) }
    }

    private func scheduleSave() {
        pendingSave?.cancel()
        let item = DispatchWorkItem { [weak self] in
            MainActor.assumeIsolated { self?.saveLater() }
        }
        pendingSave = item
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.saveDelay, execute: item)
    }

    private func saveLater() {
        pendingSave = nil
        let session = Session(tabs: tabs, activeTab: activeId)
        let store = sessionStore
        saveQueue.async { Self.write(session, to: store) }
    }

    private nonisolated static func write(_ session: Session, to store: SessionStore) {
        do {
            try store.save(session)
            Log.tabs.notice("session saved tabs=\(session.tabs.count, privacy: .public)")
        } catch {
            Log.tabs.error("session save failed error=\(String(describing: error), privacy: .public)")
        }
    }

    // MARK: Restore

    /// The tab list from `session.json` (or one fresh untitled tab), then the texts off the main thread.
    private func restore() {
        let session = sessionStore.load()
        for var document in session.tabs {
            if document.kind == .scratch {
                insertUntitled(document, text: nil)
                continue
            }
            if document.kind == .file, let path = document.path {
                document.title = URL(filePath: path).lastPathComponent
            }
            if document.kind == .settings {
                // At most one Settings tab.
                guard !tabs.contains(where: { $0.kind == .settings }) else { continue }
                document.title = Self.settingsTitle
            }
            tabs.append(document)
        }
        guard !tabs.isEmpty else {
            newTab()
            return
        }
        activeId = session.activeTab.flatMap { document($0)?.id } ?? tabs[0].id
        Log.tabs.notice("session restored tabs=\(self.tabs.count, privacy: .public)")
        watchFiles()
        let entries = tabs.map { ($0.id, $0.kind, $0.path) }
        let io = io
        loading = Task { [weak self] in
            let results = await io.read(entries)
            self?.finishLoading(results)
        }
    }

    private func finishLoading(_ results: [(UUID, DocumentIO.ReadResult)]) {
        loading = nil
        for (id, result) in results { loaded(id, result) }
    }

    /// A restored or opened tab's read finished.
    private func loaded(_ id: UUID, _ result: DocumentIO.ReadResult) {
        guard let index = index(of: id) else { return }
        switch result {
        case .text(let text):
            // A tab edited before its read finished keeps the edit.
            if texts[id] == nil { texts[id] = text }
            if tabs[index].kind == .scratch { updateTitle(at: index) }
        case .unavailable(let reason):
            tabs[index].state = .unavailable(reason)
            Log.tabs.notice(
                "unavailable path=\(self.tabs[index].path ?? "scratch", privacy: .public) reason=\(reason.rawValue, privacy: .public)")
        }
    }

    // MARK: External changes

    /// Gives the watcher the real files' paths when they changed.
    private func watchFiles() {
        let paths = Set(tabs.filter { $0.kind == .file }.compactMap(\.path))
        guard paths != watchedPaths else { return }
        watchedPaths = paths
        watcher?.watch(paths)
    }

    /// The watcher saw `path` change: re-read it on DocumentIO's queue (after its launch or open read) and apply the
    /// decision.
    private func fileChanged(_ path: String) {
        for document in tabs where document.kind == .file && document.path == path {
            let id = document.id
            let io = io
            let check = { [weak self] in
                io.check(id, path: path) { decision in self?.externalChange(id, path: path, decision) }
            }
            if loading == nil, reads[id] == nil {
                check()
            } else {
                Task { [weak self] in
                    await self?.loading?.value
                    await self?.reads[id]?.value
                    check()
                }
            }
        }
    }

    private func externalChange(_ id: UUID, path: String, _ decision: FileSync.Decision) {
        guard let index = index(of: id), tabs[index].path == path else { return }
        let before = tabs[index].state
        switch decision {
        case .ignore:
            Log.watch.notice("ignore path=\(path, privacy: .public)")
        case .reload(let text):
            tabs[index].state = .ok
            // The text now matches the disk.
            unsaved.remove(id)
            Log.watch.notice("reload path=\(path, privacy: .public) bytes=\(text.utf8.count, privacy: .public)")
            onReload?(id, text)
        case .missing:
            // A file that was never loaded stays unavailable: there is no text to keep.
            if before == .ok { tabs[index].state = .missing }
            Log.watch.notice("missing path=\(path, privacy: .public)")
        case .unavailable(let reason):
            tabs[index].state = .unavailable(reason)
            Log.watch.notice("unavailable path=\(path, privacy: .public) reason=\(reason.rawValue, privacy: .public)")
        }
        if Self.hasEditor(before) != Self.hasEditor(tabs[index].state) { onEditorChange?(id) }
    }

    private static func hasEditor(_ state: Document.State) -> Bool {
        state == .ok || state == .missing
    }

    private static func stateName(_ state: Document.State) -> String {
        switch state {
        case .ok: "ok"
        case .missing: "missing"
        case .unavailable(let reason): "unavailable-\(reason.rawValue)"
        }
    }

    /// The same file through any symlink (`/tmp` and `/private/tmp` too), for spotting a file that is already open.
    private static func resolvedPath(_ path: String) -> String {
        URL(filePath: path).resolvingSymlinksInPath().path(percentEncoded: false)
    }

    // MARK: Titles

    /// Appends an untitled tab with the smallest free "Untitled N". `text` nil: still being read.
    private func insertUntitled(_ document: Document, text: String?) {
        let used = Set(untitledNumbers.values)
        untitledNumbers[document.id] = (1...).first { !used.contains($0) }
        tabs.append(document)
        if let text { texts[document.id] = text }
        updateTitle(at: tabs.count - 1)
    }

    private func updateTitle(at index: Int) {
        let id = tabs[index].id
        let title = Self.title(fromMarkdown: texts[id] ?? "") ?? "Untitled \(untitledNumbers[id] ?? 1)"
        if tabs[index].title != title { tabs[index].title = title }
    }

    /// The first ATX heading's text, else the first non-blank line, at most 40 characters; nil when there is none.
    nonisolated static func title(fromMarkdown text: String) -> String? {
        var firstLine: String?
        var heading: String?
        text.enumerateLines { line, stop in
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            guard !trimmed.isEmpty else { return }
            if trimmed.hasPrefix("#") {
                let marks = trimmed.prefix { $0 == "#" }
                let rest = trimmed.dropFirst(marks.count)
                if marks.count <= 6, rest.isEmpty || rest.first == " " {
                    let words = rest.trimmingCharacters(in: .whitespaces)
                        .replacing(/\s+#+$/, with: "")
                    if !words.isEmpty {
                        heading = words
                        stop = true
                        return
                    }
                }
            }
            if firstLine == nil { firstLine = trimmed }
        }
        guard let title = heading ?? firstLine else { return nil }
        return title.count > 40 ? String(title.prefix(40)) + "…" : title
    }
}
