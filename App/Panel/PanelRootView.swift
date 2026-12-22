// The panel's content: the tab bar and a toolbar (mode, Wrap, Pin) over the editor, and the model behind them.
import AppKit
import KeyboardShortcuts
import os
import SwiftUI
import UniformTypeIdentifiers

/// The editor's state on the Swift side: the tabs (`TabStore`), which of them the page shows, and the host's lifecycle
/// around panel shows and hides. A show or a tab switch makes the active tab pending at once (a switch also shows the
/// placeholder card in the same frame); the tab is ready on the bridge's `ready`, or at once when `activate` finds its
/// editor live. A tab that gets no editor (unreadable file) is done at once and its card says why. Host calls run one
/// after another, so a late answer for one switch never shows over a newer one. A hide arms the host's idle release.
@MainActor
@Observable
final class PanelEditorModel {
    /// How long after a hide the web view is released.
    static var idleReleaseDelay: TimeInterval {
        #if DEBUG
        if let seconds = DebugOptions.idleReleaseSeconds { return seconds }
        #endif
        return 600
    }

    let store = TabStore(sessionStore: SessionStore(base: AppPaths.dataDirectory))
    /// The Explorer sidebar, created after the store (so after its restore): its creation restores the saved folder.
    let explorer: ExplorerModel
    /// Wrap for all tabs: the "Wrap long lines" setting (`Preferences.wordWrap`), which the toolbar toggle also writes.
    private(set) var wrap = Preferences.wordWrap
    /// The active tab's editor shows its content; the placeholder card shows until then.
    private(set) var isContentReady = false
    /// Between `panelWillShow` and `panelDidHide`: the placeholder card (and its 150 ms spinner delay) starts at a
    /// show, never while the panel is hidden.
    private(set) var isPanelShown = false
    /// The tab whose title is being edited in the tab bar (Rename…).
    private(set) var renamingId: UUID?
    /// Tabs whose "Save changes?" sheet is up.
    private var confirmingClose: Set<UUID> = []

    /// Each tab's frame in the panel's content, y down (SwiftUI's global space), reported by the tab bar.
    @ObservationIgnored var tabFrames: [UUID: CGRect] = [:]
    /// The tab bar's scroll view, in the same space: a scrolled-away tab's frame outside it is not pressable.
    @ObservationIgnored var tabViewport: CGRect = .zero
    /// The tab being dragged to a new place, with its index and every tab's middle when the drag started.
    @ObservationIgnored private var tabDrag: (id: UUID, from: Int, midXs: [CGFloat], tabs: [Document])?
    /// Files dragged from another app over the tab row: the index their tabs would open at, and the x (the panel's
    /// content, like `tabFrames`) of the line that marks it.
    private(set) var tabDrop: (index: Int, x: CGFloat)?

    @ObservationIgnored let host = EditorHost()
    @ObservationIgnored var onEscape: (() -> Void)?
    /// The Explorer tree has the keyboard (`ExplorerView`): ⌘C, ⌘X, ⌘V and ⌘⌫ act on the tree.
    @ObservationIgnored var explorerHasFocus = false
    /// The tab a show or a switch waits for.
    @ObservationIgnored private var pendingTab: UUID?
    @ObservationIgnored private var focusOnReady = false
    @ObservationIgnored private var shownAt: ContinuousClock.Instant?
    /// The click (or show) that started the wait, and when its placeholder card appeared: the `tab ready` timings.
    @ObservationIgnored private var switchStartedAt: ContinuousClock.Instant?
    @ObservationIgnored private var placeholderShownAt: ContinuousClock.Instant?
    @ObservationIgnored private var readyWaiters: [UUID: CheckedContinuation<Void, Never>] = [:]
    /// The latest search match being revealed (a newer one cancels it); Debug's `searchClick` waits for it.
    @ObservationIgnored private(set) var revealTask: Task<Void, Never>?
    /// The last queued host step; the next one starts after it.
    @ObservationIgnored private var tail: Task<Void, Never>?
    /// The tab shortcuts while the panel is shown.
    @ObservationIgnored private var keyMonitor: Any?

    /// The Settings tab is active: the web view stays in the hierarchy, hidden, and Settings shows in its place.
    var isSettingsActive: Bool { store.activeDocument?.kind == .settings }

    /// WYSIWYG or Source for a Markdown tab; nil for a code tab or a tab without an editor.
    var activeMode: EditorMode? {
        guard let document = store.activeDocument, store.editorKind(document) == .markdown else { return nil }
        return document.mode == .source ? .source : .wysiwyg
    }

    /// Why the active tab has no editor, shown on its card; nil when it has one.
    var unavailableMessage: String? {
        switch store.activeDocument?.state {
        case .unavailable(.notUTF8): "This file is not UTF-8 text."
        case .unavailable(.tooLarge): "This file is larger than 10 MB."
        case .unavailable(.missing): "This file is missing."
        case .unavailable(.unreadable): "This file cannot be read."
        // A file deleted while open keeps its editor (the tab bar says Missing).
        case .ok, .missing, nil: nil
        }
    }

    init() {
        explorer = ExplorerModel(store: store)
        explorer.editor = self
        host.onPageLoaded = { [weak self] reopen in self?.pageLoaded(reopen) }
        host.onPageReset = { [weak self] in self?.pageReset() }
        host.onReady = { [weak self] tabId, milliseconds in self?.tabReady(tabId, milliseconds: milliseconds) }
        host.onChanged = { [weak self] edit in self?.store.apply(edit) }
        host.onEscape = { [weak self] in self?.onEscape?() }
        host.onToggleWrap = { [weak self] in self?.toggleWrap() ?? false }
        host.onOpenFiles = { [weak self] urls in self?.open(urls) }
        store.onReload = { [weak self] id, text in self?.reload(id, text) }
        store.onEditorChange = { [weak self] id in self?.editorChanged(id) }
    }

    /// Before the panel orders in. `focus`: give the editor the keyboard once it is ready.
    func panelWillShow(focus: Bool) {
        shownAt = .now
        isPanelShown = true
        focusOnReady = focus
        host.cancelIdleRelease()
        addKeyMonitor()
        if host.webView == nil {
            isContentReady = false
            host.createWebView()
        }
        // A live editor keeps its content up while `activate` answers; else `pageLoaded` opens the tab.
        beginWait(resetContent: false)
    }

    func panelDidHide() {
        cancelRename()
        isPanelShown = false
        focusOnReady = false
        removeKeyMonitor()
        host.scheduleIdleRelease(after: Self.idleReleaseDelay)
    }

    // MARK: Tabs

    func newTab() {
        cancelRename()
        store.newTab()
        activeTabChanged()
    }

    func select(_ id: UUID) {
        cancelRename()
        guard id != store.activeId else { return }
        store.select(id)
        activeTabChanged()
    }

    /// Shows the Settings tab: the open one, else a new one.
    func openSettings() {
        let previous = store.activeId
        store.openSettings()
        if store.activeId != previous { activeTabChanged() }
    }

    /// Dropped files (and Debug's `open`), in order: each gets its tab (or its open tab), the last one is shown. New
    /// tabs open from `index` on (dropped on the tab row), else at the end. The tab and its placeholder show at once;
    /// the file is read off the main thread. A dropped folder opens in the Explorer instead (the first one).
    func open(_ urls: [URL], at index: Int? = nil) {
        let isFolder = { (url: URL) in (try? url.resourceValues(forKeys: [.isDirectoryKey]))?.isDirectory == true }
        if let folder = urls.first(where: isFolder) { explorer.openFolder(folder.path(percentEncoded: false)) }
        let previous = store.activeId
        var next = index
        for url in urls where !isFolder(url) {
            let count = store.tabs.count
            let id = store.open(url, at: next)
            // A new tab: the next one goes right after it.
            if next != nil, store.tabs.count > count { next = store.index(of: id).map { $0 + 1 } }
        }
        if store.activeId != previous { activeTabChanged() }
    }

    // MARK: Explorer

    /// An Explorer single click (`focus` false) or a keyboard/double-click open (`focus` true). The file's open tab
    /// (the preview itself included: a re-click, or the single tap of a double click) is only selected, and nothing is
    /// replaced or closed. Else a new preview tab takes the place of the current preview (`TabOrder.previewSlot`), or
    /// goes at the end; it and its placeholder show in this frame. The replaced preview is flushed after that
    /// (`finishReplacing`). `focus`: the editor takes the keyboard once ready; else it stays where it is (the tree).
    @discardableResult
    func openPreview(_ url: URL, focus: Bool) -> UUID {
        let path = url.standardized.path(percentEncoded: false)
        if let existing = store.tab(openingFile: path) {
            if existing != store.activeId {
                store.select(existing)
                activeTabChanged(focus: focus)
            } else if focus {
                focusWhenReady(existing)
            }
            return existing
        }
        let slot = TabOrder.previewSlot(tabs: store.tabs, unsaved: store.unsaved,
                                        excluding: store.previewsBeingReplaced)
        let replaced = slot.map { store.tabs[$0].id }
        if let replaced { store.previewsBeingReplaced.insert(replaced) }
        let id = store.insertPreview(url, inPlaceOf: replaced)
        activeTabChanged(focus: focus)
        if let replaced { finishReplacing(replaced) }
        return id
    }

    /// An Explorer double click: the file's tab (opened as `openPreview` does), made permanent.
    func openPermanent(_ url: URL, focus: Bool) {
        store.makePermanent(openPreview(url, focus: focus))
    }

    /// A search result: a single click (`permanent` false) opens the file as the preview tab with the keyboard kept in
    /// the results; a double click or Enter opens it as a permanent tab with the keyboard in the editor. The tab and its
    /// placeholder show in this frame; the match is selected once the tab is ready (`revealWhenReady`).
    func openMatch(_ url: URL, _ match: TextSearch.LineMatch, permanent: Bool) {
        let id: UUID
        if permanent {
            id = openPreview(url, focus: true)
            store.makePermanent(id)
        } else {
            id = openPreview(url, focus: false)
        }
        revealWhenReady(id, match, focus: permanent)
    }

    /// Once the tab is ready (now when it already shows its content), the page selects the match and scrolls to it;
    /// nothing when another tab became active meanwhile or the tab got no editor. The latest call wins.
    private func revealWhenReady(_ id: UUID, _ match: TextSearch.LineMatch, focus: Bool) {
        revealTask?.cancel()
        revealTask = Task { [self] in
            await waitUntilReady()
            guard !Task.isCancelled, store.activeId == id, isContentReady else { return }
            let revealed = await host.revealMatch(id: id, line: match.line, from: match.from, to: match.to, focus: focus)
            Log.panel.notice(
                "search reveal tabId=\(id.uuidString, privacy: .public) line=\(match.line, privacy: .public) from=\(match.from, privacy: .public) to=\(match.to, privacy: .public) focus=\(focus, privacy: .public) ok=\(revealed, privacy: .public)")
        }
    }

    /// Rename or move of a file or folder in the Explorer (`TabStore.relocate`). On success each re-pathed tab's
    /// editor is refreshed (its kind or language may change with the name), and the tab of a renamed file becomes
    /// permanent. `done` gets the store's result.
    func relocate(from: String, to: String, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        let before = store.tabs
        store.relocate(from: from, to: to) { [weak self] ok in
            if ok, let self {
                for document in before where document.path == from { store.makePermanent(document.id) }
                let moved = before.filter { document in
                    store.document(document.id).map { $0.path != document.path } ?? false
                }
                enqueue { [self] in
                    for document in moved { await refreshEditor(document.id, before: document) }
                }
            }
            done(ok)
        }
    }

    /// The preview a new one replaced: its editor is flushed outside the host queue, as `close` does, so this never
    /// waits behind the new tab's read. An edit that landed (or a pin, or the tab shown again meanwhile) keeps it as a
    /// normal tab; else it closes the usual way without going to Reopen Closed Tab. Either way it leaves
    /// `previewsBeingReplaced`.
    private func finishReplacing(_ id: UUID) {
        let tabId = id.uuidString
        Task { [self] in
            for edit in await host.flush(tabId) { store.apply(edit) }
            store.previewsBeingReplaced.remove(id)
            guard let document = store.document(id) else { return }
            if !document.preview || document.pinned || store.unsaved.contains(id) || store.activeId == id {
                store.makePermanent(id)
                Log.tabs.notice("preview kept tabId=\(tabId, privacy: .public)")
            } else {
                Log.tabs.notice("preview replaced tabId=\(tabId, privacy: .public)")
                performClose(id, remember: false)
            }
        }
    }

    /// The active tab's editor takes the keyboard: now when it shows its content, else once it is ready.
    private func focusWhenReady(_ id: UUID) {
        guard id == store.activeId, host.container.window?.isKeyWindow == true else { return }
        if isContentReady {
            Task { await host.focus() }
        } else if pendingTab == id {
            focusOnReady = true
        }
    }

    /// Open Folder… (⇧⌘O, the Explorer's "⋯" menu, the File menu): a folder sheet on the panel; the chosen folder
    /// opens in the Explorer.
    func chooseFolder() {
        cancelRename()
        guard let window = host.container.window, window.attachedSheet == nil else { return }
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.prompt = "Open"
        if let root = explorer.root { panel.directoryURL = URL(filePath: root) }
        // An LSUIElement app with a non-activating panel: the sheet takes typing only once FlyPad is active.
        NSApp.activate(ignoringOtherApps: true)
        Log.panel.notice("open folder panel shown")
        panel.beginSheetModal(for: window) { [weak self] response in
            MainActor.assumeIsolated {
                guard response == .OK, let url = panel.url else {
                    Log.panel.notice("open folder cancelled")
                    return
                }
                self?.explorer.openFolder(url.path(percentEncoded: false))
            }
        }
    }

    // MARK: Files dropped on the tab row

    /// Files dragged over the tab row with the cursor at `x` (the panel's content): where their tabs would open, and
    /// the line between the tabs there.
    func tabDropMoved(toX x: CGFloat) {
        let tabs = store.tabs
        let index = TabOrder.insertionIndex(cursorX: x, midXs: tabs.map { tabFrames[$0.id]?.midX ?? 0 }, tabs: tabs)
        // Halfway into the 2 pt gap before the tab at `index`, or just past the last tab.
        let lineX = if index < tabs.count, let frame = tabFrames[tabs[index].id] {
            frame.minX - 1
        } else if let last = tabs.last, let frame = tabFrames[last.id] {
            frame.maxX + 1
        } else {
            tabViewport.minX + 1
        }
        // Inside the row's visible part: before the first tab, the gap is left of the scroll view's edge.
        let x = min(max(lineX, tabViewport.minX + 1), tabViewport.maxX - 1)
        if tabDrop?.index != index || tabDrop?.x != x { tabDrop = (index, x) }
    }

    /// The drag left the tab row, or was dropped.
    func tabDropEnded() {
        if tabDrop != nil { tabDrop = nil }
    }

    /// Files dropped on the tab row: they open where the line was.
    func dropOnTabRow(_ urls: [URL]) {
        let index = tabDrop?.index
        tabDropEnded()
        guard !urls.isEmpty else { return }
        Log.tabs.notice("files dropped on tab row count=\(urls.count, privacy: .public) index=\(index ?? -1, privacy: .public)")
        open(urls, at: index)
    }

    /// ⌘1-⌘8 select that tab, ⌘9 the last one (as in Safari).
    func select(number: Int) {
        let tabs = store.tabs
        guard !tabs.isEmpty else { return }
        let index = number == 9 ? tabs.count - 1 : number - 1
        guard tabs.indices.contains(index) else { return }
        select(tabs[index].id)
    }

    /// ⌃Tab (`offset` 1) and ⌃⇧Tab (-1), wrapping around.
    func selectAdjacent(_ offset: Int) {
        let tabs = store.tabs
        guard tabs.count > 1, let active = store.activeId, let index = store.index(of: active) else { return }
        select(tabs[(index + offset + tabs.count) % tabs.count].id)
    }

    /// Closes the tab. A real file's tab first takes its editor's unsent edit and, when it has unsaved changes, asks
    /// Save / Don't Save / Cancel; the others close at once. A pinned tab is never closed (beep).
    func close(_ id: UUID) {
        cancelRename()
        guard let document = store.document(id) else { return }
        if document.pinned {
            Log.tabs.notice("close refused pinned tabId=\(id.uuidString, privacy: .public)")
            NSSound.beep()
            return
        }
        guard document.kind == .file, document.state == .ok else { return performClose(id) }
        let tabId = id.uuidString
        Task { [self] in
            for edit in await host.flush(tabId) { store.apply(edit) }
            await store.settled()
            guard store.document(id) != nil else { return }
            if store.unsaved.contains(id) { confirmClose(id) } else { performClose(id) }
        }
    }

    /// "Save changes?" sheet for a real file's tab with unsaved changes. Save writes the file, then closes; Don't Save
    /// closes and drops the changes; Cancel keeps the tab.
    private func confirmClose(_ id: UUID) {
        guard !confirmingClose.contains(id), let document = store.document(id),
              let window = host.container.window else { return }
        confirmingClose.insert(id)
        let alert = NSAlert()
        alert.messageText = "Do you want to save the changes you made to \"\(document.title)\"?"
        alert.informativeText = "Your changes will be lost if you don't save them."
        alert.addButton(withTitle: "Save")
        let discard = alert.addButton(withTitle: "Don't Save")
        discard.keyEquivalent = "d"
        discard.keyEquivalentModifierMask = .command
        alert.addButton(withTitle: "Cancel")
        // An LSUIElement app with a non-activating panel: the sheet takes typing only once FlyPad is active.
        NSApp.activate(ignoringOtherApps: true)
        Log.tabs.notice("close confirm shown tabId=\(id.uuidString, privacy: .public)")
        alert.beginSheetModal(for: window) { [weak self] response in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.confirmingClose.remove(id)
                switch response {
                case .alertFirstButtonReturn:
                    self.saveFile(id) { [weak self] ok in if ok { self?.performClose(id) } }
                case .alertSecondButtonReturn:
                    self.performClose(id)
                default:
                    Log.tabs.notice("close cancelled tabId=\(id.uuidString, privacy: .public)")
                }
            }
        }
    }

    /// Removes the tab at once, then takes its unsent edit (`flush`), so it is written before the store trashes or
    /// deletes an untitled tab's file, and closes its editor. The Settings tab has no editor: it is just removed.
    /// `remember: false` (a replaced preview) keeps it out of Reopen Closed Tab.
    private func performClose(_ id: UUID, remember: Bool = true) {
        let previous = store.activeId
        let isSettings = store.document(id)?.kind == .settings
        store.close(id)
        if isSettings {
            store.finishClose(id, remember: remember)
        } else {
            let tabId = id.uuidString
            enqueue { [self] in
                for edit in await host.flush(tabId) { store.apply(edit) }
                store.finishClose(id, remember: remember)
                await host.close(tabId)
            }
        }
        if store.activeId != previous { activeTabChanged() }
    }

    /// Quit: takes every live tab's unsent edit and calls `done` once all writes ran. Not behind the host queue, so a
    /// slow `open` never holds the quit.
    func flushForQuit(_ done: @escaping @MainActor @Sendable () -> Void) {
        Task { [self] in
            for edit in await host.flush() { store.apply(edit) }
            store.finishPendingCloses()
            store.whenWritten(done)
        }
    }

    func closeActive() {
        if let id = store.activeId { close(id) }
    }

    /// ⌘S: the save sheet for an untitled tab or a missing file's tab (saved as a new file); a real file's tab writes
    /// its file.
    func saveActive() {
        guard let id = store.activeId, let document = store.document(id) else { return }
        switch document.kind {
        case .scratch: saveAs(id)
        case .file: document.state == .missing ? saveAs(id) : saveFile(id)
        case .settings: break
        }
    }

    /// Writes a real file's tab to its file (⌘S, Save in the close sheet), after taking its editor's last edit; a beep
    /// when it cannot be written. `done(true)` when the disk holds the text (also when nothing was unsaved).
    func saveFile(_ id: UUID, done: (@MainActor (Bool) -> Void)? = nil) {
        cancelRename()
        let tabId = id.uuidString
        enqueue { [self] in
            for edit in await host.flush(tabId) { store.apply(edit) }
            var ok = false
            if let document = store.document(id), document.kind == .file, document.state == .ok {
                _ = await store.text(id)
                await store.settled()
                if store.unsaved.contains(id) {
                    ok = await withCheckedContinuation { continuation in
                        store.saveFile(id) { continuation.resume(returning: $0) }
                    }
                } else {
                    ok = true
                }
            }
            if !ok {
                Log.tabs.notice("save failed tabId=\(id.uuidString, privacy: .public)")
                NSSound.beep()
            }
            done?(ok)
        }
    }

    var canReopenClosedTab: Bool { store.canReopenClosed }

    /// ⌘⇧T: the last closed tab back (`TabStore.reopenClosed`), after every close queued before it, so the tab just
    /// closed is the one that comes back, with its last edit. A beep when none is left.
    func reopenClosedTab() {
        cancelRename()
        enqueue { [self] in
            let previous = store.activeId
            guard store.reopenClosed() != nil else {
                NSSound.beep()
                return
            }
            if store.activeId != previous { activeTabChanged() }
        }
    }

    /// Whether Close Others would close anything: another tab that is not pinned.
    func canCloseOthers(_ id: UUID) -> Bool {
        store.tabs.contains { $0.id != id && !$0.pinned }
    }

    /// Shows the tab and closes every other one that is not pinned, each through `close`.
    func closeOthers(_ id: UUID) {
        let others = store.tabs.filter { $0.id != id && !$0.pinned }.map(\.id)
        guard !others.isEmpty, store.document(id) != nil else { return }
        select(id)
        Log.tabs.notice("close others tabId=\(id.uuidString, privacy: .public) count=\(others.count, privacy: .public)")
        for other in others { close(other) }
    }

    // MARK: Tab menu

    /// Pin Tab / Unpin Tab: pinned tabs sit first and cannot be closed.
    func setPinned(_ id: UUID, _ pinned: Bool) {
        withAnimation(Self.tabAnimation) { store.setPinned(id, pinned) }
    }

    /// Rename…: the tab's title turns into a text field (`commitRename` / `cancelRename`).
    func beginRename(_ id: UUID) {
        guard let document = store.document(id), document.kind == .scratch
                || (document.kind == .file && document.state == .ok) else { return }
        renamingId = id
        // A right-click does not make the non-activating panel key (pinned, another app in front): the field needs
        // the keyboard.
        host.container.window?.makeKey()
        Log.tabs.notice("rename started tabId=\(id.uuidString, privacy: .public)")
    }

    /// Ends a rename without a change (Esc, the field losing the keyboard, another tab action). True when one ran.
    @discardableResult
    func cancelRename() -> Bool {
        guard let id = renamingId else { return false }
        renamingId = nil
        Log.tabs.notice("rename cancelled tabId=\(id.uuidString, privacy: .public)")
        focusEditorAfterRename()
        return true
    }

    /// Return in the rename field: an untitled tab takes `name` as its title (empty: the automatic one back); a real
    /// file is renamed on disk in its folder, and the tab follows it. A refused name beeps.
    func commitRename(_ id: UUID, _ name: String) {
        guard renamingId == id else { return }
        renamingId = nil
        focusEditorAfterRename()
        guard let document = store.document(id) else { return }
        switch document.kind {
        case .scratch:
            // Return on the unchanged automatic title keeps it automatic.
            let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
            guard document.customTitle != nil || trimmed != document.title else { return }
            store.setCustomTitle(id, name)
        case .file:
            store.renameFile(id, to: name) { [weak self] ok in
                guard let self else { return }
                guard ok else {
                    Log.tabs.notice("rename refused tabId=\(id.uuidString, privacy: .public)")
                    NSSound.beep()
                    return
                }
                enqueue { [self] in await refreshEditor(id, before: document) }
            }
        case .settings:
            break
        }
    }

    /// The keyboard goes back to the editor after a rename, when the panel is key and the tab shows one.
    private func focusEditorAfterRename() {
        guard isContentReady, !isSettingsActive, host.container.window?.isKeyWindow == true else { return }
        Task { await host.focus() }
    }

    /// Save… (an untitled tab) and Save As… (any tab with an editor): a save sheet on the panel, named after the tab.
    func saveAs(_ id: UUID) {
        cancelRename()
        guard let document = store.document(id), store.editorKind(document) != nil,
              let window = host.container.window else { return }
        let panel = NSSavePanel()
        panel.nameFieldStringValue = Self.suggestedFilename(document)
        // Markdown for Markdown tabs; another extension typed in the name is kept (after the panel asks). Other files
        // keep their own extension unchallenged.
        if store.editorKind(document) == .markdown {
            panel.allowedContentTypes = [UTType(filenameExtension: "md") ?? .plainText]
            panel.allowsOtherFileTypes = true
        }
        panel.canCreateDirectories = true
        if let path = document.path { panel.directoryURL = URL(filePath: path).deletingLastPathComponent() }
        // An LSUIElement app with a non-activating panel: the sheet takes typing only once FlyPad is active.
        NSApp.activate(ignoringOtherApps: true)
        Log.tabs.notice("save panel shown tabId=\(id.uuidString, privacy: .public)")
        panel.beginSheetModal(for: window) { [weak self] response in
            MainActor.assumeIsolated {
                guard response == .OK, let url = panel.url else {
                    Log.tabs.notice("save cancelled tabId=\(id.uuidString, privacy: .public)")
                    return
                }
                self?.save(id, to: url)
            }
        }
    }

    /// The save sheet's OK: the editor's last edit is taken first, then the text is written to `url` and the tab
    /// becomes that file's. Refused (beep) when another tab has that file open.
    private func save(_ id: UUID, to url: URL) {
        let path = url.standardized.path(percentEncoded: false)
        if let other = store.tab(openingFile: path, except: id) {
            Log.tabs.notice(
                "save refused tabId=\(id.uuidString, privacy: .public) openIn=\(other.uuidString, privacy: .public)")
            NSSound.beep()
            return
        }
        let tabId = id.uuidString
        enqueue { [self] in
            for edit in await host.flush(tabId) { store.apply(edit) }
            guard let before = store.document(id) else { return }
            let text = await store.text(id)
            let ok = await withCheckedContinuation { continuation in
                store.saveAs(id, to: path, text: text) { continuation.resume(returning: $0) }
            }
            guard ok else {
                NSSound.beep()
                return
            }
            await refreshEditor(id, before: before)
        }
    }

    /// The tab got another file (Rename, Save, Save As): when its editor kind changed, or a code tab's file name
    /// (the language comes from it), the page's editor is closed after its last edit was taken, and the tab opens
    /// again with the new options when it is the active one. Runs inside the host queue.
    private func refreshEditor(_ id: UUID, before: Document) async {
        guard let after = store.document(id) else { return }
        let kind = store.editorKind(after)
        let renamed = before.path.map { URL(filePath: $0).lastPathComponent }
            != after.path.map { URL(filePath: $0).lastPathComponent }
        guard kind != store.editorKind(before) || (kind == .code && renamed) else { return }
        let tabId = id.uuidString
        for edit in await host.flush(tabId) { store.apply(edit) }
        await host.close(tabId)
        let kindName = kind?.rawValue ?? "none"
        Log.tabs.notice("editor reopened tabId=\(tabId, privacy: .public) kind=\(kindName, privacy: .public)")
        if store.activeId == id { activeTabChanged() }
    }

    /// A file name for the save sheet: a real file's name, else the tab's title without "/" or ":", plus ".md".
    private static func suggestedFilename(_ document: Document) -> String {
        if let path = document.path { return URL(filePath: path).lastPathComponent }
        let title = document.title.replacing(/[\/:]/, with: "-").trimmingCharacters(in: .whitespacesAndNewlines)
        return (title.isEmpty ? "Untitled" : title) + ".md"
    }

    /// Copy Path: the file's absolute path.
    func copyPath(_ id: UUID) {
        guard let path = store.document(id)?.path else { return }
        copy(path)
        Log.tabs.notice("copied path tabId=\(id.uuidString, privacy: .public) value=\(path, privacy: .public)")
    }

    /// Copy Relative Path: from the file's git repository root, else "~/…", else absolute.
    func copyRelativePath(_ id: UUID) {
        guard let path = store.document(id)?.path else { return }
        let relative = RelativePath.display(for: path, home: NSHomeDirectory()) {
            FileManager.default.fileExists(atPath: $0)
        }
        copy(relative)
        Log.tabs.notice(
            "copied relative path tabId=\(id.uuidString, privacy: .public) value=\(relative, privacy: .public)")
    }

    private func copy(_ string: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(string, forType: .string)
    }

    /// Reveal in Finder: a Finder window with the file selected.
    func revealInFinder(_ id: UUID) {
        guard let path = store.document(id)?.path else { return }
        NSWorkspace.shared.activateFileViewerSelecting([URL(filePath: path)])
        Log.tabs.notice("reveal in finder path=\(path, privacy: .public)")
    }

    // MARK: Reordering

    /// Tab moves and pins slide, unless Reduce Motion is on.
    private static var tabAnimation: Animation? {
        NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? nil : Motion.standard
    }

    /// What a press on the tab row at `point` (the panel's content, y down) starts (`EditorPanel.sendEvent`): a
    /// drag on a tab reorders the tabs; on the row's empty space or its buttons it moves the panel; on the tab being
    /// renamed, neither (its field takes the press).
    func tabRowPress(at point: CGPoint) -> TabRowPress {
        guard tabViewport.contains(point) else { return .panel }
        for document in store.tabs {
            guard let frame = tabFrames[document.id], frame.contains(point) else { continue }
            return document.id == renamingId ? .none : .tab(document.id)
        }
        return .panel
    }

    /// A press on a tab moved far enough: the tabs' middles are taken now, so the target never flips as tabs move.
    func beginTabDrag(_ id: UUID) {
        cancelRename()
        let tabs = store.tabs
        guard let from = store.index(of: id) else { return }
        tabDrag = (id, from, tabs.map { tabFrames[$0.id]?.midX ?? 0 }, tabs)
    }

    /// The cursor at `x` (the panel's content): the dragged tab moves there at once, inside its group.
    func dragTab(toX x: CGFloat) {
        // Stops when a tab came or went meanwhile: the snapshot no longer matches.
        guard let drag = tabDrag, let index = store.index(of: drag.id),
              Set(store.tabs.map(\.id)) == Set(drag.tabs.map(\.id)) else { return }
        let target = TabOrder.dropIndex(dragging: drag.from, cursorX: x, midXs: drag.midXs, tabs: drag.tabs)
        guard target != index else { return }
        withAnimation(Self.tabAnimation) { _ = store.move(drag.id, to: target) }
    }

    /// The drag was released: logs where the tab went.
    func endTabDrag() {
        guard let drag = tabDrag else { return }
        tabDrag = nil
        guard let to = store.index(of: drag.id), to != drag.from else { return }
        Log.tabs.notice(
            "tab moved from=\(drag.from, privacy: .public) to=\(to, privacy: .public) tabId=\(drag.id.uuidString, privacy: .public)")
    }

    /// Switches the active Markdown tab's view. The store changes at once; the returned task is the page's answer.
    /// The new editor gets the keyboard, so typing goes on without a click in the text.
    @discardableResult
    func setMode(_ mode: EditorMode) -> Task<Bool, Never>? {
        guard let id = store.activeId, let current = activeMode, current != mode else { return nil }
        store.setMode(id, mode == .source ? .source : .wysiwyg)
        let tabId = id.uuidString
        return Task {
            let switched = await host.setMode(tabId, mode)
            if switched, store.activeId == id, host.container.window?.isKeyWindow == true {
                await host.focus()
            }
            return switched
        }
    }

    /// The active Markdown tab's headings, read from its live editor (empty while it has none).
    func headings() async -> [TOCHeading] {
        guard activeMode != nil, let id = store.activeId else { return [] }
        return await host.headings(id.uuidString)
    }

    /// Puts the caret at the active tab's `index`-th heading (as `headings()` listed them) and scrolls to it.
    func jumpToHeading(_ index: Int) {
        guard let id = store.activeId else { return }
        let tabId = id.uuidString
        Task {
            let moved = await host.scrollToHeading(tabId, index: index)
            Log.tabs.notice("toc jump tabId=\(tabId, privacy: .public) index=\(index, privacy: .public) ok=\(moved, privacy: .public)")
        }
    }

    /// Wrap applies to Source mode and code tabs (WYSIWYG code blocks have their own toggle). True when it toggled.
    /// Saved as the "Wrap long lines" setting; its change notice then finds it already applied.
    @discardableResult
    func toggleWrap() -> Bool {
        guard activeMode != .wysiwyg, !isSettingsActive else { return false }
        applyWrap(!wrap)
        UserDefaults.standard.set(wrap, forKey: Preferences.wordWrapKey)
        return true
    }

    /// The "Wrap long lines" setting changed (Settings, `defaults write`, or the toolbar's own write).
    func wrapPreferenceChanged() {
        let value = Preferences.wordWrap
        guard value != wrap else { return }
        applyWrap(value)
    }

    private func applyWrap(_ value: Bool) {
        wrap = value
        Log.panel.notice("wrap \(value ? "on" : "off", privacy: .public)")
        Task { await host.setWrap(value) }
    }

    // MARK: External changes

    /// Another app changed the tab's file. Swift takes the text at once, so an edit the page posts from now on is
    /// dropped (the external change wins); the page gets it after any host step already queued, so an `open` that
    /// read the old text cannot land over it. A tab without a live editor gets it at its next `open`.
    private func reload(_ id: UUID, _ text: String) {
        let rev = store.beginReplace(id, text: text)
        let tabId = id.uuidString
        enqueue { [self] in
            defer { store.endReplace(id) }
            _ = await host.replace(tabId, text: text, rev: rev)
        }
    }

    /// The tab gained or lost its editor (an external change made its file unreadable, or readable again).
    private func editorChanged(_ id: UUID) {
        if id == store.activeId { beginWait(resetContent: true) }
    }

    #if DEBUG
    /// Types `text` into the active tab's editor as a user edit; false when it has no live editor.
    func debugInsert(_ text: String) async -> Bool {
        guard isContentReady, let id = store.activeId else { return false }
        return await host.debugInsert(id.uuidString, text)
    }
    #endif

    /// Returns once the tab a show or switch is waiting for is ready, or at once when none is; returns when cancelled.
    func waitUntilReady() async {
        guard pendingTab != nil else { return }
        let id = UUID()
        await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                if Task.isCancelled || pendingTab == nil {
                    continuation.resume()
                } else {
                    readyWaiters[id] = continuation
                }
            }
        } onCancel: {
            Task { @MainActor [weak self] in self?.readyWaiters.removeValue(forKey: id)?.resume() }
        }
    }

    /// The placeholder card for the active tab appeared (the `click→placeholder` timing).
    func placeholderDidAppear(for id: UUID?) {
        guard id == store.activeId, placeholderShownAt == nil else { return }
        placeholderShownAt = .now
    }

    // MARK: Switching

    /// A click (or shortcut, menu, debug command) changed the active tab: the placeholder shows in this frame.
    /// `focus` false (an Explorer preview): the editor does not take the keyboard once ready. The Explorer reveals the
    /// new active file.
    private func activeTabChanged(focus: Bool = true) {
        focusOnReady = focus && host.container.window?.isKeyWindow == true
        beginWait(resetContent: true)
        explorer.revealActiveTab()
    }

    /// Starts waiting for the active tab while the panel is shown; a tab without an editor is done at once.
    private func beginWait(resetContent: Bool) {
        switchStartedAt = .now
        placeholderShownAt = nil
        if resetContent { isContentReady = false }
        guard isPanelShown, let document = store.activeDocument else {
            pendingTab = nil
            return
        }
        if document.kind == .settings { return showSettings(document.id) }
        guard store.editorKind(document) != nil else { return finishWithoutEditor(document.id) }
        pendingTab = document.id
        syncEditor()
    }

    /// Shows the pending tab: `activate` it, else `open` it with Swift's text once that is read. Does nothing while
    /// the page loads (`pageLoaded` calls it again).
    private func syncEditor() {
        enqueue { [self] in
            guard let id = pendingTab, id == store.activeId, host.isPageLoaded else { return }
            if await host.activate(id.uuidString) {
                if pendingTab == id { contentReady(id, live: true, milliseconds: nil) }
                return
            }
            guard pendingTab == id else { return }
            let options = await openOptions(id)
            guard pendingTab == id else { return }
            guard let options else { return finishWithoutEditor(id) }
            // `ready` arrives before this returns.
            try? await host.open(id.uuidString, options)
        }
    }

    /// What `open` loads the tab with, once its text is read; nil when the tab gets no editor.
    private func openOptions(_ id: UUID) async -> EditorTabOptions? {
        let text = await store.text(id)
        guard let document = store.document(id), let kind = store.editorKind(document) else { return nil }
        let filename = document.path.map { URL(filePath: $0).lastPathComponent } ?? "Untitled.md"
        return EditorTabOptions(text: text, kind: kind, filename: filename,
                                mode: document.mode == .source ? .source : .wysiwyg, wrap: wrap,
                                rev: store.rev(id))
    }

    private func enqueue(_ operation: @escaping @MainActor () async -> Void) {
        let previous = tail
        tail = Task {
            await previous?.value
            await operation()
        }
    }

    // MARK: Host events

    /// The page loaded (first load, or again after a crash): re-open the tabs that were live, the active one last
    /// (each `open` shows its tab).
    private func pageLoaded(_ reopen: [String]) {
        let active = store.activeId?.uuidString
        enqueue { [self] in
            for tabId in reopen where tabId != active {
                guard let id = UUID(uuidString: tabId), let options = await openOptions(id) else { continue }
                try? await host.open(tabId, options)
            }
        }
        syncEditor()
    }

    private func pageReset() {
        isContentReady = false
        if isPanelShown { beginWait(resetContent: true) }
    }

    private func tabReady(_ tabId: String, milliseconds: Int) {
        guard let id = UUID(uuidString: tabId), id == pendingTab, id == store.activeId else { return }
        contentReady(id, live: false, milliseconds: milliseconds)
    }

    private func contentReady(_ id: UUID, live: Bool, milliseconds: Int?) {
        let now = ContinuousClock.now
        let toPlaceholder = Self.milliseconds(from: switchStartedAt, to: placeholderShownAt)
        let toContent = Self.milliseconds(from: placeholderShownAt, to: now)
        let kind = store.document(id).flatMap(store.editorKind)?.rawValue ?? "none"
        if live {
            Log.tabs.notice(
                "tab ready tabId=\(id.uuidString, privacy: .public) kind=\(kind, privacy: .public) live click→placeholder=\(toPlaceholder, privacy: .public) placeholder→content=\(toContent, privacy: .public)")
        } else {
            let sinceShow = Self.milliseconds(from: shownAt, to: now)
            Log.tabs.notice(
                "tab ready tabId=\(id.uuidString, privacy: .public) kind=\(kind, privacy: .public) ms=\(milliseconds ?? -1, privacy: .public) click→placeholder=\(toPlaceholder, privacy: .public) placeholder→content=\(toContent, privacy: .public) sinceShow=\(sinceShow, privacy: .public)")
        }
        isContentReady = true
        endWait()
        if focusOnReady {
            focusOnReady = false
            Task { await host.focus() }
        }
    }

    /// The Settings tab: local SwiftUI, shown in this frame, so nothing to wait for. The hidden web view gives up the
    /// keyboard, so typing never edits the previous tab unseen; switching back focuses it again on `ready`.
    private func showSettings(_ id: UUID) {
        Log.tabs.notice("tab ready tabId=\(id.uuidString, privacy: .public) kind=settings")
        isContentReady = false
        focusOnReady = false
        if let window = host.container.window, let responder = window.firstResponder as? NSView,
           responder.isDescendant(of: host.container) {
            window.makeFirstResponder(nil)
        }
        endWait()
    }

    /// A tab that never gets an editor: nothing to wait for; the card shows `unavailableMessage`.
    private func finishWithoutEditor(_ id: UUID) {
        Log.tabs.notice("tab shown tabId=\(id.uuidString, privacy: .public) editor=none")
        isContentReady = false
        endWait()
    }

    private func endWait() {
        pendingTab = nil
        let waiters = readyWaiters.values
        readyWaiters = [:]
        for waiter in waiters { waiter.resume() }
    }

    /// "12.3ms", or "-1" when either end is missing (the placeholder never showed: the content was already up).
    private static func milliseconds(from start: ContinuousClock.Instant?, to end: ContinuousClock.Instant?) -> String {
        guard let start, let end else { return "-1" }
        return String(format: "%.1fms", (start.duration(to: end) / .milliseconds(1)))
    }

    // MARK: Shortcuts

    /// ⌘T, ⌘W, ⌘S, ⌘1-⌘9, ⌃Tab and ⌃⇧Tab while the panel is key. A local monitor sees them before the web view, so the
    /// page can never take them, and ⌘W never reaches the panel window. Also ⇧⌘E (sidebar), ⇧⌘F (Search) and ⇧⌘O
    /// (Open Folder…), and, while the Explorer tree has the keyboard, ⌘C, ⌘X and ⌘V before the Edit menu takes them,
    /// and ⌘⌫ (delete).
    private func addKeyMonitor() {
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            let key = TabKey(event)
            let handled = MainActor.assumeIsolated { self?.handle(key) ?? false }
            return handled ? nil : event
        }
    }

    private func removeKeyMonitor() {
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        keyMonitor = nil
    }

    private func handle(_ key: TabKey) -> Bool {
        guard let window = host.container.window, window.isKeyWindow, key.windowNumber == window.windowNumber,
              !Self.isRecordingShortcut(window) else {
            return false
        }
        // While renaming, Esc ends the rename here, before the panel would take it and hide; the tab shortcuts are
        // swallowed (the File menu would act on them); every other key goes to the field (⌘A, ⌘C, ⌘V and ⌘Z through
        // the Edit menu).
        if renamingId != nil {
            if key.keyCode == 53 {
                cancelRename()
                return true
            }
            return Self.isTabShortcut(key)
        }
        // Esc in the Explorer: ends its name field, else clears its filter; else the panel takes it and hides.
        if key.keyCode == 53, explorer.nameField != nil || treeHasKeyboard(window), explorer.handleEscape() {
            return true
        }
        if key.modifiers == .command, let character = key.character, ["c", "x", "v"].contains(character),
           explorer.nameField == nil, treeHasKeyboard(window) {
            switch character {
            case "c": explorer.copySelection()
            case "x": explorer.cutSelection()
            default: explorer.paste()
            }
            return true
        }
        // ⌘⌫ (Backspace, by key code) deletes the tree's selection; the tree's `onKeyPress` missed it (Backspace's
        // characters are U+007F, `KeyEquivalent.delete` is U+0008). The editor keeps its own ⌘⌫.
        if key.keyCode == 51, key.modifiers == .command, explorer.nameField == nil, treeHasKeyboard(window) {
            explorer.deleteSelection()
            return true
        }
        if key.keyCode == 48 {
            // Tab, matched by key code: its characters change with Shift.
            switch key.modifiers {
            case .control: selectAdjacent(1)
            case [.control, .shift]: selectAdjacent(-1)
            default: return false
            }
            return true
        }
        if key.modifiers == [.command, .shift] {
            switch key.character {
            case "t": reopenClosedTab()
            case "e": explorer.toggleSidebar()
            case "f": explorer.showSearch()
            case "o": chooseFolder()
            default: return false
            }
            return true
        }
        guard key.modifiers == .command, let character = key.character else { return false }
        switch character {
        case "t": newTab()
        case "w": closeActive()
        case "s": saveActive()
        default:
            guard let number = Int(character), (1...9).contains(number) else { return false }
            select(number: number)
        }
        return true
    }

    /// The Explorer tree has the keyboard: its focus, unless the web view took the first responder since.
    private func treeHasKeyboard(_ window: NSWindow) -> Bool {
        guard explorerHasFocus, explorer.visible else { return false }
        guard let responder = window.firstResponder as? NSView else { return true }
        return !responder.isDescendant(of: host.container)
    }

    /// ⌃Tab, ⌃⇧Tab, ⌘T, ⌘⇧T, ⌘W, ⌘S or ⌘1-⌘9.
    private static func isTabShortcut(_ key: TabKey) -> Bool {
        if key.keyCode == 48 { return key.modifiers == .control || key.modifiers == [.control, .shift] }
        if key.modifiers == [.command, .shift] { return key.character == "t" }
        guard key.modifiers == .command, let character = key.character else { return false }
        return character == "t" || character == "w" || character == "s" || Int(character).map { (1...9).contains($0) } == true
    }

    /// The Settings tab's hotkey recorder has the keyboard (it records while it is first responder, through its field
    /// editor): every key goes to it, shortcuts included.
    private static func isRecordingShortcut(_ window: NSWindow) -> Bool {
        let responder = window.firstResponder
        return responder is KeyboardShortcuts.RecorderCocoa
            || (responder as? NSText)?.delegate is KeyboardShortcuts.RecorderCocoa
    }
}

/// The parts of a key-down the tab shortcuts read (an `NSEvent` is not `Sendable`).
private struct TabKey: Sendable {
    let keyCode: UInt16
    let modifiers: NSEvent.ModifierFlags
    let character: String?
    let windowNumber: Int

    init(_ event: NSEvent) {
        keyCode = event.keyCode
        modifiers = event.modifierFlags.intersection([.command, .control, .option, .shift])
        character = event.charactersIgnoringModifiers?.lowercased()
        windowNumber = event.windowNumber
    }
}

/// The tab bar (with New Tab, Minimize and Pin), a hairline, then the Explorer sidebar when shown (a draggable divider
/// on its right) beside the toolbar band (sidebar toggle, the file's path, TOC, WYSIWYG/Source, Wrap, More), a
/// hairline and the editor, both edge to edge. The tab row starts 8 pt under the panel's top edge, over the hidden title bar (the top safe area is
/// ignored); a double-click on its empty space (not on a tab or a button) resets the size. Until the active tab is
/// ready a placeholder covers the (transparent) web view; a new one per tab, so its spinner delay restarts at each
/// switch.
struct PanelRootView: View {
    /// The tab row's inset from the panel's top and side edges. A double-click there never reaches the row:
    /// `EditorPanel.sendEvent` takes it, so AppKit cannot take it for one on the resize border.
    static let tabRowInsets = EdgeInsets(top: 8, leading: 10, bottom: 6, trailing: 10)
    /// The tab row with its insets (its tabs and buttons are 24 pt tall): a drag there moves the panel.
    static let tabRowBandHeight = tabRowInsets.top + 24 + tabRowInsets.bottom

    let model: PanelEditorModel
    let updater: Updater
    let onResetSize: () -> Void
    let onMinimize: () -> Void
    /// The width under the tab row (sidebar, divider and editor), read on the hairline above them, which always takes the
    /// panel's width (never on their row, which would feed back): the divider drag leaves the editor its minimum.
    @State private var contentWidth: CGFloat = 0
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        VStack(spacing: 0) {
            TabBarView(model: model, updater: updater, onResetSize: onResetSize, onMinimize: onMinimize)
                .padding(Self.tabRowInsets)
                // The row's insets. Behind the row, never a gesture on it: that one would take a double-click on a
                // tab from the tab's button.
                .background { ResetSizeTarget(action: onResetSize) }
            Rectangle()
                .fill(Palette.surfaceBorder)
                .frame(height: 1)
                .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { contentWidth = $0 }
            HStack(spacing: 0) {
                if model.explorer.visible {
                    HStack(spacing: 0) {
                        ExplorerView(model: model)
                            .frame(width: sidebarWidth)
                        SidebarDivider(explorer: model.explorer, width: sidebarWidth, maxWidth: sidebarMaxWidth)
                            // Its grab area overlaps the sidebar's edge.
                            .zIndex(1)
                    }
                    // Slides in from the panel's left edge while the editor gives up its width (and back out).
                    .transition(.move(edge: .leading))
                }
                editorColumn
                    // Never wider than what the sidebar leaves it: what doesn't fit is cut on the right.
                    .frame(minWidth: 0, maxWidth: .infinity, alignment: .leading)
                    .clipped()
            }
            // Only showing or hiding the sidebar animates: a divider drag or a panel resize follows at once.
            .animation(reduceMotion ? nil : Motion.standard, value: model.explorer.visible)
            .clipped()
        }
        // Up to the panel's top edge: the hidden title bar would leave an empty band over the tabs.
        .ignoresSafeArea(.container, edges: .top)
    }

    /// The sidebar's laid-out width: the saved one, taken from the editor, which keeps `EdgeSnap.minEditorWidth` when
    /// there is room (the panel's frame never changes for the sidebar; it never goes below 160).
    private var sidebarWidth: CGFloat {
        EdgeSnap.sidebarWidth(model.explorer.width, panelWidth: contentWidth)
    }

    /// The divider drag's limit: `ExplorerModel.maxWidth`, and the editor keeps `EdgeSnap.minEditorWidth` when there is room.
    private var sidebarMaxWidth: CGFloat {
        EdgeSnap.sidebarWidth(ExplorerModel.maxWidth, panelWidth: contentWidth)
    }

    /// The toolbar, a hairline and the editor, right of the sidebar.
    private var editorColumn: some View {
        VStack(spacing: 0) {
            // The toolbar band, edge to edge, its content lined up with the tab row's.
            toolbar
                .padding(.leading, Self.tabRowInsets.leading)
                .padding(.trailing, 6)
                .padding(.vertical, 4)
                // Too narrow for its buttons: cut on the right, the path stays.
                .frame(minWidth: 0, maxWidth: .infinity, alignment: .leading)
                .background(Palette.toolbarFill)
            Rectangle()
                .fill(Palette.surfaceBorder)
                .frame(height: 1)
            ZStack {
                // Kept in the hierarchy while Settings shows, so switching back is instant.
                EditorContainer(host: model.host)
                    .opacity(model.isContentReady ? 1 : 0)
                    .allowsHitTesting(!model.isSettingsActive)
                if model.isSettingsActive {
                    SettingsTabView(updater: updater)
                } else if model.isPanelShown && !model.isContentReady {
                    let activeId = model.store.activeId
                    // `onAppear` inside the identity, so a switch between two waiting tabs stamps it again.
                    PlaceholderCard(message: model.unavailableMessage)
                        .onAppear { model.placeholderDidAppear(for: activeId) }
                        .id(activeId)
                }
            }
            // The editor (and its placeholder) edge to edge, to the panel's sides and bottom; Settings keeps its glass
            // cards on the panel.
            .background {
                if !model.isSettingsActive { Palette.surface }
            }
            .clipped()
        }
    }

    /// Left: the active file's path ("~/…" under the home folder; none for an untitled tab or Settings). Right-aligned:
    /// the table of contents (Markdown), the view switch (Markdown), Wrap, and "⋯" with the active tab's menu.
    private var toolbar: some View {
        HStack(spacing: 6) {
            if let path = model.store.activeDocument?.path {
                Text((path as NSString).abbreviatingWithTildeInPath)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .help(path)
            }
            Spacer(minLength: 0)
            // Markdown tabs only.
            if let mode = model.activeMode {
                TOCButton(model: model)
                ModeSwitch(selection: Binding(get: { mode }, set: { model.setMode($0) }))
            }
            ToolbarToggle(systemImage: "arrow.turn.down.left", help: "Wrap (⌥Z)", isOn: model.wrap,
                          shortcut: KeyboardShortcut("z", modifiers: .option)) {
                model.toggleWrap()
            }
            .disabled(model.activeMode == .wysiwyg || model.isSettingsActive)
            if let document = model.store.activeDocument {
                Menu {
                    TabMenu(model: model, document: document)
                } label: {
                    Image(nsImage: Self.verticalEllipsis)
                }
                .menuStyle(.borderlessButton)
                .menuIndicator(.hidden)
                .fixedSize()
                .frame(width: 30, height: 24)
                .help("More")
                .accessibilityLabel(Text("More"))
            }
        }
        // The same height with or without the Markdown controls (code tabs, Settings).
        .frame(minHeight: 26)
    }

    /// "⋯" standing up: SF Symbols has no plain vertical ellipsis, and a menu's label ignores SwiftUI rotation, so the
    /// symbol is drawn turned into a template image (tinted like the other toolbar icons).
    private static let verticalEllipsis: NSImage = {
        guard let symbol = NSImage(systemSymbolName: "ellipsis", accessibilityDescription: "More")?
            .withSymbolConfiguration(.init(pointSize: 13, weight: .regular)) else { return NSImage() }
        let size = symbol.size
        let image = NSImage(size: NSSize(width: size.height, height: size.width), flipped: false) { rect in
            let transform = NSAffineTransform()
            transform.translateX(by: rect.width / 2, yBy: rect.height / 2)
            transform.rotate(byDegrees: 90)
            transform.translateX(by: -size.width / 2, yBy: -size.height / 2)
            transform.concat()
            symbol.draw(in: NSRect(origin: .zero, size: size))
            return true
        }
        image.isTemplate = true
        return image
    }()
}

/// The hairline between the Explorer sidebar and the editor. Dragging it (a grab area over the sidebar's edge) sets the
/// sidebar's width live, between `ExplorerModel.minWidth` and `maxWidth`, trading width with the editor; the panel's
/// frame is left alone. The end of the drag saves it (`ExplorerModel.endResize`).
private struct SidebarDivider: View {
    let explorer: ExplorerModel
    /// The sidebar's laid-out width (narrower than the saved one in a narrow panel): where a drag starts.
    let width: CGFloat
    let maxWidth: CGFloat
    /// The sidebar's width when the drag started.
    @State private var startWidth: CGFloat?

    var body: some View {
        Rectangle()
            .fill(Palette.surfaceBorder)
            .frame(width: 1)
            .overlay(alignment: .trailing) {
                Color.clear
                    .frame(width: 6)
                    .contentShape(Rectangle())
                    .pointerStyle(.columnResize)
                    .gesture(
                        DragGesture(minimumDistance: 1, coordinateSpace: .global)
                            .onChanged { value in
                                let start = startWidth ?? width
                                startWidth = start
                                explorer.setWidth(min(start + value.translation.width, maxWidth))
                            }
                            .onEnded { _ in
                                startWidth = nil
                                explorer.endResize()
                            })
            }
    }
}

/// The table of contents: a button that lists the active Markdown tab's headings (read from its editor when the
/// popover opens), indented by level; a click puts the caret at that heading and scrolls to it.
private struct TOCButton: View {
    let model: PanelEditorModel
    @State private var shown = false
    @State private var headings: [TOCHeading]?

    var body: some View {
        ToolbarToggle(systemImage: "list.bullet.indent", help: "Table of Contents", isOn: shown, shortcut: nil) {
            shown.toggle()
        }
        .popover(isPresented: $shown, arrowEdge: .bottom) {
            TOCList(headings: headings) { heading in
                shown = false
                model.jumpToHeading(heading.index)
            }
            .task {
                headings = nil
                headings = await model.headings()
            }
        }
    }
}

private struct TOCList: View {
    /// Nil while they are read.
    let headings: [TOCHeading]?
    let select: (TOCHeading) -> Void

    var body: some View {
        Group {
            if let headings, headings.isEmpty {
                Text("No headings")
                    .foregroundStyle(.secondary)
                    .padding(12)
            } else if let headings {
                let top = headings.map(\.level).min() ?? 1
                ScrollView {
                    VStack(alignment: .leading, spacing: 0) {
                        ForEach(headings) { heading in
                            TOCRow(heading: heading, indent: CGFloat(heading.level - top) * 12) { select(heading) }
                        }
                    }
                    .padding(6)
                }
                // A scroll view has no height of its own: the popover would shrink to one row.
                .frame(height: min(CGFloat(headings.count) * 24 + 12, 360))
            } else {
                ProgressView().controlSize(.small).padding(12)
            }
        }
        .frame(minWidth: 220, maxWidth: 320)
    }
}

private struct TOCRow: View {
    let heading: TOCHeading
    let indent: CGFloat
    let action: () -> Void
    @State private var hovered = false

    var body: some View {
        Button(action: action) {
            Text(heading.text.isEmpty ? "Untitled heading" : heading.text)
                .font(heading.level == 1 ? .callout.weight(.semibold) : .callout)
                .foregroundStyle(heading.level <= 2 ? Color.primary : Color.secondary)
                .lineLimit(1)
                .truncationMode(.tail)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.leading, 8 + indent)
                .padding(.trailing, 8)
                .frame(height: 24)
                .background {
                    RoundedRectangle(cornerRadius: 5, style: .continuous)
                        .fill(hovered ? Palette.hoverFill : .clear)
                }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovered = $0 }
    }
}

/// One entry of the table of contents: the `index`-th heading of the active tab, its level (1-6) and text.
struct TOCHeading: Identifiable, Sendable {
    let index: Int
    let level: Int
    let text: String
    var id: Int { index }
}

/// The toolbar's WYSIWYG/Source switch: a small icon-only segmented control with square corners, so it never reads
/// as one more row of file tabs. The selected segment is a raised light square that slides between the two.
private struct ModeSwitch: View {
    @Binding var selection: EditorMode
    @Namespace private var namespace
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        HStack(spacing: 0) {
            ForEach([EditorMode.wysiwyg, .source], id: \.self) { mode in
                let selected = mode == selection
                Button {
                    withAnimation(reduceMotion ? nil : Motion.standard) { selection = mode }
                } label: {
                    Image(systemName: mode == .wysiwyg ? "doc.richtext" : "chevron.left.forwardslash.chevron.right")
                        .font(.system(size: 11, weight: selected ? .semibold : .regular))
                        .foregroundStyle(selected ? Color.primary : Color.secondary)
                        .frame(width: 26, height: 20)
                        .background {
                            if selected {
                                RoundedRectangle(cornerRadius: 4, style: .continuous)
                                    .fill(Palette.segmentFill)
                                    .shadow(color: .black.opacity(0.15), radius: 1, y: 0.5)
                                    .matchedGeometryEffect(id: "segment", in: namespace)
                            }
                        }
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(mode == .wysiwyg ? "WYSIWYG" : "Markdown Source")
                .accessibilityLabel(Text(mode == .wysiwyg ? "WYSIWYG" : "Markdown Source"))
                .accessibilityAddTraits(selected ? .isSelected : [])
            }
        }
        .padding(2)
        .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Palette.segmentTrack))
        .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous)
            .strokeBorder(Palette.surfaceBorder, lineWidth: 1).allowsHitTesting(false))
    }
}

/// Shows the host's container view; the host adds and removes the web view inside it.
private struct EditorContainer: NSViewRepresentable {
    let host: EditorHost

    func makeNSView(context: Context) -> NSView { host.container }

    func updateNSView(_ nsView: NSView, context: Context) {}
}

/// Covers the editor card until its content is ready; the spinner fades in only after 150 ms, so fast
/// loads never flash it. With a `message` (a tab that gets no editor) it shows the message instead.
private struct PlaceholderCard: View {
    let message: String?
    @State private var showsSpinner = false

    var body: some View {
        Color.clear
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .overlay {
                if let message {
                    Text(message)
                        .foregroundStyle(.secondary)
                } else {
                    ProgressView()
                        .controlSize(.small)
                        .opacity(showsSpinner ? 1 : 0)
                }
            }
            .task {
                try? await Task.sleep(for: .milliseconds(150))
                guard !Task.isCancelled else { return }
                withAnimation(Motion.standard) { showsSpinner = true }
            }
    }
}

/// An icon button that shows an on state, for the panel toolbar and the tab bar.
struct ToolbarToggle: View {
    let systemImage: String
    let help: LocalizedStringKey
    let isOn: Bool
    let shortcut: KeyboardShortcut?
    let action: () -> Void
    @State private var hovered = false
    @Environment(\.isEnabled) private var isEnabled

    var body: some View {
        Button(action: action) {
            Image(systemName: systemImage)
                .font(.body)
                .frame(width: 30, height: 24)
                .background {
                    Capsule()
                        .fill(isOn ? Palette.selectedFill : hovered ? Palette.hoverFill : .clear)
                }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .keyboardShortcut(shortcut)
        .help(help)
        .accessibilityLabel(Text(help))
        .accessibilityAddTraits(isOn ? .isSelected : [])
        .opacity(isEnabled ? 1 : 0.45)
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
    }
}
