// The panel's tab bar: one capsule per tab (title, close button) and a New Tab button.
import SwiftUI

/// The tabs in order, scrolling sideways when they do not fit; the active one stays in view. A click selects a tab at
/// once (the editor area switches to its placeholder in the same frame). A double-click on the empty space past the
/// last tab calls `onResetSize`.
struct TabBarView: View {
    let model: PanelEditorModel
    let onResetSize: () -> Void
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    /// The scroll view's width: the tabs' row is at least as wide, so the scroll view's empty space belongs to it.
    @State private var viewportWidth: CGFloat = 0

    var body: some View {
        HStack(spacing: 4) {
            ScrollViewReader { proxy in
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 2) {
                        ForEach(model.store.tabs) { document in
                            TabItem(title: document.title, isActive: document.id == model.store.activeId,
                                    notSaved: model.store.unsaved.contains(document.id),
                                    missing: document.state == .missing,
                                    select: { model.select(document.id) },
                                    close: { model.close(document.id) })
                                .id(document.id)
                        }
                    }
                    // Each tab at its own width (as the scroll view proposes), then the row padded to the viewport.
                    .fixedSize(horizontal: true, vertical: false)
                    .frame(minWidth: viewportWidth, alignment: .leading)
                    // The scroll view takes the clicks on its empty space, so a target behind it would never get them.
                    .background { ResetSizeTarget(action: onResetSize) }
                }
                .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { viewportWidth = $0 }
                .onChange(of: model.store.activeId) { _, id in
                    guard let id else { return }
                    withAnimation(reduceMotion ? nil : Motion.standard) { proxy.scrollTo(id) }
                }
            }
            ToolbarToggle(systemImage: "plus", help: "New Tab (⌘T)", isOn: false, shortcut: nil) { model.newTab() }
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

/// One tab: its title and, on hover or when active, a close button.
private struct TabItem: View {
    let title: String
    let isActive: Bool
    /// The last write failed: the text is only in memory.
    let notSaved: Bool
    /// The file was deleted or moved away: the text is kept but never written.
    let missing: Bool
    let select: () -> Void
    let close: () -> Void
    @State private var hovered = false

    var body: some View {
        HStack(spacing: 2) {
            Button(action: select) {
                HStack(spacing: 4) {
                    Text(title)
                        .font(.callout)
                        .lineLimit(1)
                        .truncationMode(.tail)
                        .foregroundStyle(isActive ? Color.primary : Color.secondary)
                        .frame(maxWidth: 160, alignment: .leading)
                    if missing {
                        Text("Missing")
                            .font(.caption)
                            .foregroundStyle(.orange)
                            .fixedSize()
                    } else if notSaved {
                        Text("Not saved")
                            .font(.caption)
                            .foregroundStyle(.orange)
                            .fixedSize()
                    }
                }
                .padding(.leading, 10)
                .frame(height: 24)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityAddTraits(isActive ? .isSelected : [])
            Button(action: close) {
                Image(systemName: "xmark")
                    .font(.system(size: 9, weight: .bold))
                    .frame(width: 16, height: 16)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .foregroundStyle(.secondary)
            .opacity(hovered || isActive ? 1 : 0)
            .help("Close Tab (⌘W)")
            .accessibilityLabel(Text("Close \(title)"))
            .padding(.trailing, 4)
        }
        .background {
            Capsule()
                .fill(isActive ? Palette.selectedFill : hovered ? Palette.hoverFill : .clear)
        }
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
    }
}
