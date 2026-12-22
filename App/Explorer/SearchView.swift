// The sidebar's Search view: the query with Match Case / Whole Word / Use Regular Expression, the files to include and
// exclude, the ignore toggle, the summary, and the results (file headers and matches). It draws `SearchModel` and calls
// its actions.
import AppKit
import os
import SwiftUI

/// A single click on a match opens it as the preview tab at once (the results take the keyboard); a double click adds
/// "make permanent" with the keyboard in the editor. A click on a file's header collapses or expands it. Results keys
/// while they have the keyboard: ↑↓ move, Return opens a permanent tab (a header: collapses or expands). File text
/// in the rows is plain text, never markup.
struct SearchView: View {
    let model: PanelEditorModel
    @FocusState private var queryFocused: Bool
    @FocusState private var resultsFocused: Bool

    private var search: SearchModel { model.explorer.search }

    var body: some View {
        Group {
            if model.explorer.root == nil {
                emptyState
            } else {
                VStack(spacing: 0) {
                    fields
                    status
                    results
                }
                // Runs when the Search view shows (again) and when the folder changes under it; the only trigger.
                .onChange(of: model.explorer.root, initial: true) { search.refresh() }
                .onChange(of: queryFocused) { _, focused in search.queryHasFocus = focused }
                .onDisappear { search.queryHasFocus = false }
            }
        }
        // ⇧⌘F, also when it asked before this view existed (the sidebar hidden, or on the Explorer): after the
        // appearance, so the focus is not lost to it.
        .task(id: search.queryFocusRequested) {
            guard search.queryFocusRequested else { return }
            search.queryFocusRequested = false
            if model.explorer.root != nil { focusQuery() }
        }
    }

    // MARK: Fields

    private var fields: some View {
        @Bindable var search = search
        return VStack(spacing: 4) {
            HStack(spacing: 2) {
                TextField("Search", text: $search.query)
                    .textFieldStyle(.plain)
                    .font(.callout)
                    .focused($queryFocused)
                    .onSubmit { search.refresh() }
                OptionToggle(help: "Match Case", isOn: $search.matchCase) { Text("Aa") }
                OptionToggle(help: "Match Whole Word", isOn: $search.wholeWord) { Text("ab").underline() }
                OptionToggle(help: "Use Regular Expression", isOn: $search.regex) { Text(".*") }
            }
            .modifier(FieldStyle())
            TextField("files to include", text: $search.include)
                .textFieldStyle(.plain)
                .font(.callout)
                .modifier(FieldStyle())
            HStack(spacing: 2) {
                TextField("files to exclude", text: $search.exclude)
                    .textFieldStyle(.plain)
                    .font(.callout)
                OptionToggle(help: "Use Exclude Settings and Ignore Files", isOn: $search.useIgnore) {
                    Image(systemName: "eye.slash")
                }
            }
            .modifier(FieldStyle())
        }
        .padding(6)
    }

    /// The summary, the "results limited" note and the error (invalid regex, or a timeout that stopped the run).
    @ViewBuilder
    private var status: some View {
        let lines = statusLines
        if !lines.isEmpty || search.running {
            HStack(alignment: .top, spacing: 4) {
                VStack(alignment: .leading, spacing: 2) {
                    ForEach(lines.indices, id: \.self) { index in
                        Text(lines[index].text)
                            .foregroundStyle(lines[index].isError ? Color.red : Color.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
                Spacer(minLength: 0)
                if search.running { ProgressView().controlSize(.mini) }
            }
            .font(.caption)
            .padding(.horizontal, 10)
            .padding(.bottom, 4)
        }
    }

    private var statusLines: [(text: String, isError: Bool)] {
        guard !search.query.isEmpty else { return [] }
        var lines: [(String, Bool)] = []
        let files = search.results.count
        let matches = search.matchCount
        if matches > 0 {
            let noun = matches == 1 ? "result" : "results"
            lines.append(("\(matches) \(noun) in \(files) \(files == 1 ? "file" : "files")", false))
        } else if search.finished, search.error == nil {
            lines.append(("No results found.", false))
        }
        if search.limited {
            lines.append(("Results limited to the first \(TextSearch.Options().maxMatches.formatted()) matches.", false))
        }
        if let error = search.error { lines.append((error, true)) }
        return lines
    }

    // MARK: Results

    private var results: some View {
        let rows = search.rows
        return ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(spacing: TreeRowStyle.spacing) {
                    ForEach(rows) { row in
                        rowView(row)
                            .id(row.id)
                    }
                }
                .padding(6)
            }
            .onChange(of: search.selection) { _, selection in
                if let selection { proxy.scrollTo(selection) }
            }
        }
        .focusable()
        .focused($resultsFocused)
        .focusEffectDisabled()
        .onKeyPress(phases: .down, action: keyPress)
    }

    @ViewBuilder
    private func rowView(_ row: SearchModel.Row) -> some View {
        let selected = search.selection == row.id
        switch row {
        case .file(let file):
            FileHeaderRow(file: file, collapsed: search.collapsed.contains(file.path), selected: selected)
                .onTapGesture { click(row) }
        case .match(let file, let index):
            Text(Self.preview(file.matches[index]))
                .font(.callout)
                .lineLimit(1)
                .truncationMode(.tail)
                .padding(.leading, 28)
                .modifier(TreeRowStyle(selected: selected))
                .help("\(file.relativePath):\(file.matches[index].line)")
                // The single click acts at once; the double click only adds to it (never exclusive).
                .onTapGesture { click(row) }
                .simultaneousGesture(TapGesture(count: 2).onEnded { search.doubleClick(row) })
                .accessibilityAddTraits(selected ? .isSelected : [])
        }
    }

    private var emptyState: some View {
        VStack(spacing: 10) {
            Text("Open a folder to search in its files.")
                .font(.callout)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
            Button("Open Folder") { model.chooseFolder() }
                .buttonStyle(RaisedButtonStyle(height: 26, horizontalPadding: 12))
        }
        .padding(16)
        .frame(maxWidth: .infinity)
    }

    // MARK: Clicks, keys and focus

    /// Acts at once (a match's preview tab opens in this frame), then the results take the keyboard from the editor.
    private func click(_ row: SearchModel.Row) {
        search.click(row)
        focusResults()
    }

    private func keyPress(_ press: KeyPress) -> KeyPress.Result {
        guard press.modifiers.isDisjoint(with: [.command, .option, .control, .shift]) else { return .ignored }
        switch press.key {
        case .upArrow: search.moveSelection(-1)
        case .downArrow: search.moveSelection(1)
        case .return: search.openSelection()
        default: return .ignored
        }
        return .handled
    }

    /// The hosting view takes the first responder (from the web view), then the results take SwiftUI's focus.
    private func focusResults() {
        takeKeyboard()
        resultsFocused = true
    }

    /// The query field takes the keyboard with its whole text selected (also when it already had it), after this
    /// update, so a field just inserted is in the window. Through AppKit, straight to the field (which selects its
    /// text as it becomes first responder), not `@FocusState`: in QA, ⇧⌘F from the editor left the field without
    /// the keyboard.
    private func focusQuery() {
        guard let window = model.host.container.window else { return }
        DispatchQueue.main.async {
            let field = window.contentView.flatMap(Self.queryField)
            window.makeKey()
            var focused = false
            if let editor = field?.currentEditor() {
                editor.selectAll(nil)
                focused = true
            } else if let field {
                focused = window.makeFirstResponder(field)
            }
            Log.panel.notice("search focus query field=\(field != nil, privacy: .public) ok=\(focused, privacy: .public)")
        }
    }

    /// The query's `NSTextField` under `view` (found by its placeholder, the only "Search" field).
    private static func queryField(in view: NSView) -> NSTextField? {
        if let field = view as? NSTextField, field.isEditable,
           (field.placeholderString ?? field.placeholderAttributedString?.string) == "Search" { return field }
        for subview in view.subviews {
            if let field = queryField(in: subview) { return field }
        }
        return nil
    }

    private func takeKeyboard() {
        guard let window = model.host.container.window else { return }
        window.makeKey()
        if let responder = window.firstResponder as? NSView, responder.isDescendant(of: model.host.container) {
            window.makeFirstResponder(window.contentView)
        }
    }

    // MARK: Preview text

    /// The match's preview as plain text with the match highlighted: control characters (a stray "\r", tabs) become
    /// spaces one for one, so the highlight's UTF-16 range still fits; leading spaces are dropped and a long start is
    /// cut to "…" (at a word's start when one is in reach, never inside a surrogate pair) so the match shows in a
    /// narrow sidebar.
    static func preview(_ match: TextSearch.LineMatch) -> AttributedString {
        let scalars = match.preview.unicodeScalars.map { $0.properties.generalCategory == .control ? " " : $0 }
        let text = String(String.UnicodeScalarView(scalars)) as NSString
        let from = min(max(match.highlight.lowerBound, 0), text.length)
        let to = min(max(match.highlight.upperBound, from), text.length)
        var start = 0
        while start < from, text.character(at: start) == 0x20 { start += 1 }
        var lead = ""
        if from - start > maxLead {
            start = from - maxLead
            if let space = (start..<from).first(where: { text.character(at: $0) == 0x20 }) {
                start = space + 1
            } else if UTF16.isTrailSurrogate(text.character(at: start)) {
                start += 1
            }
            lead = "…"
        }
        var result = AttributedString(lead + text.substring(with: NSRange(location: start, length: from - start)))
        var hit = AttributedString(text.substring(with: NSRange(location: from, length: to - from)))
        hit.backgroundColor = highlight
        result += hit
        result += AttributedString(text.substring(from: to))
        return result
    }

    /// At most this many UTF-16 units of the line show before the match.
    private static let maxLead = 8
    /// The editor's find-match yellow.
    private static let highlight = Color(red: 1, green: 200 / 255, blue: 0).opacity(0.4)
}

/// A file's header: chevron, icon, name with its folder, and its match count. A click collapses or expands it.
private struct FileHeaderRow: View {
    let file: TextSearch.FileResult
    let collapsed: Bool
    let selected: Bool

    var body: some View {
        let name = (file.relativePath as NSString).lastPathComponent
        let folder = (file.relativePath as NSString).deletingLastPathComponent
        HStack(spacing: 4) {
            Image(systemName: collapsed ? "chevron.right" : "chevron.down")
                .font(.system(size: 9, weight: .semibold))
                .foregroundStyle(.secondary)
                .frame(width: 12)
            FileIconView(name: name, isDirectory: false, expanded: false)
            Text(name)
                .font(.callout)
                .lineLimit(1)
            if !folder.isEmpty {
                Text(folder)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .truncationMode(.head)
            }
            Spacer(minLength: 4)
            Text("\(file.matches.count)")
                .font(.caption2.monospacedDigit())
                .padding(.horizontal, 5)
                .background(Capsule().fill(Palette.selectedFill))
        }
        .modifier(TreeRowStyle(selected: selected))
        .help(file.relativePath)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

/// A search option's small toggle button (inside a field), filled while on.
private struct OptionToggle<Label: View>: View {
    let help: LocalizedStringKey
    @Binding var isOn: Bool
    @ViewBuilder let label: () -> Label
    @State private var hovered = false

    var body: some View {
        Button {
            isOn.toggle()
        } label: {
            label()
                .font(.system(size: 11, weight: .medium))
                .foregroundStyle(isOn ? Color.primary : Color.secondary)
                .frame(width: 20, height: 18)
                .background {
                    RoundedRectangle(cornerRadius: 4, style: .continuous)
                        .fill(isOn ? Palette.selectedFill : hovered ? Palette.hoverFill : .clear)
                }
                .overlay {
                    RoundedRectangle(cornerRadius: 4, style: .continuous)
                        .strokeBorder(isOn ? Color.accentColor : .clear, lineWidth: 1)
                }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(help)
        .accessibilityLabel(Text(help))
        .accessibilityAddTraits(isOn ? .isSelected : [])
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
    }
}

/// A search field's rounded box.
private struct FieldStyle: ViewModifier {
    func body(content: Content) -> some View {
        content
            .padding(.leading, 6)
            .padding(.trailing, 2)
            .frame(minHeight: 24)
            .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Palette.hoverFill))
    }
}
