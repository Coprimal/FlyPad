// The Explorer sidebar: the Explorer | Search switcher, then either a header (the folder's name and its actions) over
// the folder's tree (rows, the inline name field, the filter) or an Open Folder button when no folder is open, or the
// Search view. It draws `ExplorerModel` and calls its actions.
import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// The private drag type of a tree row (its path as UTF-8), known only to FlyPad: a row dropped on another app is
/// nothing, and files from other apps are never taken for a move. Declared in Info.plist (`UTExportedTypeDeclarations`):
/// SwiftUI's drop targets match `UTType`s, and an undeclared identifier has none, so no drop ever matched it.
private let treeRowType = UTType(exportedAs: "com.math2it.flypad.tree-row", conformingTo: .data)

/// A single click on a row selects it at once (a file opens as the preview tab, a folder opens or closes) and the tree
/// takes the keyboard; a double click adds "make permanent". Tree keys while it has the keyboard: ↑↓ move, → opens or
/// descends, ← closes or ascends, Return renames, ⌘↓ opens, typing filters (⌫ removes from the filter).
/// Esc, ⌘⌫ (delete) and ⌘C, ⌘X, ⌘V go through the panel's key monitor (`PanelEditorModel.explorerHasFocus`).
struct ExplorerView: View {
    let model: PanelEditorModel
    @FocusState private var treeFocused: Bool

    private var explorer: ExplorerModel { model.explorer }

    var body: some View {
        VStack(spacing: 0) {
            switcher
                .background(Palette.toolbarFill)
            Rectangle()
                .fill(Palette.surfaceBorder)
                .frame(height: 1)
            if explorer.view == .search {
                SearchView(model: model)
            } else {
                header
                Rectangle()
                    .fill(Palette.surfaceBorder)
                    .frame(height: 1)
                if let root = explorer.root {
                    tree(root)
                } else {
                    emptyState
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
    }

    // MARK: Switcher

    /// Explorer | Search, the same height as the toolbar.
    private var switcher: some View {
        HStack(spacing: 2) {
            ToolbarToggle(systemImage: "doc.on.doc", help: "Explorer (⇧⌘E)", isOn: explorer.view == .explorer,
                          shortcut: nil) {
                explorer.view = .explorer
            }
            ToolbarToggle(systemImage: "magnifyingglass", help: "Search (⇧⌘F)", isOn: explorer.view == .search,
                          shortcut: nil) {
                explorer.showSearch()
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 6)
        .padding(.vertical, 4)
        .frame(minHeight: 34)
    }

    // MARK: Header

    /// The folder's name, New File, New Folder, Refresh, Collapse All, and "⋯" (Open Folder…, Close Folder): the
    /// reachable entry points, as the LSUIElement app's menu bar is rarely visible. The same height as the toolbar.
    private var header: some View {
        HStack(spacing: 0) {
            Text(explorer.root.map { ($0 as NSString).lastPathComponent } ?? "Explorer")
                .font(.callout.weight(.semibold))
                .lineLimit(1)
                .truncationMode(.middle)
                .help(explorer.root ?? "")
            Spacer(minLength: 4)
            if explorer.root != nil {
                HeaderButton(systemImage: "doc.badge.plus", help: "New File…") {
                    explorer.beginCreate(isDirectory: false)
                }
                HeaderButton(systemImage: "folder.badge.plus", help: "New Folder…") {
                    explorer.beginCreate(isDirectory: true)
                }
                HeaderButton(systemImage: "arrow.clockwise", help: "Refresh Explorer") { explorer.refresh() }
                HeaderButton(systemImage: "rectangle.compress.vertical", help: "Collapse Folders in Explorer") {
                    explorer.collapseAll()
                }
            }
            Menu {
                Button("Open Folder…") { model.chooseFolder() }
                Button("Close Folder") { explorer.closeFolder() }
                    .disabled(explorer.root == nil)
            } label: {
                Image(systemName: "ellipsis")
            }
            .menuStyle(.borderlessButton)
            .menuIndicator(.hidden)
            .fixedSize()
            .frame(width: 24, height: 22)
            .help("More Actions")
            .accessibilityLabel(Text("More Actions"))
        }
        .padding(.leading, 10)
        .padding(.trailing, 4)
        .frame(height: 34)
    }

    // MARK: Tree

    private func tree(_ root: String) -> some View {
        let rows = explorer.rows
        let items = Self.items(rows, nameField: explorer.nameField, root: root)
        return VStack(spacing: 0) {
            if !explorer.filter.isEmpty { filterBar }
            ScrollViewReader { proxy in
                ScrollView {
                    LazyVStack(spacing: TreeRowStyle.spacing) {
                        if explorer.loading.contains(root) {
                            ProgressView().controlSize(.small).padding(8)
                        } else if rows.isEmpty, !explorer.filter.isEmpty {
                            Text("No matches")
                                .font(.callout)
                                .foregroundStyle(.secondary)
                                .padding(8)
                        }
                        ForEach(items) { item in
                            itemView(item, root: root)
                                .id(item.id)
                        }
                    }
                    .padding(6)
                }
                // Also when the reveal set it before the sidebar showed.
                .onChange(of: explorer.scrollTarget, initial: true) { _, target in
                    guard let target else { return }
                    proxy.scrollTo(target)
                    explorer.scrollTarget = nil
                }
            }
        }
        .contentShape(Rectangle())
        // The empty space: a row dropped there moves into the folder itself (files from other apps open as tabs); its
        // menu acts on the folder.
        .onDrop(of: [treeRowType, .fileURL], isTargeted: nil) { drop($0, onto: root) }
        .contextMenu { folderMenu(root) }
        .focusable()
        .focused($treeFocused)
        .focusEffectDisabled()
        .onKeyPress(phases: .down, action: keyPress)
        .onChange(of: treeFocused, initial: true) { _, focused in model.explorerHasFocus = focused }
        // Hidden (⇧⌘E) or closed: a name field left open would take the next Esc and come back with the sidebar.
        .onDisappear {
            model.explorerHasFocus = false
            explorer.cancelNameField()
        }
    }

    @ViewBuilder
    private func itemView(_ item: TreeItem, root: String) -> some View {
        switch item {
        case .row(let row):
            let renaming = explorer.nameField?.target == .rename(row.path)
            TreeRow(row: row, selected: explorer.selection == row.path, loading: explorer.loading.contains(row.path),
                    cut: explorer.clipboard == ExplorerModel.Clipboard(path: row.path, isCut: true),
                    click: { click(row) }, doubleClick: { explorer.doubleClick(row) },
                    drop: { drop($0, onto: row.isDirectory ? row.path : (row.path as NSString).deletingLastPathComponent) }) {
                if renaming { nameField } else { Text(row.name).font(.callout).lineLimit(1).truncationMode(.middle) }
            }
            .contextMenu { rowMenu(row) }
        case .newName(let depth, let isDirectory):
            HStack(spacing: 4) {
                Color.clear.frame(width: 12)
                FileIconView(name: explorer.nameField?.text ?? "", isDirectory: isDirectory, expanded: false)
                nameField
            }
            .padding(.leading, CGFloat(depth) * TreeRowStyle.indent)
            .modifier(TreeRowStyle(selected: true))
        case .error(let message, let depth):
            Text(message)
                .font(.caption)
                .foregroundStyle(.red)
                .fixedSize(horizontal: false, vertical: true)
                .padding(.horizontal, 6)
                .padding(.vertical, 4)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(.red, lineWidth: 1))
                .padding(.leading, CGFloat(depth) * TreeRowStyle.indent + 6)
        }
    }

    /// The inline name field (rename, or a new file's or folder's name).
    private var nameField: some View {
        TreeNameField(
            text: Binding(get: { explorer.nameField?.text ?? "" }, set: { text in
                explorer.nameField?.text = text
                explorer.nameField?.error = nil
            }),
            commit: { explorer.commitNameField() },
            cancel: { explorer.cancelNameField() },
            refocusTree: focusTree)
    }

    /// The filter typed in the tree: a label (the tree keeps the keyboard, so ↑↓ walk the matches) with a clear
    /// button.
    private var filterBar: some View {
        HStack(spacing: 4) {
            Image(systemName: "line.3.horizontal.decrease")
                .font(.system(size: 10))
                .foregroundStyle(.secondary)
            Text(explorer.filter)
                .font(.callout)
                .lineLimit(1)
                .truncationMode(.head)
            Spacer(minLength: 0)
            Button {
                explorer.filter = ""
            } label: {
                Image(systemName: "xmark.circle.fill")
            }
            .buttonStyle(.plain)
            .foregroundStyle(.secondary)
            .help("Clear Filter (Esc)")
            .accessibilityLabel(Text("Clear Filter"))
        }
        .padding(.horizontal, 8)
        .frame(height: 24)
        .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Palette.hoverFill))
        .padding([.horizontal, .top], 6)
    }

    private var emptyState: some View {
        VStack(spacing: 10) {
            Text("You have not yet opened a folder.")
                .font(.callout)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
            Button("Open Folder") { model.chooseFolder() }
                .buttonStyle(RaisedButtonStyle(height: 26, horizontalPadding: 12))
        }
        .padding(16)
        .frame(maxWidth: .infinity)
    }

    // MARK: Menus

    /// A row's right-click menu: each action first selects the row (they act on the selection).
    @ViewBuilder
    private func rowMenu(_ row: FileTree.Row) -> some View {
        let path = row.path
        let select = { explorer.selection = path }
        Button("New File…") {
            select()
            explorer.beginCreate(isDirectory: false)
        }
        Button("New Folder…") {
            select()
            explorer.beginCreate(isDirectory: true)
        }
        Button("Reveal in Finder") { explorer.revealInFinder(path) }
        Divider()
        Button("Cut") {
            select()
            explorer.cutSelection()
        }
        Button("Copy") {
            select()
            explorer.copySelection()
        }
        Button("Paste") {
            select()
            explorer.paste()
        }
        .disabled(explorer.clipboard == nil)
        Divider()
        Button("Copy Path") { explorer.copyPath(path) }
        Button("Copy Relative Path") { explorer.copyRelativePath(path) }
        Divider()
        Button("Rename…") {
            select()
            explorer.beginRename()
        }
        Button("Delete") {
            select()
            explorer.deleteSelection()
        }
    }

    /// The empty space's menu: acts on the folder itself.
    @ViewBuilder
    private func folderMenu(_ root: String) -> some View {
        Button("New File…") {
            explorer.selection = nil
            explorer.beginCreate(isDirectory: false)
        }
        Button("New Folder…") {
            explorer.selection = nil
            explorer.beginCreate(isDirectory: true)
        }
        Button("Reveal in Finder") { explorer.revealInFinder(root) }
        Divider()
        Button("Paste") {
            explorer.selection = nil
            explorer.paste()
        }
        .disabled(explorer.clipboard == nil)
        Divider()
        Button("Copy Path") { explorer.copyPath(root) }
    }

    // MARK: Clicks, keys and drops

    /// Selects at once (the model opens the preview in this frame), then the tree takes the keyboard from the editor.
    private func click(_ row: FileTree.Row) {
        explorer.click(row)
        focusTree()
    }

    /// The hosting view takes the first responder (from the web view), then the tree takes SwiftUI's focus.
    private func focusTree() {
        if let window = model.host.container.window {
            window.makeKey()
            window.makeFirstResponder(window.contentView)
        }
        treeFocused = true
    }

    private func keyPress(_ press: KeyPress) -> KeyPress.Result {
        guard explorer.nameField == nil else { return .ignored }
        let command = press.modifiers.contains(.command)
        switch press.key {
        case .upArrow where !command: explorer.moveSelection(-1)
        case .downArrow where command: explorer.openSelection()
        case .downArrow: explorer.moveSelection(1)
        case .leftArrow where !command: explorer.collapseOrAscend()
        case .rightArrow where !command: explorer.expandOrDescend()
        case .return where !command:
            // After this key press, as the context menu's Rename… is, and the tree lets go of SwiftUI's focus: started
            // inside the tree's key handling, with the tree still focused, the field showed without the keyboard.
            Task { @MainActor in
                explorer.beginRename()
                if explorer.nameField != nil { treeFocused = false }
            }
        // ⌫ sends U+007F, not `KeyEquivalent.delete`'s U+0008.
        case .delete, Self.backspace:
            guard !explorer.filter.isEmpty, press.modifiers.isEmpty else { return .ignored }
            explorer.filter.removeLast()
        default:
            // Printable text only: no ⌘ or ⌃ shortcut, no control character, no function key (arrows are U+F7xx).
            let text = press.characters
            guard !command, !press.modifiers.contains(.control), !text.isEmpty,
                  text.unicodeScalars.allSatisfy({ scalar in
                      !CharacterSet.controlCharacters.contains(scalar) && !(0xF700...0xF8FF).contains(scalar.value)
                  }) else { return .ignored }
            explorer.type(text)
        }
        return .handled
    }

    private static let backspace = KeyEquivalent("\u{7F}")

    /// A tree row dropped on `folder`: moved there. The row's path is untrusted (any app can write the type): the model
    /// moves only a row shown in the tree into the root or a shown folder, never into itself. Files from other apps
    /// (Finder) are never moved: they open as tabs, a folder in the Explorer (`PanelEditorModel.open`), on a row as on
    /// the empty area.
    private func drop(_ providers: [NSItemProvider], onto folder: String) -> Bool {
        guard let provider = providers.first(where: { $0.hasItemConformingToTypeIdentifier(treeRowType.identifier) })
        else { return openDropped(providers) }
        let explorer = explorer
        _ = provider.loadDataRepresentation(forTypeIdentifier: treeRowType.identifier) { data, _ in
            guard let data, let path = String(data: data, encoding: .utf8) else {
                Log.panel.notice("explorer drop refused: unreadable row")
                return
            }
            Task { @MainActor in
                let moved = explorer.drop(path: path, onto: folder)
                Log.panel.notice(
                    "explorer drop \(moved ? "accepted" : "refused", privacy: .public) from=\(path, privacy: .public) to=\(folder, privacy: .public)")
            }
        }
        return true
    }

    /// Files dropped on the tree from another app: opened as the tab row's drops are, at the end.
    private func openDropped(_ providers: [NSItemProvider]) -> Bool {
        let providers = providers.filter { $0.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) }
        guard !providers.isEmpty else { return false }
        let model = model
        Task { @MainActor in
            var urls: [URL] = []
            for provider in providers {
                if let url = await Self.fileURL(provider) { urls.append(url) }
            }
            Log.panel.notice("explorer files dropped count=\(urls.count, privacy: .public)")
            if !urls.isEmpty { model.open(urls) }
        }
        return true
    }

    private static func fileURL(_ provider: NSItemProvider) async -> URL? {
        await withCheckedContinuation { continuation in
            _ = provider.loadObject(ofClass: URL.self) { url, _ in continuation.resume(returning: url) }
        }
    }

    /// The rows, with the new name's field under its folder (first in it) and an error under the field.
    private static func items(_ rows: [FileTree.Row], nameField: ExplorerModel.NameField?, root: String) -> [TreeItem] {
        var items = rows.map(TreeItem.row)
        guard let nameField else { return items }
        switch nameField.target {
        case .rename(let path):
            if let error = nameField.error, let index = rows.firstIndex(where: { $0.path == path }) {
                items.insert(.error(error, depth: rows[index].depth), at: index + 1)
            }
        case .create(let folder, let isDirectory):
            var index = 0
            var depth = 0
            if folder != root, let folderIndex = rows.firstIndex(where: { $0.path == folder }) {
                index = folderIndex + 1
                depth = rows[folderIndex].depth + 1
            }
            items.insert(.newName(depth: depth, isDirectory: isDirectory), at: index)
            if let error = nameField.error { items.insert(.error(error, depth: depth), at: index + 1) }
        }
        return items
    }
}

/// One line of the tree: a row, the new name's field, or the name field's error.
private enum TreeItem: Identifiable {
    case row(FileTree.Row)
    case newName(depth: Int, isDirectory: Bool)
    case error(String, depth: Int)

    /// A row's path (what `scrollTo` gets); the others never clash with a path (they do not start with "/").
    var id: String {
        switch self {
        case .row(let row): row.path
        case .newName: "new name"
        case .error: "name error"
        }
    }
}

/// A row: indent, chevron (folders), icon, `label` (the name, or the rename field), and a spinner while its folder is
/// listed. A cut row is dimmed. A tree row dropped on it moves into its folder (a file's: its parent); files from other
/// apps (Finder) dropped on it open as tabs, as on the empty area (never a move).
private struct TreeRow<Label: View>: View {
    let row: FileTree.Row
    let selected: Bool
    let loading: Bool
    let cut: Bool
    let click: () -> Void
    let doubleClick: () -> Void
    let drop: ([NSItemProvider]) -> Bool
    @ViewBuilder let label: () -> Label
    @State private var targeted = false

    var body: some View {
        HStack(spacing: 4) {
            Group {
                if row.isDirectory {
                    Image(systemName: row.expanded ? "chevron.down" : "chevron.right")
                        .font(.system(size: 9, weight: .semibold))
                        .foregroundStyle(.secondary)
                } else {
                    Color.clear
                }
            }
            .frame(width: 12)
            FileIconView(name: row.name, isDirectory: row.isDirectory, expanded: row.expanded)
            label()
            Spacer(minLength: 0)
            if loading {
                ProgressView().controlSize(.mini)
            }
        }
        .padding(.leading, CGFloat(row.depth) * TreeRowStyle.indent)
        .modifier(TreeRowStyle(selected: selected, targeted: targeted))
        .opacity(cut ? 0.5 : 1)
        // The single click acts at once; the double click only adds to it (never exclusive).
        .onTapGesture(perform: click)
        .simultaneousGesture(TapGesture(count: 2).onEnded(doubleClick))
        .onDrag {
            let provider = NSItemProvider()
            let data = Data(row.path.utf8)
            Log.panel.notice("explorer drag start path=\(row.path, privacy: .public)")
            provider.registerDataRepresentation(forTypeIdentifier: treeRowType.identifier, visibility: .all) { completion in
                completion(data, nil)
                return nil
            }
            return provider
        }
        .onDrop(of: [treeRowType, .fileURL], delegate: RowDrop(targeted: $targeted, drop: drop))
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

/// A drop on a row: a tree row moves into it (only it lights the row up), files from other apps open as tabs
/// (`ExplorerView.drop` forwards them to `PanelEditorModel.open`, as the empty area does).
private struct RowDrop: DropDelegate {
    let targeted: Binding<Bool>
    let drop: ([NSItemProvider]) -> Bool

    func dropEntered(info: DropInfo) {
        targeted.wrappedValue = info.hasItemsConforming(to: [treeRowType])
    }

    func dropExited(info: DropInfo) {
        targeted.wrappedValue = false
    }

    func performDrop(info: DropInfo) -> Bool {
        targeted.wrappedValue = false
        return drop(info.itemProviders(for: [treeRowType, .fileURL]))
    }
}

/// The inline name field, as the tab bar's rename field: focused when it appears; Return commits (a refused name keeps
/// it open with the error under it); Esc (`onExitCommand`, and the panel's key monitor) or the field losing the
/// keyboard cancels. Closed while it has the keyboard (Return, Esc), the tree takes the keyboard back.
private struct TreeNameField: View {
    let text: Binding<String>
    let commit: () -> Void
    let cancel: () -> Void
    let refocusTree: () -> Void
    @FocusState private var focused: Bool

    var body: some View {
        TextField("Name", text: text)
            .textFieldStyle(.plain)
            .font(.callout)
            .padding(.horizontal, 3)
            .background(RoundedRectangle(cornerRadius: 4, style: .continuous).strokeBorder(Color.accentColor))
            .focused($focused)
            .onSubmit(commit)
            .onExitCommand(perform: cancel)
            .onChange(of: focused) { wasFocused, isFocused in
                if wasFocused, !isFocused { cancel() }
            }
            // After the appearance (and the context menu closing), so the focus is not lost to them.
            .task { focused = true }
            .onDisappear { if focused { refocusTree() } }
    }
}

/// A small icon button of the Explorer header.
private struct HeaderButton: View {
    let systemImage: String
    let help: LocalizedStringKey
    let action: () -> Void
    @State private var hovered = false

    var body: some View {
        Button(action: action) {
            Image(systemName: systemImage)
                .font(.system(size: 12))
                .frame(width: 24, height: 22)
                .background {
                    RoundedRectangle(cornerRadius: 5, style: .continuous)
                        .fill(hovered ? Palette.hoverFill : .clear)
                }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(help)
        .accessibilityLabel(Text(help))
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
    }
}

/// A tree entry's colored file-type icon, 16 pt.
struct FileIconView: View {
    let name: String
    let isDirectory: Bool
    let expanded: Bool

    var body: some View {
        let icon = FileIcons.bundled.iconName(for: name, isDirectory: isDirectory, expanded: expanded)
        Image(nsImage: FileIcons.image(named: icon))
            .resizable()
            .frame(width: 16, height: 16)
    }
}

extension FileIcons {
    /// The lookup from the bundled `file-icons/map.json`; files and folders get the plain icons if it fails to load.
    static let bundled: FileIcons = {
        let fallback = Data((#"{"fileNames":{},"fileExtensions":{},"file":"file","folder":"folder","#
            + #""folderExpanded":"folder-open"}"#).utf8)
        guard let url = iconsFolder?.appendingPathComponent("map.json"), let data = try? Data(contentsOf: url),
              let icons = try? FileIcons(mapJSON: data)
        else {
            Log.panel.error("file icons: map.json missing or invalid")
            return try! FileIcons(mapJSON: fallback)
        }
        return icons
    }()

    private static let iconsFolder = Bundle.main.url(forResource: "file-icons", withExtension: nil)

    /// One decoded image per icon name, never per row.
    @MainActor private static var images: [String: NSImage] = [:]

    /// The bundled icon `name`, 16 pt: its SVG, else its PNGs (16 and 32 px), else an empty image. Cached per name.
    @MainActor static func image(named name: String) -> NSImage {
        if let cached = images[name] { return cached }
        let image = load(name) ?? NSImage(size: NSSize(width: 16, height: 16))
        images[name] = image
        return image
    }

    @MainActor private static func load(_ name: String) -> NSImage? {
        guard let folder = iconsFolder else { return nil }
        let size = NSSize(width: 16, height: 16)
        if let svg = NSImage(contentsOf: folder.appendingPathComponent("svg/\(name).svg")), svg.isValid,
           !svg.representations.isEmpty {
            svg.size = size
            return svg
        }
        let png = NSImage(size: size)
        for file in ["\(name).png", "\(name)@2x.png"] {
            if let rep = NSImageRep(contentsOf: folder.appendingPathComponent("png/\(file)")) {
                rep.size = size
                png.addRepresentation(rep)
            }
        }
        guard !png.representations.isEmpty else {
            Log.panel.error("file icons: no image for \(name, privacy: .public)")
            return nil
        }
        return png
    }
}
