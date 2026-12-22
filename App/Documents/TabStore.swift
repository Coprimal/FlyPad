// The open tabs: their documents, their text (Swift owns it; the page keeps it only while a tab's editor is live),
// the active tab and the saved session.
import Foundation
import os

/// Owns the documents and their text. The tab list comes from `session.json` at once (a tiny file); the texts (scratch
/// files and real files) are read on `DocumentIO`'s queue, and `text(_:)` waits for them. Every accepted edit is
/// written there too: an untitled tab's to its scratch file, a real file's to a draft (the file itself only by
/// `saveFile`). The session is saved 0.3 s after a change (one one-shot work item)
/// on its own serial queue, and synchronously by `saveNow()` at quit: kept apart from the text queue, so the
/// synchronous save at quit never waits behind a slow file write. There is always at least one tab.
@MainActor
@Observable
final class TabStore {
    static let saveDelay: TimeInterval = 0.3
    static let settingsTitle = "Settings"
    static let closedTabLimit = 20

    /// A closed tab as Reopen Closed Tab brings it back: its document, its place, and an untitled tab's last text.
    private struct ClosedTab {
        let document: Document
        let index: Int
        let text: String?
    }

    private(set) var tabs: [Document] = []
    private(set) var activeId: UUID?
    /// Tabs with changes not saved yet: a real file's text differs from the disk (kept as a draft), or an untitled
    /// tab's last write failed.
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
    /// Tabs removed from the list whose editor is still being flushed, with their place: their last edit is still
    /// written.
    @ObservationIgnored private var closing: [UUID: (document: Document, index: Int)] = [:]
    /// Closed tabs Reopen Closed Tab (⌘⇧T) brings back, the last closed at the end; at most `closedTabLimit`, for
    /// this launch only.
    @ObservationIgnored private var closedTabs: [ClosedTab] = []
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
    /// Tabs whose file is being renamed or saved to a new path: their edits wait (`deferred`) until it is done, so no
    /// write goes to the old path or the scratch file about to be deleted.
    @ObservationIgnored private var relocating: Set<UUID> = []
    /// Relocating tabs that got an edit meanwhile: their latest text is written once the move is done.
    @ObservationIgnored private var deferred: Set<UUID> = []
    /// Preview tabs a new preview is replacing while their editor is flushed (the panel model adds and removes them):
    /// `TabOrder.previewSlot` skips them and the session saves them without the preview flag, so there is never a
    /// second slot or two saved previews. Unrelated to `replacing`: their flushed edit is still applied.
    @ObservationIgnored var previewsBeingReplaced: Set<UUID> = []
    @ObservationIgnored private var explorerSession: ExplorerSession?

    /// The Explorer sidebar's state, saved with the session (set by the Explorer model). A change saves the session.
    var explorer: ExplorerSession? {
        get { explorerSession }
        set {
            guard newValue != explorerSession else { return }
            explorerSession = newValue
            scheduleSave()
        }
    }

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

    /// A real file's tab, made active: the open tab whose path resolves to the same file (left where it is), else a new
    /// tab at `index` (kept after the pinned tabs; the end when nil) whose text is read on DocumentIO's queue like a restored one (same size limit and reasons, so a file that cannot
    /// be read becomes `unavailable` and gets no editor). Reading never writes: a write needs a later user edit.
    @discardableResult
    func open(_ url: URL, at index: Int? = nil) -> UUID {
        openFile(url, at: index, preview: false)
    }

    /// A preview tab for the file (Explorer single click), made active: the open tab for the same file when there is
    /// one (left as it is), else a new preview tab at the place of `replaced` (the preview it replaces, which the
    /// panel model closes after its flush), or at the end. Read like `open`.
    @discardableResult
    func insertPreview(_ url: URL, inPlaceOf replaced: UUID?) -> UUID {
        openFile(url, at: replaced.flatMap(index(of:)), preview: true)
    }

    private func openFile(_ url: URL, at index: Int?, preview: Bool) -> UUID {
        let path = url.standardized.path(percentEncoded: false)
        let resolved = Self.resolvedPath(path)
        if let existing = tabs.first(where: { $0.kind == .file && $0.path.map(Self.resolvedPath) == resolved }) {
            Log.tabs.notice(
                "open existing path=\(path, privacy: .public) tabId=\(existing.id.uuidString, privacy: .public)")
            select(existing.id)
            return existing.id
        }
        var document = Document(kind: .file, path: path, title: url.lastPathComponent, preview: preview)
        if editorKind(document) == .markdown { document.mode = Preferences.defaultMarkdownMode }
        let id = document.id
        if let index {
            tabs.insert(document, at: min(max(index, tabs.filter(\.pinned).count), tabs.count))
        } else {
            tabs.append(document)
        }
        activeId = id
        Log.tabs.notice(
            "open path=\(path, privacy: .public) tabId=\(id.uuidString, privacy: .public) preview=\(preview, privacy: .public)")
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

    /// A preview tab becomes a normal one (an edit, a double click, a pin, Save As, a rename).
    func makePermanent(_ id: UUID) {
        guard let index = index(of: id), tabs[index].preview else { return }
        tabs[index].preview = false
        Log.tabs.notice("tab permanent tabId=\(id.uuidString, privacy: .public)")
        scheduleSave()
    }

    /// Removes the tab from the list (pinned or not: the panel model refuses pinned ones). When it was active, the tab now at its place (else the one before) becomes
    /// active; closing the last tab leaves one fresh untitled tab. Its text stays until `finishClose(_:)`, so the edit
    /// its editor still holds (flushed by the caller) is written first.
    func close(_ id: UUID) {
        guard let index = index(of: id) else { return }
        closing[id] = (tabs.remove(at: index), index)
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

    var canReopenClosed: Bool { !closedTabs.isEmpty }

    /// Reopen Closed Tab: the last closed tab back at its place (inside the unpinned tabs), made active. A file is
    /// opened again from its path (its open tab when it is already open), an untitled tab gets a new tab with its last
    /// text, written to a new untitled file (its old file went to the Trash), the Settings tab is shown. Nil when no
    /// closed tab is left.
    @discardableResult
    func reopenClosed() -> UUID? {
        guard let closed = closedTabs.popLast() else { return nil }
        let count = tabs.count
        let id: UUID
        switch closed.document.kind {
        case .file:
            guard let path = closed.document.path else { return nil }
            id = open(URL(filePath: path))
            if tabs.count > count, let mode = closed.document.mode { setMode(id, mode) }
        case .scratch:
            let document = Document(kind: .scratch, mode: closed.document.mode,
                                    customTitle: closed.document.customTitle)
            id = document.id
            insertUntitled(document, text: closed.text ?? "")
            activeId = id
            if let text = closed.text { write(document, text: text, rev: 0) }
        case .settings:
            id = openSettings()
        }
        if tabs.count > count { move(id, to: closed.index) }
        Log.tabs.notice(
            "reopen closed tabId=\(id.uuidString, privacy: .public) kind=\(closed.document.kind.rawValue, privacy: .public) left=\(self.closedTabs.count, privacy: .public)")
        scheduleSave()
        return id
    }

    /// Moves a tab to `index`, kept inside its group (pinned tabs first). True when it moved.
    @discardableResult
    func move(_ id: UUID, to index: Int) -> Bool {
        guard let from = self.index(of: id) else { return false }
        let moved = TabOrder.moving(tabs, from: from, to: index)
        guard moved.map(\.id) != tabs.map(\.id) else { return false }
        tabs = moved
        scheduleSave()
        return true
    }

    /// Pins a tab (to the end of the pinned tabs) or unpins it (to the start of the others).
    func setPinned(_ id: UUID, _ pinned: Bool) {
        guard let index = index(of: id), tabs[index].pinned != pinned else { return }
        tabs = TabOrder.settingPinned(tabs, at: index, pinned)
        if pinned {
            makePermanent(id)
            Log.tabs.notice("tab pinned tabId=\(id.uuidString, privacy: .public)")
        } else {
            Log.tabs.notice("tab unpinned tabId=\(id.uuidString, privacy: .public)")
        }
        scheduleSave()
    }

    /// Rename of an untitled tab: the trimmed `name` becomes its title; an empty one gives the automatic title back.
    func setCustomTitle(_ id: UUID, _ name: String) {
        guard let index = index(of: id), tabs[index].kind == .scratch else { return }
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        let custom: String? = trimmed.isEmpty ? nil : trimmed
        guard custom != tabs[index].customTitle else { return }
        tabs[index].customTitle = custom
        updateTitle(at: index)
        let cleared = custom == nil
        Log.tabs.notice("tab renamed tabId=\(id.uuidString, privacy: .public) kind=scratch cleared=\(cleared, privacy: .public)")
        scheduleSave()
    }

    /// The other open tab whose file is `path` (through any symlink), if any; any such tab when `id` is nil.
    func tab(openingFile path: String, except id: UUID? = nil) -> UUID? {
        let resolved = Self.resolvedPath(path)
        return tabs.first { $0.id != id && $0.kind == .file && $0.path.map(Self.resolvedPath) == resolved }?.id
    }

    /// Rename of a real file's tab (state `ok`): renames the file in its folder to `name` as typed (no extension is
    /// added), after every write already queued, then the tab follows it. `done(false)`, with nothing renamed, for a
    /// name holding "/" or ":", an existing target or a failure; `done(true)` without a rename for the same name.
    func renameFile(_ id: UUID, to name: String, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        guard let document = document(id), document.kind == .file, document.state == .ok, let from = document.path,
              !relocating.contains(id) else { return done(false) }
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed != ".", trimmed != "..", !trimmed.contains("/"), !trimmed.contains(":") else {
            Log.tabs.notice("rename refused tabId=\(id.uuidString, privacy: .public) reason=invalidName")
            return done(false)
        }
        let to = ((from as NSString).deletingLastPathComponent as NSString).appendingPathComponent(trimmed)
        guard to != from else { return done(true) }
        relocating.insert(id)
        io.rename(id: id, from: from, to: to) { [weak self] ok in
            guard let self else { return }
            relocating.remove(id)
            if ok, let index = index(of: id), tabs[index].path == from {
                tabs[index].path = to
                tabs[index].title = URL(filePath: to).lastPathComponent
                tabs[index].preview = false
                fitMode(at: index)
                Log.tabs.notice(
                    "tab renamed tabId=\(id.uuidString, privacy: .public) kind=file path=\(to, privacy: .public)")
                watchFiles()
                scheduleSave()
            }
            writeDeferred(id)
            done(ok)
        }
    }

    /// Save (an untitled tab) and Save As (a tab with an editor): writes `text` to `path` after every write already
    /// queued, creating or replacing the file. On success the tab becomes that file's tab (`ok`; an untitled tab drops
    /// its custom title and number, and its scratch file is deleted); a real file it showed before stays as it was.
    func saveAs(_ id: UUID, to path: String, text: String, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        guard let document = document(id), editorKind(document) != nil, !relocating.contains(id) else {
            return done(false)
        }
        relocating.insert(id)
        io.saveFile(id, path: path, text: text) { [weak self] ok in
            guard let self else { return }
            relocating.remove(id)
            if ok, let index = index(of: id) {
                let wasScratch = tabs[index].kind == .scratch
                tabs[index].kind = .file
                tabs[index].path = path
                tabs[index].title = URL(filePath: path).lastPathComponent
                tabs[index].state = .ok
                tabs[index].customTitle = nil
                tabs[index].preview = false
                untitledNumbers[id] = nil
                unsaved.remove(id)
                fitMode(at: index)
                if wasScratch { io.deleteScratch(id) }
                Log.tabs.notice("tab saved tabId=\(id.uuidString, privacy: .public) path=\(path, privacy: .public)")
                watchFiles()
                scheduleSave()
            }
            writeDeferred(id)
            done(ok)
        }
    }

    /// Rename or move of a file or folder in the Explorer: one move on disk after every write already queued, then every
    /// real file's tab at `from` or under it (`ExplorerPaths.relocated`, also through a symlinked folder above it such as
    /// `/tmp`) follows it, whatever its state. Their edits wait meanwhile (`deferred`), as in `renameFile`, so no write
    /// goes to the old path. `done(false)`, with nothing moved, when the target exists, the move fails, one of those
    /// tabs is already being renamed or saved, or another tab already has one of their new paths (as Save As refuses);
    /// `done(true)` without a move for the same path.
    func relocate(from: String, to: String, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        guard to != from else { return done(true) }
        let resolvedFrom = Self.resolvedEntry(from)
        var found: [UUID: String] = [:]
        for document in tabs where document.kind == .file {
            guard let path = document.path else { continue }
            if let moved = ExplorerPaths.relocated(path, from: from, to: to)
                ?? ExplorerPaths.relocated(Self.resolvedPath(path), from: resolvedFrom, to: to) {
                found[document.id] = moved
            }
        }
        let moves = found
        let targets = Set(moves.values.flatMap { [$0, Self.resolvedEntry($0)] })
        let taken = tabs.contains { document in
            guard document.kind == .file, moves[document.id] == nil, let path = document.path else { return false }
            return targets.contains(path) || targets.contains(Self.resolvedEntry(path))
        }
        guard !taken else {
            Log.tabs.notice("relocate refused from=\(from, privacy: .public) reason=target-open")
            return done(false)
        }
        guard relocating.isDisjoint(with: moves.keys) else {
            Log.tabs.notice("relocate refused from=\(from, privacy: .public) reason=relocating")
            return done(false)
        }
        relocating.formUnion(moves.keys)
        // The id only labels the job: `io.rename` moves any file or folder.
        io.rename(id: moves.keys.first ?? UUID(), from: from, to: to) { [weak self] ok in
            guard let self else { return }
            relocating.subtract(moves.keys)
            if ok {
                for (id, path) in moves {
                    guard let index = index(of: id) else { continue }
                    tabs[index].path = path
                    tabs[index].title = URL(filePath: path).lastPathComponent
                    fitMode(at: index)
                }
                Log.tabs.notice(
                    "relocated from=\(from, privacy: .public) to=\(to, privacy: .public) tabs=\(moves.count, privacy: .public)")
                watchFiles()
                scheduleSave()
            }
            for id in moves.keys { writeDeferred(id) }
            done(ok)
        }
    }

    /// After a file or folder was deleted (the Explorer): every real file's tab at `path` or under it is checked again
    /// as an external change would be, so a gone file shows `missing`. Tabs are never closed.
    func recheck(under path: String) {
        let resolved = Self.resolvedEntry(path)
        let paths = Set(tabs.filter { $0.kind == .file }.compactMap(\.path).filter {
            ExplorerPaths.isInside($0, path) || ExplorerPaths.isInside(Self.resolvedPath($0), resolved)
        })
        Log.tabs.notice("recheck path=\(path, privacy: .public) tabs=\(paths.count, privacy: .public)")
        for path in paths { fileChanged(path) }
    }

    /// After a tab's path changed: a Markdown tab keeps (or gets) a mode, a code tab has none, as `open` does.
    private func fitMode(at index: Int) {
        switch editorKind(tabs[index]) {
        case .markdown:
            if tabs[index].mode == nil { tabs[index].mode = Preferences.defaultMarkdownMode }
        case .code:
            tabs[index].mode = nil
        case nil:
            break
        }
    }

    /// A rename or save finished: the edit that waited is written now (to the new file, or the old one on failure).
    private func writeDeferred(_ id: UUID) {
        guard deferred.remove(id) != nil, let document = document(id), let text = texts[id] else { return }
        write(document, text: text, rev: rev(id))
    }

    func setMode(_ id: UUID, _ mode: Document.Mode) {
        guard let index = index(of: id), tabs[index].mode != nil, tabs[index].mode != mode else { return }
        tabs[index].mode = mode
        scheduleSave()
    }

    /// After a closed tab's editor was flushed: its untitled file goes to the Trash (or is deleted when empty), a real
    /// file's disk state is dropped. Every write queued before runs first. `remember: false` (a replaced preview) keeps
    /// it out of Reopen Closed Tab.
    func finishClose(_ id: UUID, remember: Bool = true) {
        guard let closed = closing.removeValue(forKey: id) else { return }
        let document = closed.document
        let text = texts.removeValue(forKey: id)
        revs[id] = nil
        replacing[id] = nil
        // An untitled tab without text has nothing to bring back (its file is deleted, not trashed).
        if remember, document.kind != .scratch || !(text ?? "").allSatisfy(\.isWhitespace) {
            closedTabs.append(ClosedTab(document: document, index: closed.index, text: text))
            if closedTabs.count > Self.closedTabLimit { closedTabs.removeFirst() }
        }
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
    /// the tab is in flight. An accepted edit makes a preview tab permanent.
    func apply(_ edit: EditorEdit) {
        guard let id = UUID(uuidString: edit.tabId), let document = document(id) ?? closing[id]?.document else { return }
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
        makePermanent(id)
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
        guard !relocating.contains(id) else {
            deferred.insert(id)
            return
        }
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
            // The file itself is written only by `saveFile`: an edit is kept as a draft.
            io.writeDraft(id, text: text, rev: rev) { [weak self] dirty in self?.draftWritten(id, dirty: dirty) }
        case .settings:
            break
        }
    }

    /// Results arrive in write order, so the last one decides the mark.
    private func draftWritten(_ id: UUID, dirty: Bool) {
        guard document(id) != nil else { return }
        if dirty {
            unsaved.insert(id)
        } else {
            unsaved.remove(id)
        }
    }

    /// Save: writes a file tab's text to its file in place, after every write already queued. `done(true)` once the
    /// disk holds the text, which clears the mark and the draft; `done(false)` when the file cannot be written, or
    /// another app changed it first (its change is then kept as the new baseline, so a second Save overwrites it).
    func saveFile(_ id: UUID, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        guard let tab = document(id), tab.kind == .file, tab.state == .ok, let path = tab.path,
              let text = texts[id], !relocating.contains(id) else { return done(false) }
        io.writeFile(id, path: path, text: text, rev: rev(id), done: { [weak self] ok in
            guard let self else { return }
            if ok, document(id) != nil, texts[id] == text { unsaved.remove(id) }
            done(ok)
        }, external: { [weak self] decision in
            self?.externalChange(id, path: path, decision)
            done(false)
        })
    }

    /// Calls `done` once every queued write ran and its result was applied.
    func settled() async {
        await withCheckedContinuation { continuation in whenWritten { continuation.resume() } }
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
        let session = currentSession()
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
        let session = currentSession()
        let store = sessionStore
        saveQueue.async { Self.write(session, to: store) }
    }

    /// The session to save: a preview being replaced is saved as a normal tab (it is closed or kept as one).
    private func currentSession() -> Session {
        let tabs = tabs.map { document in
            guard previewsBeingReplaced.contains(document.id) else { return document }
            var document = document
            document.preview = false
            return document
        }
        return Session(tabs: tabs, activeTab: activeId, explorer: explorer)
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
        explorerSession = session.explorer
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
        tabs = TabOrder.normalized(tabs)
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
        case .draft(let text):
            if texts[id] == nil { texts[id] = text }
            unsaved.insert(id)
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
        // A tab being renamed or saved elsewhere is skipped: its old path's event (the rename itself) must not drop or
        // replace the baseline its new file needs.
        for document in tabs
        where document.kind == .file && document.path == path && !relocating.contains(document.id) {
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
            if tabs[index].kind == .file, unsaved.contains(id) {
                // Unsaved edits are never replaced: the next Save overwrites the other app's change.
                Log.watch.notice("reload skipped unsaved path=\(path, privacy: .public)")
                break
            }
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

    /// `path` with its folder resolved (`resolvedPath`) but its own name kept: a symlink entry stays the link, not its
    /// target, so only a differently spelled folder above it (`/tmp` and `/private/tmp`) matches.
    private static func resolvedEntry(_ path: String) -> String {
        let entry = path as NSString
        return (resolvedPath(entry.deletingLastPathComponent) as NSString).appendingPathComponent(entry.lastPathComponent)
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

    /// An untitled tab's title: its custom one (Rename), else "Untitled N", whatever its text.
    private func updateTitle(at index: Int) {
        let id = tabs[index].id
        let title = tabs[index].customTitle ?? "Untitled \(untitledNumbers[id] ?? 1)"
        if tabs[index].title != title { tabs[index].title = title }
    }
}
