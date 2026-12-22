// The panel's tab bar: one capsule per tab (title, close button or pin mark, right-click menu), Update (while one
// waits), New Tab, Minimize (hides the panel) and Pin.
import SwiftUI

/// The tabs in order, scrolling sideways when they do not fit; the active one stays in view. A click selects a tab at
/// once (the editor area switches to its placeholder in the same frame). A double-click on the empty space past the
/// last tab calls `onResetSize`. Each tab's frame (and the scroll view's) goes to the model, so `EditorPanel` can tell
/// a drag on a tab (reorder) from one on the row (move the panel).
struct TabBarView: View {
    let model: PanelEditorModel
    let updater: Updater
    let onResetSize: () -> Void
    /// Hides the panel (its tabs stay as they are).
    let onMinimize: () -> Void
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage(Preferences.panelPinnedKey) private var pinned = false
    /// The scroll view's width: the tabs' row is at least as wide, so the scroll view's empty space belongs to it.
    @State private var viewportWidth: CGFloat = 0
    /// The active tab's capsule slides from the previous tab to the new one.
    @Namespace private var activeCapsule

    var body: some View {
        HStack(spacing: 4) {
            // The sidebar toggle, at the row's left edge, set apart from the tabs by a hairline.
            ToolbarToggle(systemImage: "sidebar.left", help: "Toggle Sidebar (⇧⌘E)", isOn: model.explorer.visible,
                          shortcut: nil) {
                model.explorer.toggleSidebar()
            }
            Rectangle()
                .fill(Palette.surfaceBorder)
                .frame(width: 1, height: 16)
                .padding(.horizontal, 2)
            ScrollViewReader { proxy in
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 2) {
                        ForEach(model.store.tabs) { document in
                            let id = document.id
                            TabItem(title: document.title, isActive: id == model.store.activeId,
                                    notSaved: model.store.unsaved.contains(id),
                                    missing: document.state == .missing
                                        || document.state == .unavailable(.missing),
                                    pinned: document.pinned,
                                    preview: document.preview,
                                    renaming: id == model.renamingId,
                                    renameText: document.kind == .scratch
                                        ? document.customTitle ?? document.title : document.title,
                                    select: { model.select(id) },
                                    makePermanent: { model.store.makePermanent(id) },
                                    close: { model.close(id) },
                                    commitRename: { model.commitRename(id, $0) },
                                    cancelRename: { model.cancelRename() },
                                    capsuleNamespace: activeCapsule)
                                .contextMenu { TabMenu(model: model, document: document) }
                                .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: {
                                    model.tabFrames[id] = $0
                                }
                                .onDisappear { model.tabFrames[id] = nil }
                                .id(id)
                        }
                    }
                    // Only the capsule moves: the editor below switches at once.
                    .animation(reduceMotion ? nil : Motion.standard, value: model.store.activeId)
                    // Each tab at its own width (as the scroll view proposes), then the row padded to the viewport.
                    .fixedSize(horizontal: true, vertical: false)
                    .frame(minWidth: viewportWidth, alignment: .leading)
                    // The scroll view takes the clicks on its empty space, so a target behind it would never get them.
                    .background { ResetSizeTarget(action: onResetSize) }
                }
                .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { viewportWidth = $0 }
                .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: { model.tabViewport = $0 }
                // Files from another app dragged over the row (`EditorPanel`): a line shows where their tabs open.
                .overlay(alignment: .leading) {
                    if let drop = model.tabDrop {
                        Capsule()
                            .fill(Color.accentColor)
                            .frame(width: 2, height: 20)
                            .offset(x: drop.x - model.tabViewport.minX - 1)
                            .allowsHitTesting(false)
                    }
                }
                .onChange(of: model.store.activeId) { _, id in
                    guard let id else { return }
                    withAnimation(reduceMotion ? nil : Motion.standard) { proxy.scrollTo(id) }
                }
            }
            // While an update waits: the same `availableUpdateVersion` as the menu bar badge, so both show together.
            if let version = updater.availableUpdateVersion {
                Button(action: updater.checkForUpdates) {
                    Label("Update", systemImage: "arrow.down")
                        .font(.callout.weight(.medium))
                }
                .buttonStyle(RaisedButtonStyle(height: 24, horizontalPadding: 10, tint: Color(nsColor: .systemGreen)))
                .fixedSize()
                .help("Install FlyPad \(version)")
            }
            ToolbarToggle(systemImage: "plus", help: "New Tab (⌘T)", isOn: false, shortcut: nil) { model.newTab() }
            ToolbarToggle(systemImage: "minus", help: "Minimize Panel", isOn: false, shortcut: nil) { onMinimize() }
            ToolbarToggle(systemImage: pinned ? "pin.fill" : "pin",
                          help: "Keep the panel open when you click elsewhere", isOn: pinned, shortcut: nil) {
                pinned.toggle()
            }
        }
    }
}

/// Empty tab-row space: a double-click on it resets the panel size. Put it behind the tabs (`background`), so a click
/// on a tab or a button never reaches it; there is no single-click action to wait for.
struct ResetSizeTarget: View {
    let action: () -> Void

    var body: some View {
        Color.clear
            .contentShape(Rectangle())
            .onTapGesture(count: 2, perform: action)
    }
}

/// The right-click menu of a tab; items that do not apply are left out.
/// A tab's actions: its right-click menu, and the toolbar's "⋯" menu for the active tab.
struct TabMenu: View {
    let model: PanelEditorModel
    let document: Document

    var body: some View {
        let id = document.id
        let isFile = document.kind == .file
        let fileOK = isFile && document.state == .ok
        let isScratch = document.kind == .scratch
        let hasEditor = model.store.editorKind(document) != nil
        if isScratch || fileOK {
            Button("Rename…") { model.beginRename(id) }
            Divider()
        }
        if isScratch {
            Button("Save…") { model.saveAs(id) }
        }
        if hasEditor {
            Button("Save As…") { model.saveAs(id) }
            Divider()
        }
        Button(document.pinned ? "Unpin Tab" : "Pin Tab") { model.setPinned(id, !document.pinned) }
        if isFile {
            Divider()
            Button("Copy Path") { model.copyPath(id) }
            Button("Copy Relative Path") { model.copyRelativePath(id) }
            if fileOK {
                Button("Reveal in Finder") { model.revealInFinder(id) }
            }
        }
        Divider()
        Button("Close") { model.close(id) }
            .disabled(document.pinned)
        Button("Close Others") { model.closeOthers(id) }
            .disabled(!model.canCloseOthers(id))
    }
}

/// One tab: its title (a text field while it is renamed) and, on hover or when active, a close button; a pinned tab
/// shows a pin mark instead, and has no close button. A tab with unsaved changes shows an orange dot in that place.
private struct TabItem: View {
    let title: String
    let isActive: Bool
    /// The last write failed: the text is only in memory.
    let notSaved: Bool
    /// The file was deleted or moved away: the text, if it was loaded, is kept but never written.
    let missing: Bool
    let pinned: Bool
    /// A preview tab (an Explorer single click): its title is italic until it becomes permanent.
    let preview: Bool
    /// Rename…: the title is a text field, prefilled with `renameText`.
    let renaming: Bool
    let renameText: String
    let select: () -> Void
    /// A double click on the title (added to the click's select): a preview tab becomes permanent.
    let makePermanent: () -> Void
    let close: () -> Void
    let commitRename: (String) -> Void
    let cancelRename: () -> Void
    /// Shared by the tabs: one active capsule that slides between them.
    let capsuleNamespace: Namespace.ID
    @State private var hovered = false

    var body: some View {
        HStack(spacing: 2) {
            if renaming {
                RenameField(initial: renameText, commit: commitRename, cancel: cancelRename)
            } else {
                titleButton
            }
            if pinned && notSaved && !missing {
                notSavedDot
                    .frame(width: 16, height: 16)
                    .help("Unsaved changes")
                    .padding(.trailing, 4)
            } else if pinned {
                Image(systemName: "pin.fill")
                    .font(.system(size: 9, weight: .bold))
                    .foregroundStyle(.secondary)
                    .frame(width: 16, height: 16)
                    .help("Pinned Tab")
                    .accessibilityLabel(Text("Pinned"))
                    .padding(.trailing, 4)
            } else {
                closeButton
            }
        }
        .background {
            if isActive {
                Capsule()
                    .fill(Palette.selectedFill)
                    .matchedGeometryEffect(id: "activeTab", in: capsuleNamespace)
            } else {
                Capsule()
                    .fill(hovered ? Palette.hoverFill : .clear)
            }
        }
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
    }

    private var titleButton: some View {
        Button(action: select) {
            Text(title)
                .font(.callout)
                .italic(preview)
                .strikethrough(missing)
                .lineLimit(1)
                .truncationMode(.tail)
                .foregroundStyle(isActive ? Color.primary : Color.secondary)
                .frame(maxWidth: 160, alignment: .leading)
                .padding(.leading, 10)
                .frame(height: 24)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        // Never exclusive with the click: the tab is selected at once, the double click only adds to it.
        .simultaneousGesture(TapGesture(count: 2).onEnded(makePermanent))
        .accessibilityAddTraits(isActive ? .isSelected : [])
        .accessibilityValue(missing ? Text("Missing") : notSaved ? Text("Unsaved changes") : Text(""))
    }

    /// A tab with unsaved changes, as VS Code marks them: an orange dot in the close button's place.
    private var notSavedDot: some View {
        Circle()
            .fill(.orange)
            .frame(width: 8, height: 8)
    }

    /// The close button; on a tab with unsaved changes it shows the dot until the pointer is over the tab.
    private var closeButton: some View {
        let showDot = notSaved && !missing && !hovered
        return Button(action: close) {
            Group {
                if showDot {
                    notSavedDot
                } else {
                    Image(systemName: "xmark")
                        .font(.system(size: 9, weight: .bold))
                }
            }
            .frame(width: 16, height: 16)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .foregroundStyle(.secondary)
        .opacity(hovered || isActive || showDot ? 1 : 0)
        .help(showDot ? "Unsaved changes" : "Close Tab (⌘W)")
        .accessibilityLabel(Text("Close \(title)"))
        .padding(.trailing, 4)
    }
}

/// The tab title's text field during Rename…: focused with its text selected when it appears. Return commits; Esc
/// (`onExitCommand`, and the panel model's key monitor) or the field losing the keyboard cancels.
private struct RenameField: View {
    let commit: (String) -> Void
    let cancel: () -> Void
    @State private var text: String
    @FocusState private var focused: Bool

    init(initial: String, commit: @escaping (String) -> Void, cancel: @escaping () -> Void) {
        self.commit = commit
        self.cancel = cancel
        _text = State(initialValue: initial)
    }

    var body: some View {
        TextField("Name", text: $text)
            .textFieldStyle(.plain)
            .font(.callout)
            .frame(width: 160)
            .focused($focused)
            .onSubmit { commit(text) }
            .onExitCommand(perform: cancel)
            .onChange(of: focused) { wasFocused, isFocused in
                if wasFocused, !isFocused { cancel() }
            }
            // After the appearance (and the context menu closing), so the focus is not lost to them.
            .task { focused = true }
            .padding(.leading, 10)
            .frame(height: 24)
    }
}
