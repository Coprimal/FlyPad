// The panel's content: a toolbar (mode, Wrap, Pin) over the editor, and the model behind them.
import AppKit
import os
import SwiftUI

/// The editor's state on the Swift side: one in-memory untitled Markdown tab (tabs and persistence come in Phase 4),
/// and the host's lifecycle around panel shows and hides. A show sets the tab pending at once (the placeholder card
/// shows), creates the web view if it was released, and the tab is ready on the bridge's `ready` or when `activate`
/// finds its editor live. A hide arms the host's idle release.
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

    let tabId = UUID().uuidString
    private(set) var mode: EditorMode = .wysiwyg
    private(set) var wrap = true
    /// The editor shows its content; the placeholder card shows until then.
    private(set) var isContentReady = false
    /// Between `panelWillShow` and `panelDidHide`: the placeholder card (and its 150 ms spinner delay) starts at a
    /// show, never while the panel is hidden.
    private(set) var isPanelShown = false

    @ObservationIgnored let host = EditorHost()
    @ObservationIgnored var onEscape: (() -> Void)?
    /// Swift's copy of the tab's text and the last rev seen or set (`changed` with a greater rev only).
    @ObservationIgnored private var text = ""
    @ObservationIgnored private var rev = 0
    /// A show is waiting for its tab's editor.
    @ObservationIgnored private var readyPending = false
    @ObservationIgnored private var focusOnReady = false
    @ObservationIgnored private var shownAt: ContinuousClock.Instant?
    @ObservationIgnored private var readyWaiters: [UUID: CheckedContinuation<Void, Never>] = [:]

    init() {
        host.onPageLoaded = { [weak self] _ in self?.openTab() }
        host.onPageReset = { [weak self] in self?.isContentReady = false }
        host.onReady = { [weak self] tabId, milliseconds in self?.tabReady(tabId, milliseconds: milliseconds) }
        host.onChanged = { [weak self] edit in self?.apply(edit) }
        host.onEscape = { [weak self] in self?.onEscape?() }
        host.onToggleWrap = { [weak self] in self?.toggleWrap() ?? false }
    }

    /// Before the panel orders in. `focus`: give the editor the keyboard once it is ready.
    func panelWillShow(focus: Bool) {
        shownAt = .now
        isPanelShown = true
        readyPending = true
        focusOnReady = focus
        host.cancelIdleRelease()
        if host.webView == nil {
            isContentReady = false
            host.createWebView()
        } else if host.isPageLoaded {
            Task { await activateOrOpen() }
        }
        // Else the page is loading: `onPageLoaded` opens the tab.
    }

    func panelDidHide() {
        isPanelShown = false
        focusOnReady = false
        host.scheduleIdleRelease(after: Self.idleReleaseDelay)
    }

    func setMode(_ mode: EditorMode) {
        guard mode != self.mode else { return }
        self.mode = mode
        Task { _ = await host.setMode(tabId, mode) }
    }

    /// Wrap applies to Source mode only (WYSIWYG code blocks have their own toggle). True when it toggled.
    @discardableResult
    func toggleWrap() -> Bool {
        guard mode == .source else { return false }
        wrap.toggle()
        let wrap = wrap
        Task { await host.setWrap(wrap) }
        return true
    }

    /// Returns once the tab a show is waiting for is ready, or at once when none is; returns when cancelled.
    func waitUntilReady() async {
        guard readyPending else { return }
        let id = UUID()
        await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                if Task.isCancelled || !readyPending {
                    continuation.resume()
                } else {
                    readyWaiters[id] = continuation
                }
            }
        } onCancel: {
            Task { @MainActor [weak self] in self?.readyWaiters.removeValue(forKey: id)?.resume() }
        }
    }

    // MARK: Host events

    private func activateOrOpen() async {
        if await host.activate(tabId) {
            Log.tabs.notice("tab ready tabId=\(self.tabId, privacy: .public) live")
            markReady()
        } else {
            isContentReady = false
            openTab()
        }
    }

    private func openTab() {
        let options = EditorTabOptions(text: text, kind: .markdown, filename: "Untitled.md", mode: mode, wrap: wrap,
                                       rev: rev)
        Task { try? await host.open(tabId, options) }
    }

    private func tabReady(_ tabId: String, milliseconds: Int) {
        guard tabId == self.tabId else { return }
        let sinceShow = shownAt.map { Int(($0.duration(to: .now) / .milliseconds(1)).rounded()) } ?? -1
        Log.tabs.notice(
            "tab ready tabId=\(tabId, privacy: .public) ms=\(milliseconds, privacy: .public) sinceShow=\(sinceShow, privacy: .public)")
        markReady()
    }

    private func markReady() {
        isContentReady = true
        readyPending = false
        let waiters = readyWaiters.values
        readyWaiters = [:]
        for waiter in waiters { waiter.resume() }
        if focusOnReady {
            focusOnReady = false
            Task { await host.focus() }
        }
    }

    private func apply(_ edit: EditorEdit) {
        guard edit.tabId == tabId, edit.rev > rev else { return }
        text = edit.text
        rev = edit.rev
    }
}

/// The toolbar (WYSIWYG/Source, Wrap, Pin) over the editor. Inside the safe area, below the panel's top strip, whose
/// double-click resets the size. Until the tab is ready a placeholder card covers the (transparent) web view.
struct PanelRootView: View {
    let model: PanelEditorModel
    @AppStorage(Preferences.panelPinnedKey) private var pinned = false

    var body: some View {
        VStack(spacing: 0) {
            toolbar
                .padding(.horizontal, 10)
                .padding(.bottom, 6)
            ZStack {
                EditorContainer(host: model.host)
                    .opacity(model.isContentReady ? 1 : 0)
                if model.isPanelShown && !model.isContentReady {
                    PlaceholderCard()
                        .padding(12)
                }
            }
        }
    }

    private var toolbar: some View {
        HStack(spacing: 6) {
            CapsuleTabs(selection: Binding(get: { model.mode }, set: { model.setMode($0) }),
                        tabs: [EditorMode.wysiwyg, .source],
                        title: { Text($0 == .wysiwyg ? "WYSIWYG" : "Source") }, compact: true)
            Spacer(minLength: 0)
            ToolbarToggle(systemImage: "arrow.turn.down.left", help: "Wrap (⌥Z)", isOn: model.wrap,
                          shortcut: KeyboardShortcut("z", modifiers: .option)) {
                model.toggleWrap()
            }
            .disabled(model.mode == .wysiwyg)
            ToolbarToggle(systemImage: pinned ? "pin.fill" : "pin", help: "Pin", isOn: pinned, shortcut: nil) {
                pinned.toggle()
            }
        }
    }
}

/// Shows the host's container view; the host adds and removes the web view inside it.
private struct EditorContainer: NSViewRepresentable {
    let host: EditorHost

    func makeNSView(context: Context) -> NSView { host.container }

    func updateNSView(_ nsView: NSView, context: Context) {}
}

/// A cheap card in the editor's place until its content is ready; the spinner fades in only after 150 ms, so fast
/// loads never flash it.
private struct PlaceholderCard: View {
    @State private var showsSpinner = false

    var body: some View {
        Color.clear
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .modifier(GlassCard())
            .overlay {
                ProgressView()
                    .controlSize(.small)
                    .opacity(showsSpinner ? 1 : 0)
            }
            .task {
                try? await Task.sleep(for: .milliseconds(150))
                guard !Task.isCancelled else { return }
                withAnimation(Motion.standard) { showsSpinner = true }
            }
    }
}

/// An icon button that shows an on state, for the panel toolbar.
private struct ToolbarToggle: View {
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
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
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
