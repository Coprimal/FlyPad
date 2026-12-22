// The Explorer sidebar's state and actions: the open folder's tree, the selection, the inline name field, the filter,
// FlyPad's own clipboard, and the sidebar's visibility, width and view (Explorer or Search). The view draws it and
// calls its actions; opening, renaming and moving go through `PanelEditorModel`.
import AppKit
import Observation
import os

/// One open folder (or none) in the Explorer sidebar. Tree paths keep the root's spelling (standardized, no trailing
/// "/"); only comparisons with a tab's file resolve symlinks (`/tmp` vs `/private/tmp`). Folders are listed off the
/// main thread, one after another in the order asked (`ExplorerIO`'s serial queue), so a folder's parent is always
/// merged before it. A listing whose folder is no longer the root or a folder in its loaded parent is dropped, so the
/// tree never holds orphan entries. Owned by `PanelEditorModel`, created after `TabStore.restore()`: its creation
/// restores the saved sidebar.
@MainActor
@Observable
final class ExplorerModel {
    /// The sidebar's width range and default, in points.
    static let defaultWidth: CGFloat = 200
    static let minWidth: CGFloat = 160
    static let maxWidth: CGFloat = 400
    /// A folder's spinner shows only when its listing takes longer than this.
    static let spinnerDelay: Duration = .milliseconds(150)

    /// The inline name field: a row being renamed, or the name of a new file or folder in a folder.
    struct NameField: Equatable {
        enum Target: Equatable {
            case rename(String)
            case create(in: String, isDirectory: Bool)
        }

        var target: Target
        var text: String
        /// Why the last commit was refused; the field stays open.
        var error: String?
    }

    /// FlyPad's own clipboard (Copy / Cut in the tree); the system clipboard is left alone.
    struct Clipboard: Equatable {
        var path: String
        var isCut: Bool
    }

    /// What the sidebar shows under its switcher: the folder's tree or the search.
    enum SidebarView {
        case explorer, search
    }

    /// The open folder; nil: the sidebar shows its empty state (Open Folder button).
    private(set) var root: String?
    private(set) var tree: FileTree?
    /// The selected row's path.
    var selection: String?
    var nameField: NameField?
    /// Type-to-filter text; empty: no filter.
    var filter = ""
    private(set) var clipboard: Clipboard?
    private(set) var visible: Bool
    /// The sidebar's width while shown.
    private(set) var width: CGFloat
    /// The sidebar's view; in memory only (not saved).
    var view = SidebarView.explorer
    /// The sidebar search in the open folder; cleared when the folder closes or changes.
    let search = SearchModel()
    /// Folders whose listing has taken longer than `spinnerDelay` so far (their row shows a spinner).
    private(set) var loading: Set<String> = []
    /// A row the view scrolls into view (reveal, keyboard moves); the view sets it back to nil once scrolled.
    var scrollTarget: String?

    /// The shown rows: the tree's, or the filter's matches.
    var rows: [FileTree.Row] { tree?.filter(filter) ?? [] }

    @ObservationIgnored weak var editor: PanelEditorModel?
    @ObservationIgnored private let store: TabStore
    @ObservationIgnored private let io = ExplorerIO()
    @ObservationIgnored private var watcher: FolderWatcher?
    /// Bumped at every Open and Close: a listing from an earlier folder is dropped.
    @ObservationIgnored private var generation = 0
    /// From Open (or restore) until the root and the saved expanded folders are listed: the session is not written
    /// meanwhile (it would drop the expanded folders not listed yet), and a reveal waits.
    @ObservationIgnored private var opening = false
    @ObservationIgnored private var pendingLoads: Set<String> = []
    /// The file the latest reveal is expanding the parents of.
    @ObservationIgnored private var revealing: String?

    /// Reads the saved sidebar (`TabStore.explorer`): width and visibility now, so the panel's first frame has them;
    /// the folder and its expanded folders are listed off the main thread.
    init(store: TabStore) {
        self.store = store
        let session = store.explorer
        width = Self.clamped(session?.width.map { CGFloat($0) } ?? Self.defaultWidth)
        visible = session?.visible ?? (session?.folder != nil)
        search.explorer = self
        if let folder = session?.folder {
            let root = Self.normalized(folder)
            Log.panel.notice("explorer restore folder=\(root, privacy: .public)")
            start(root, expanded: Self.restoredExpanded(session?.expanded ?? [], in: root))
        }
    }

    // MARK: Folder and sidebar

    /// Open Folder: `path` becomes the root (unless it already is) and the sidebar shows.
    func openFolder(_ path: String) {
        let folder = Self.normalized(path)
        if folder != root {
            reset()
            Log.panel.notice("explorer open folder=\(folder, privacy: .public)")
            start(folder, expanded: [])
        }
        setVisible(true)
        persist()
    }

    /// Close Folder: the watcher stops, the folder and its expanded folders leave the session, the sidebar hides.
    func closeFolder() {
        if let root { Log.panel.notice("explorer close folder=\(root, privacy: .public)") }
        reset()
        setVisible(false)
        persist()
    }

    /// ⇧⌘E: shown on Search, it switches to the Explorer; else it shows or hides the sidebar (with no folder open,
    /// showing it shows the empty state).
    func toggleSidebar() {
        if visible, view == .search {
            view = .explorer
        } else {
            setVisible(!visible)
        }
    }

    /// ⇧⌘F (and the switcher): the sidebar shows on Search and its query field takes the keyboard.
    func showSearch() {
        view = .search
        setVisible(true)
        search.requestQueryFocus()
    }

    /// The divider drag, live: the panel frame is left alone.
    func setWidth(_ value: CGFloat) {
        width = Self.clamped(value)
    }

    /// The divider drag ended: the width is saved.
    func endResize() {
        Log.panel.notice("explorer width=\(Double(self.width), privacy: .public)")
        persist()
    }

    // MARK: Tree

    func expand(_ path: String) {
        guard let tree, path != tree.root, !tree.expanded.contains(path) else { return }
        self.tree?.expanded.insert(path)
        if tree.entries[path] == nil { load(path, spinner: true) }
        persist()
    }

    /// The selection, when under the folder, moves to the folder.
    func collapse(_ path: String) {
        guard tree?.expanded.contains(path) == true else { return }
        tree?.expanded.remove(path)
        if let selection, selection != path, ExplorerPaths.isInside(selection, path) { self.selection = path }
        persist()
    }

    func toggle(_ path: String) {
        if tree?.expanded.contains(path) == true { collapse(path) } else { expand(path) }
    }

    /// The selection moves to its top-level folder.
    func collapseAll() {
        guard let tree, !tree.expanded.isEmpty else { return }
        self.tree?.expanded = []
        if var path = selection, ExplorerPaths.isInside(path, tree.root) {
            while Self.parent(path) != tree.root, path != tree.root { path = Self.parent(path) }
            selection = path
        }
        persist()
    }

    /// Lists every loaded folder again.
    func refresh() {
        guard let tree else { return }
        refresh(Set(tree.entries.keys))
    }

    /// The active tab's file, when it is inside the root, is revealed (`reveal`).
    func revealActiveTab() {
        guard let document = store.activeDocument, document.kind == .file, let path = document.path else { return }
        reveal(path)
    }

    /// `file`'s parents are expanded (listed when not loaded yet, in order), then its row is selected and scrolled to.
    /// Nothing when it is outside the root.
    func reveal(_ file: String) {
        guard let tree, !opening, let path = treePath(for: file), path != tree.root else { return }
        if selection == path, isShown(path, in: tree) { return }
        var chain: [String] = []
        var folder = Self.parent(path)
        while folder != tree.root {
            chain.insert(folder, at: 0)
            folder = Self.parent(folder)
        }
        revealing = path
        self.tree?.expanded.formUnion(chain)
        let unloaded = chain.filter { tree.entries[$0] == nil }
        guard let last = unloaded.last else { return finishReveal(path) }
        let finish: @MainActor @Sendable () -> Void = { [weak self] in self?.finishReveal(path) }
        for folder in unloaded { load(folder, spinner: true, then: folder == last ? finish : nil) }
    }

    // MARK: Clicks and keys

    /// A single click: the row is selected; a folder opens or closes, a file opens as the preview tab (the tree keeps
    /// the keyboard).
    func click(_ row: FileTree.Row) {
        selection = row.path
        if row.isDirectory {
            toggle(row.path)
        } else {
            editor?.openPreview(URL(filePath: row.path), focus: false)
        }
    }

    /// A double click (added to the single click): a file's tab becomes permanent and the editor takes the keyboard.
    func doubleClick(_ row: FileTree.Row) {
        guard !row.isDirectory else { return }
        editor?.openPermanent(URL(filePath: row.path), focus: true)
    }

    /// ↓ (`offset` 1) and ↑ (-1); with nothing selected, the first or the last row.
    func moveSelection(_ offset: Int) {
        let rows = rows
        guard !rows.isEmpty else { return }
        let index = if let selection, let current = rows.firstIndex(where: { $0.path == selection }) {
            min(max(current + offset, 0), rows.count - 1)
        } else {
            offset > 0 ? 0 : rows.count - 1
        }
        select(rows[index].path)
    }

    /// →: a closed folder opens; an open one selects its first child.
    func expandOrDescend() {
        let rows = rows
        guard let row = rows.first(where: { $0.path == selection }), row.isDirectory else { return }
        if !row.expanded {
            expand(row.path)
        } else if let child = FileTree.firstChild(of: row.path, in: rows) {
            select(child.path)
        }
    }

    /// ←: an open folder closes (not while filtering, where it shows its matches); else its folder is selected.
    func collapseOrAscend() {
        let rows = rows
        guard let row = rows.first(where: { $0.path == selection }) else { return }
        if row.isDirectory, row.expanded, filter.isEmpty {
            collapse(row.path)
        } else if let parent = FileTree.parentRow(of: row.path, in: rows) {
            select(parent.path)
        }
    }

    /// ⌘↓: a file opens as a permanent tab with the keyboard in the editor; a folder opens or closes.
    func openSelection() {
        guard let row = rows.first(where: { $0.path == selection }) else { return }
        if row.isDirectory {
            toggle(row.path)
        } else {
            editor?.openPermanent(URL(filePath: row.path), focus: true)
        }
    }

    /// Typing in the tree adds to the filter.
    func type(_ text: String) {
        filter += text
    }

    /// Esc: ends the name field, else clears the filter. False when it did neither (the panel then hides).
    func handleEscape() -> Bool {
        if cancelNameField() { return true }
        guard !filter.isEmpty else { return false }
        filter = ""
        return true
    }

    // MARK: Name field

    /// Rename (Enter): the selected row's name turns into a field.
    func beginRename() {
        guard let path = selection, let tree, path != tree.root, ExplorerPaths.isInside(path, tree.root) else { return }
        nameField = NameField(target: .rename(path), text: Self.name(path))
        // A right-click does not make the non-activating panel key: the field needs the keyboard.
        editor?.host.container.window?.makeKey()
    }

    /// New File / New Folder: a name field in the selected folder (the selected file's folder, else the root), which
    /// opens.
    func beginCreate(isDirectory: Bool) {
        guard let root else { return }
        var folder = root
        if let row = rows.first(where: { $0.path == selection }) {
            folder = row.isDirectory ? row.path : Self.parent(row.path)
        }
        expand(folder)
        nameField = NameField(target: .create(in: folder, isDirectory: isDirectory), text: "")
        editor?.host.container.window?.makeKey()
    }

    /// Ends the name field without a change. True when one was open.
    @discardableResult
    func cancelNameField() -> Bool {
        guard nameField != nil else { return false }
        nameField = nil
        return true
    }

    /// Return in the name field: renames, or creates the file or folder. A refused name keeps the field open with
    /// the reason; a new file opens as a permanent tab with the keyboard in the editor.
    func commitNameField() {
        guard let field = nameField else { return }
        guard let name = ExplorerPaths.validName(field.text) else {
            let trimmed = field.text.trimmingCharacters(in: .whitespacesAndNewlines)
            return showError(trimmed.isEmpty ? "A file or folder name must be provided."
                : "The name \"\(trimmed)\" is not valid as a file or folder name.", for: field.target)
        }
        switch field.target {
        case .rename(let path): commitRename(path, to: name)
        case .create(let folder, let isDirectory): commitCreate(name, in: folder, isDirectory: isDirectory)
        }
    }

    private func commitRename(_ path: String, to name: String) {
        let target = NameField.Target.rename(path)
        let to = Self.child(Self.parent(path), name)
        guard to != path else {
            nameField = nil
            return
        }
        // A change of case only is no clash.
        if name.lowercased() != Self.name(path).lowercased(), names(in: Self.parent(path)).contains(name.lowercased()) {
            return showError(Self.takenMessage(name), for: target)
        }
        editor?.relocate(from: path, to: to) { [weak self] ok in
            guard let self else { return }
            guard ok else { return showError("\"\(Self.name(path))\" could not be renamed to \"\(name)\".", for: target) }
            if nameField?.target == target { nameField = nil }
            moved(from: path, to: to)
        }
    }

    private func commitCreate(_ name: String, in folder: String, isDirectory: Bool) {
        let target = NameField.Target.create(in: folder, isDirectory: isDirectory)
        // Hidden entries (`.git`…) are not in the tree: the exclusive create refuses those (`.exists`).
        if names(in: folder).contains(name.lowercased()) { return showError(Self.takenMessage(name), for: target) }
        let done: @MainActor @Sendable (Result<String, ExplorerIO.Failure>) -> Void = { [weak self] result in
            self?.created(result, name: name, target: target)
        }
        if isDirectory {
            io.createFolder(named: name, in: folder, done: done)
        } else {
            io.createFile(named: name, in: folder, done: done)
        }
    }

    private func created(_ result: Result<String, ExplorerIO.Failure>, name: String, target: NameField.Target) {
        guard case .create(let folder, let isDirectory) = target else { return }
        switch result {
        case .success(let path):
            if nameField?.target == target { nameField = nil }
            refresh([folder]) { [weak self] in self?.select(path) }
            if !isDirectory { editor?.openPermanent(URL(filePath: path), focus: true) }
        case .failure(.exists):
            showError(Self.takenMessage(name), for: target)
        case .failure:
            showError("\"\(name)\" could not be created.", for: target)
        }
    }

    private func showError(_ message: String, for target: NameField.Target) {
        guard nameField?.target == target else { return }
        nameField?.error = message
    }

    // MARK: File operations

    /// Delete (⌘⌫): after a confirmation sheet, the selected entry goes to the Trash; open tabs under it are checked
    /// again (they show Missing, never closed).
    func deleteSelection() {
        guard let path = selection, let tree, path != tree.root, ExplorerPaths.isInside(path, tree.root),
              let window = editor?.host.container.window, window.attachedSheet == nil else { return }
        let isDirectory = rows.first { $0.path == path }?.isDirectory ?? false
        let alert = NSAlert()
        alert.messageText = isDirectory
            ? "Are you sure you want to delete \"\(Self.name(path))\" and its contents?"
            : "Are you sure you want to delete \"\(Self.name(path))\"?"
        alert.informativeText = "You can restore it from the Trash."
        alert.addButton(withTitle: "Move to Trash")
        alert.addButton(withTitle: "Cancel")
        // An LSUIElement app with a non-activating panel: the sheet takes typing only once FlyPad is active.
        NSApp.activate(ignoringOtherApps: true)
        alert.beginSheetModal(for: window) { [weak self] response in
            MainActor.assumeIsolated {
                guard response == .alertFirstButtonReturn else { return }
                self?.trash(path)
            }
        }
    }

    private func trash(_ path: String) {
        io.trash(path) { [weak self] ok in
            guard let self else { return }
            guard ok else { return NSSound.beep() }
            store.recheck(under: path)
            if let selection, ExplorerPaths.isInside(selection, path) { self.selection = nil }
            if let clipboard, ExplorerPaths.isInside(clipboard.path, path) { self.clipboard = nil }
            refresh([Self.parent(path)])
        }
    }

    /// ⌘C / ⌘X in the tree.
    func copySelection() {
        setClipboard(isCut: false)
    }

    func cutSelection() {
        setClipboard(isCut: true)
    }

    /// ⌘V in the tree: into the selected folder (the selected file's folder, else the root). A cut entry moves there
    /// (`ExplorerPaths.moveCheck`); a copied one is copied (keeping its name when free, else a copy name).
    func paste() {
        guard let clipboard, let root else { return }
        guard ExplorerPaths.isMovableSource(clipboard.path, root: root) else {
            Log.panel.notice("explorer paste refused: outside the root from=\(clipboard.path, privacy: .public)")
            return NSSound.beep()
        }
        var folder = root
        if let row = rows.first(where: { $0.path == selection }) {
            folder = row.isDirectory ? row.path : Self.parent(row.path)
        }
        if clipboard.isCut {
            move(clipboard.path, into: folder) { [weak self] ok in
                if ok, self?.clipboard?.isCut == true { self?.clipboard = nil }
            }
            return
        }
        io.copy(clipboard.path, into: folder, root: root) { [weak self] result in
            guard let self else { return }
            guard case .success(let path) = result else { return NSSound.beep() }
            if folder != tree?.root { tree?.expanded.insert(folder) }
            refresh([folder]) { [weak self] in self?.select(path) }
            persist()
        }
    }

    /// A tree row dropped on `folder` (a folder row, or the root): moves it there. False when refused. The dragged
    /// path comes from a pasteboard any app can write: it must be a plain absolute path (no "." or ".." segment) of a
    /// row shown in the tree, and `folder` the root or a folder row shown in it.
    @discardableResult
    func drop(path: String, onto folder: String) -> Bool {
        let rows = rows
        guard let root, ExplorerPaths.isMovableSource(path, root: root),
              rows.contains(where: { $0.path == path }),
              folder == root || rows.contains(where: { $0.path == folder && $0.isDirectory }) else {
            Log.panel.notice(
                "explorer drop refused: not a shown row from=\(path, privacy: .public) to=\(folder, privacy: .public)")
            return false
        }
        return move(path, into: folder)
    }

    /// Copy Path: the absolute path.
    func copyPath(_ path: String) {
        writePasteboard(path)
    }

    /// Copy Relative Path: relative to the root.
    func copyRelativePath(_ path: String) {
        writePasteboard(relative(path) ?? path)
    }

    func revealInFinder(_ path: String) {
        NSWorkspace.shared.activateFileViewerSelecting([URL(filePath: path)])
        Log.panel.notice("explorer reveal in finder path=\(path, privacy: .public)")
    }

    // MARK: Helpers

    private func setVisible(_ value: Bool) {
        guard value != visible else { return }
        visible = value
        Log.panel.notice("explorer sidebar \(value ? "shown" : "hidden", privacy: .public)")
        persist()
    }

    /// Opens `folder` as the root with `expanded` (absolute) folders expanded: the root and those folders are
    /// listed, shallowest first, then the session is written and the active tab revealed.
    private func start(_ folder: String, expanded: [String]) {
        root = folder
        var tree = FileTree(root: folder)
        tree.expanded = Set(expanded)
        self.tree = tree
        opening = true
        watcher = FolderWatcher(
            root: folder,
            loaded: { [weak self] in self?.tree.map { Set($0.entries.keys) } ?? [] },
            onChange: { [weak self] folders in self?.refresh(folders) })
        let folders = [folder] + Self.byDepth(Array(Set(expanded)))
        let last = folders[folders.count - 1]
        let finish: @MainActor @Sendable () -> Void = { [weak self] in self?.finishOpening() }
        for path in folders { load(path, spinner: path == folder, then: path == last ? finish : nil) }
    }

    private func finishOpening() {
        opening = false
        persist()
        revealActiveTab()
    }

    /// No folder any more (state only: the caller writes the session and sets the visibility).
    private func reset() {
        watcher?.stop()
        watcher = nil
        generation += 1
        root = nil
        tree = nil
        selection = nil
        nameField = nil
        filter = ""
        clipboard = nil
        loading = []
        pendingLoads = []
        opening = false
        revealing = nil
        scrollTarget = nil
        search.clear()
    }

    /// Lists `folders` again, shallowest first. `then` runs after the last one.
    private func refresh(_ folders: Set<String>, then: (@MainActor @Sendable () -> Void)? = nil) {
        guard root != nil else { return }
        let sorted = Self.byDepth(Array(folders))
        for folder in sorted { load(folder, then: folder == sorted.last ? then : nil) }
    }

    private func load(_ folder: String, spinner: Bool = false, then: (@MainActor @Sendable () -> Void)? = nil) {
        let generation = generation
        if spinner {
            pendingLoads.insert(folder)
            Task { [weak self] in
                try? await Task.sleep(for: Self.spinnerDelay)
                guard let self, self.generation == generation, pendingLoads.contains(folder) else { return }
                loading.insert(folder)
            }
        }
        io.list(folder) { [weak self] result in
            guard let self, self.generation == generation else { return }
            apply(result, for: folder)
            then?()
        }
    }

    /// Merges a listing. The root failing to list (missing, unreadable) closes it, the sidebar keeping its
    /// visibility (the empty state). Another folder that failed, or is no longer a folder in its loaded parent, leaves
    /// `expanded`.
    private func apply(_ result: Result<[FileTree.Entry], ExplorerIO.Failure>, for folder: String) {
        pendingLoads.remove(folder)
        loading.remove(folder)
        guard let tree else { return }
        let expandedBefore = tree.expanded
        if folder == tree.root {
            guard case .success(let listing) = result else {
                Log.panel.notice("explorer root unreadable folder=\(folder, privacy: .public)")
                reset()
                persist()
                return
            }
            self.tree?.merge(listing: listing, for: folder)
        } else if case .success(let listing) = result, isListed(folder, in: tree) {
            self.tree?.merge(listing: listing, for: folder)
        } else {
            self.tree?.expanded.remove(folder)
        }
        if self.tree?.expanded != expandedBefore { persist() }
    }

    private func finishReveal(_ path: String) {
        guard revealing == path else { return }
        revealing = nil
        persist()
        guard let tree, isShown(path, in: tree) else { return }
        select(path)
    }

    private func select(_ path: String) {
        selection = path
        scrollTarget = path
    }

    private func setClipboard(isCut: Bool) {
        guard let path = selection, let tree, path != tree.root, ExplorerPaths.isInside(path, tree.root) else { return }
        clipboard = Clipboard(path: path, isCut: isCut)
    }

    /// Moves `source` into `folder` (cut and paste, drag and drop) through `PanelEditorModel.relocate`. False, with
    /// nothing moved, when `ExplorerPaths.moveCheck` refuses it (a beep, except for a move onto its own folder).
    @discardableResult
    private func move(_ source: String, into folder: String,
                      done: (@MainActor @Sendable (Bool) -> Void)? = nil) -> Bool {
        guard let root else { return false }
        if let refusal = ExplorerPaths.moveCheck(source: source, targetFolder: folder, root: root,
                                                 existing: names(in: folder)) {
            Log.panel.notice(
                "explorer move refused from=\(source, privacy: .public) to=\(folder, privacy: .public) reason=\(String(describing: refusal), privacy: .public)")
            if refusal != .sameFolder { NSSound.beep() }
            return false
        }
        let to = Self.child(folder, Self.name(source))
        editor?.relocate(from: source, to: to) { [weak self] ok in
            guard let self else { return }
            if ok {
                // Into a closed folder: it opens, so the moved entry shows.
                if folder != tree?.root { tree?.expanded.insert(folder) }
                moved(from: source, to: to)
            } else {
                NSSound.beep()
            }
            done?(ok)
        }
        return true
    }

    /// After a rename or move: the selection, the clipboard and the expanded folders follow it, both parents and the
    /// moved expanded folders are listed again, and the moved entry is selected.
    private func moved(from: String, to: String) {
        guard let tree else { return }
        if let selection, let path = ExplorerPaths.relocated(selection, from: from, to: to) { self.selection = path }
        if let clipboard, let path = ExplorerPaths.relocated(clipboard.path, from: from, to: to) {
            self.clipboard?.path = path
        }
        let movedExpanded = tree.expanded.compactMap { ExplorerPaths.relocated($0, from: from, to: to) }
        self.tree?.expanded = tree.expanded.filter { ExplorerPaths.relocated($0, from: from, to: to) == nil }
            .union(movedExpanded)
        // Saved once the parents list the new name: `persist` keeps only the expanded folders that are shown.
        refresh(Set([Self.parent(from), Self.parent(to)] + movedExpanded)) { [weak self] in
            self?.select(to)
            self?.persist()
        }
    }

    /// Writes the sidebar's state into the session: each key only when it differs from its default (`visible`: from
    /// "shown iff a folder is open"); nothing at all when every key is default.
    private func persist() {
        guard !opening else { return }
        var session = ExplorerSession()
        session.folder = root
        if let tree {
            let expanded = tree.expanded.filter { isShown($0, in: tree) }.compactMap(relative).sorted()
            session.expanded = expanded.isEmpty ? nil : expanded
        }
        session.visible = visible == (root != nil) ? nil : visible
        session.width = width == Self.defaultWidth ? nil : Double(width)
        store.explorer = session == ExplorerSession() ? nil : session
    }

    /// `file` (a tab's path) spelled under the root, or nil when outside it (compared through symlinks too).
    private func treePath(for file: String) -> String? {
        guard let root else { return nil }
        let file = Self.normalized(file)
        if ExplorerPaths.isInside(file, root) { return file }
        return ExplorerPaths.relocated(Self.resolved(file), from: Self.resolved(root), to: root)
    }

    /// True when `path` is in its loaded parent's entries and every folder above it (under the root) is expanded.
    private func isShown(_ path: String, in tree: FileTree) -> Bool {
        guard path != tree.root, ExplorerPaths.isInside(path, tree.root) else { return false }
        let parent = Self.parent(path)
        let name = Self.name(path)
        guard tree.entries[parent]?.contains(where: { $0.name == name }) == true else { return false }
        return parent == tree.root || (tree.expanded.contains(parent) && isShown(parent, in: tree))
    }

    /// True when `folder`'s parent is loaded and lists it as a folder.
    private func isListed(_ folder: String, in tree: FileTree) -> Bool {
        let name = Self.name(folder)
        return tree.entries[Self.parent(folder)]?.contains { $0.isDirectory && $0.name == name } == true
    }

    /// The loaded entries' names in `folder`, lowercased.
    private func names(in folder: String) -> Set<String> {
        Set(tree?.entries[folder]?.map { $0.name.lowercased() } ?? [])
    }

    /// `path` relative to the root, with "/" separators; nil for the root itself or outside it.
    private func relative(_ path: String) -> String? {
        guard let root, path != root, ExplorerPaths.isInside(path, root) else { return nil }
        let prefix = root.hasSuffix("/") ? root : root + "/"
        return String(path.dropFirst(prefix.count))
    }

    private func writePasteboard(_ string: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(string, forType: .string)
        Log.panel.notice("explorer copied path value=\(string, privacy: .public)")
    }

    /// The saved expanded folders (relative) as absolute paths; ones with a ".." or empty segment, or starting with
    /// "/", are dropped.
    private static func restoredExpanded(_ saved: [String], in root: String) -> [String] {
        saved.compactMap { relative in
            let segments = relative.split(separator: "/", omittingEmptySubsequences: false)
            guard !relative.hasPrefix("/"), !segments.contains(where: { $0.isEmpty || $0 == ".." }) else { return nil }
            return child(root, relative)
        }
    }

    private static func takenMessage(_ name: String) -> String {
        "A file or folder \"\(name)\" already exists at this location. Please choose a different name."
    }

    private static func clamped(_ width: CGFloat) -> CGFloat {
        min(max(width, minWidth), maxWidth)
    }

    /// Standardized ("." and ".." removed), without a trailing "/" (except "/"); symlinks kept.
    private static func normalized(_ path: String) -> String {
        var path = URL(filePath: path).standardized.path(percentEncoded: false)
        while path.count > 1, path.hasSuffix("/") { path.removeLast() }
        return path
    }

    /// Through every symlink (`realpath`); the path itself when it does not exist.
    private static func resolved(_ path: String) -> String {
        guard let resolved = realpath(path, nil) else { return path }
        defer { free(resolved) }
        return String(cString: resolved)
    }

    private static func byDepth(_ paths: [String]) -> [String] {
        paths.sorted { a, b in
            let (depthA, depthB) = (a.count(where: { $0 == "/" }), b.count(where: { $0 == "/" }))
            return depthA != depthB ? depthA < depthB : a < b
        }
    }

    private static func parent(_ path: String) -> String {
        (path as NSString).deletingLastPathComponent
    }

    private static func name(_ path: String) -> String {
        (path as NSString).lastPathComponent
    }

    private static func child(_ folder: String, _ name: String) -> String {
        folder.hasSuffix("/") ? folder + name : folder + "/" + name
    }
}
