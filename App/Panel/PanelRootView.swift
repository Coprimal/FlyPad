// The panel's content: the tab bar and a toolbar (mode, Wrap, Pin) over the editor, and the model behind them.
import AppKit
import KeyboardShortcuts
import os
import SwiftUI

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
    /// Wrap for all tabs: the "Wrap long lines" setting (`Preferences.wordWrap`), which the toolbar toggle also writes.
    private(set) var wrap = Preferences.wordWrap
    /// The active tab's editor shows its content; the placeholder card shows until then.
    private(set) var isContentReady = false
    /// Between `panelWillShow` and `panelDidHide`: the placeholder card (and its 150 ms spinner delay) starts at a
    /// show, never while the panel is hidden.
    private(set) var isPanelShown = false

    @ObservationIgnored let host = EditorHost()
    @ObservationIgnored var onEscape: (() -> Void)?
    /// The tab a show or a switch waits for.
    @ObservationIgnored private var pendingTab: UUID?
    @ObservationIgnored private var focusOnReady = false
    @ObservationIgnored private var shownAt: ContinuousClock.Instant?
    /// The click (or show) that started the wait, and when its placeholder card appeared: the `tab ready` timings.
    @ObservationIgnored private var switchStartedAt: ContinuousClock.Instant?
    @ObservationIgnored private var placeholderShownAt: ContinuousClock.Instant?
    @ObservationIgnored private var readyWaiters: [UUID: CheckedContinuation<Void, Never>] = [:]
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
        isPanelShown = false
        focusOnReady = false
        removeKeyMonitor()
        host.scheduleIdleRelease(after: Self.idleReleaseDelay)
    }

    // MARK: Tabs

    func newTab() {
        store.newTab()
        activeTabChanged()
    }

    func select(_ id: UUID) {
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

    /// Dropped files (and Debug's `open`), in order: each gets its tab (or its open tab), the last one is shown. The
    /// tab and its placeholder show at once; the file is read off the main thread.
    func open(_ urls: [URL]) {
        let previous = store.activeId
        for url in urls { store.open(url) }
        if store.activeId != previous { activeTabChanged() }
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

    /// Removes the tab at once, then takes its unsent edit (`flush`), so it is written before the store trashes or
    /// deletes an untitled tab's file, and closes its editor. The Settings tab has no editor: it is just removed.
    func close(_ id: UUID) {
        let previous = store.activeId
        let isSettings = store.document(id)?.kind == .settings
        store.close(id)
        if isSettings {
            store.finishClose(id)
        } else {
            let tabId = id.uuidString
            enqueue { [self] in
                for edit in await host.flush(tabId) { store.apply(edit) }
                store.finishClose(id)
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
    private func activeTabChanged() {
        focusOnReady = host.container.window?.isKeyWindow == true
        beginWait(resetContent: true)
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

    /// ⌘T, ⌘W, ⌘1-⌘9, ⌃Tab and ⌃⇧Tab while the panel is key. A local monitor sees them before the web view, so the
    /// page can never take them, and ⌘W never reaches the panel window.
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
        if key.keyCode == 48 {
            // Tab, matched by key code: its characters change with Shift.
            switch key.modifiers {
            case .control: selectAdjacent(1)
            case [.control, .shift]: selectAdjacent(-1)
            default: return false
            }
            return true
        }
        guard key.modifiers == .command, let character = key.character else { return false }
        switch character {
        case "t": newTab()
        case "w": closeActive()
        default:
            guard let number = Int(character), (1...9).contains(number) else { return false }
            select(number: number)
        }
        return true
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

/// The tab bar and the toolbar (WYSIWYG/Source, Wrap, Pin) over the editor. The tab row starts 8 pt under the panel's
/// top edge, over the hidden title bar (the top safe area is ignored); a double-click on its empty space (not on a tab
/// or the New Tab button) resets the size. Until the active tab is ready a placeholder card covers the (transparent)
/// web view; a new card per tab, so its spinner delay restarts at each switch.
struct PanelRootView: View {
    /// The tab row's inset from the panel's top and side edges. A double-click there never reaches the row:
    /// `EditorPanel.sendEvent` takes it, so AppKit cannot take it for one on the resize border.
    static let tabRowInsets = EdgeInsets(top: 8, leading: 10, bottom: 6, trailing: 10)

    let model: PanelEditorModel
    let updater: Updater
    let onResetSize: () -> Void
    @AppStorage(Preferences.panelPinnedKey) private var pinned = false

    var body: some View {
        VStack(spacing: 0) {
            TabBarView(model: model, onResetSize: onResetSize)
                .padding(Self.tabRowInsets)
                // The row's insets. Behind the row, never a gesture on it: that one would take a double-click on a
                // tab from the tab's button.
                .background { ResetSizeTarget(action: onResetSize) }
            toolbar
                .padding(.horizontal, 10)
                .padding(.bottom, 6)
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
                        .padding(12)
                }
            }
        }
        // Up to the panel's top edge: the hidden title bar would leave an empty band over the tabs.
        .ignoresSafeArea(.container, edges: .top)
    }

    private var toolbar: some View {
        HStack(spacing: 6) {
            // Markdown tabs only.
            if let mode = model.activeMode {
                CapsuleTabs(selection: Binding(get: { mode }, set: { model.setMode($0) }),
                            tabs: [EditorMode.wysiwyg, .source],
                            title: { Text($0 == .wysiwyg ? "WYSIWYG" : "Source") }, compact: true)
            }
            Spacer(minLength: 0)
            // While an update waits: the same `availableUpdateVersion` as the menu bar badge, so both show together.
            if let version = updater.availableUpdateVersion {
                Button(action: updater.checkForUpdates) {
                    Label {
                        Text("Update")
                    } icon: {
                        Image(systemName: "arrow.down.circle.fill")
                            .foregroundStyle(Color(nsColor: .systemGreen))
                    }
                    .font(.callout)
                }
                .buttonStyle(RaisedButtonStyle(height: 24, horizontalPadding: 10))
                .help("Install FlyPad \(version)")
            }
            ToolbarToggle(systemImage: "arrow.turn.down.left", help: "Wrap (⌥Z)", isOn: model.wrap,
                          shortcut: KeyboardShortcut("z", modifiers: .option)) {
                model.toggleWrap()
            }
            .disabled(model.activeMode == .wysiwyg || model.isSettingsActive)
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
/// loads never flash it. With a `message` (a tab that gets no editor) it shows the message instead.
private struct PlaceholderCard: View {
    let message: String?
    @State private var showsSpinner = false

    var body: some View {
        Color.clear
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .modifier(GlassCard())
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
