// The editor host: the WKWebView running the bundled web editor (App/EditorWeb) and the native side of its bridge,
// `window.flypad` (see the comment at the top of editor/src/main.ts).
import AppKit
import os
import WebKit

enum EditorTabKind: String { case markdown, code }
enum EditorMode: String { case wysiwyg, source }
enum EditorTheme: String { case light, dark }

/// What `open` loads a tab with. Swift owns the text; the page keeps it only while the tab's editor is live.
struct EditorTabOptions {
    var text: String
    var kind: EditorTabKind
    var filename: String
    var mode: EditorMode
    var wrap: Bool
    var rev: Int

    fileprivate var arguments: [String: Any] {
        var options: [String: Any] = [
            "text": text, "kind": kind.rawValue, "filename": filename, "mode": mode.rawValue, "wrap": wrap, "rev": rev,
        ]
        #if DEBUG
        // Installs `window.flypad.debugInsert` (DebugHooks' `insert`, Task 4.2).
        options["debug"] = true
        #endif
        return options
    }
}

/// A tab's text after a user edit (`changed`, or a `flush` result).
struct EditorEdit {
    let tabId: String
    let text: String
    let rev: Int
}

/// The editor's web view. Transparent, so the panel's glass shows through the page. Reports appearance changes (the
/// page's theme follows them), ⌥Z (Wrap) and dropped files to the host. A drag carrying file URLs opens them as tabs
/// and never reaches the page; any other drag (text into the editor) is WebKit's.
final class EditorWebView: WKWebView {
    var onAppearanceChange: (() -> Void)?
    /// ⌥Z; true when it was used (false lets the key through to the page).
    var onToggleWrap: (() -> Bool)?
    /// Files dropped on the editor, in the drag's order.
    var onOpenFiles: (([URL]) -> Void)?

    private static let fileURLsOnly: [NSPasteboard.ReadingOptionKey: Any] = [.urlReadingFileURLsOnly: true]

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        onAppearanceChange?()
    }

    override func keyDown(with event: NSEvent) {
        if event.modifierFlags.intersection(.deviceIndependentFlagsMask) == .option,
           event.charactersIgnoringModifiers == "z", onToggleWrap?() == true {
            return
        }
        super.keyDown(with: event)
    }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        guard carriesFiles(sender) else { return super.draggingEntered(sender) }
        return .copy
    }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        guard carriesFiles(sender) else { return super.draggingUpdated(sender) }
        return .copy
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        guard carriesFiles(sender) else { return super.performDragOperation(sender) }
        let urls = sender.draggingPasteboard.readObjects(forClasses: [NSURL.self], options: Self.fileURLsOnly) as? [URL]
        guard let urls, !urls.isEmpty else { return false }
        Log.bridge.notice("drop files=\(urls.count, privacy: .public)")
        onOpenFiles?(urls)
        return true
    }

    private func carriesFiles(_ sender: NSDraggingInfo) -> Bool {
        onOpenFiles != nil
            && sender.draggingPasteboard.canReadObject(forClasses: [NSURL.self], options: Self.fileURLsOnly)
    }
}

/// Owns the editor web view while it exists and talks to the page. The web view is created by `createWebView()` (the
/// first panel show, never at launch) and released by `scheduleIdleRelease(after:)` a while after the panel hides:
/// its edits are flushed to `onChanged` first, then it is torn down so its WebContent process exits. Each hide arms
/// one one-shot work item; `cancelIdleRelease()` (a show) drops it. Every bridge call is a no-op (false, empty or
/// thrown) while there is no loaded page.
@MainActor
final class EditorHost: NSObject, WKNavigationDelegate, WKUIDelegate {
    enum HostError: Error { case noPage }

    static let handlerName = "flypad"
    /// Mirrors the page's MAX_LIVE: the tabs re-opened after the page reloads.
    private static let maxLive = 3

    /// Holds the web view while it exists; shown by `PanelRootView`, so SwiftUI never retains the web view itself.
    let container = NSView()
    private(set) var webView: EditorWebView?
    /// `window.flypad` exists (the page finished loading and has not crashed since).
    private(set) var isPageLoaded = false

    /// The page loaded (first load or after a crash), its theme set: open `reopen` (the tabs that were live, least
    /// recently used first) from Swift's text, or at least the active tab.
    var onPageLoaded: ((_ reopen: [String]) -> Void)?
    /// The page's editors are gone (WebContent crash or release): show the placeholder until the next `ready`.
    var onPageReset: (() -> Void)?
    var onReady: ((_ tabId: String, _ milliseconds: Int) -> Void)?
    var onChanged: ((EditorEdit) -> Void)?
    var onEscape: (() -> Void)?
    /// ⌥Z in the editor; true when it toggled Wrap.
    var onToggleWrap: (() -> Bool)?
    /// Files dropped on the editor.
    var onOpenFiles: (([URL]) -> Void)?

    private let editorFolder = Bundle.main.url(forResource: "EditorWeb", withExtension: nil)
    private var allowsNextPageLoad = false
    /// Set by `createWebView`, cleared by the first `didFinish` (which logs `webview created`).
    private var isNewWebView = false
    /// Tabs opened in the page, least recently used first.
    private var liveTabs: [String] = []
    /// The tabs' scroll positions in the page released last, for the next page (`restoreScroll`).
    private var savedScroll: [String: Any] = [:]
    private var idleRelease: DispatchWorkItem?
    /// The theme last sent to the page (`setTheme`); a page load always sends it again.
    private var pageTheme: EditorTheme?
    /// Bumped by every schedule and cancel, so a release that awaited its flush across a show stops.
    private var releaseGeneration = 0

    private var editorPage: URL? { editorFolder?.appending(path: "editor.html") }

    /// The page theme for the web view's effective appearance (the panel's, which follows the app's mode).
    private var theme: EditorTheme {
        let appearance = webView?.effectiveAppearance ?? NSApp.effectiveAppearance
        return appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? .dark : .light
    }

    // MARK: Lifecycle

    /// Creates the web view and loads the editor page, unless it exists.
    func createWebView() {
        guard webView == nil else { return }
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.userContentController.add(WeakScriptMessageHandler(self), name: Self.handlerName)
        let webView = EditorWebView(frame: container.bounds, configuration: configuration)
        webView.autoresizingMask = [.width, .height]
        webView.navigationDelegate = self
        webView.uiDelegate = self
        // Transparent page over the glass.
        webView.setValue(false, forKey: "drawsBackground")
        webView.underPageBackgroundColor = .clear
        #if DEBUG
        webView.isInspectable = true
        #endif
        webView.onAppearanceChange = { [weak self] in self?.appearanceChanged() }
        webView.onToggleWrap = { [weak self] in self?.onToggleWrap?() ?? false }
        webView.onOpenFiles = { [weak self] urls in self?.onOpenFiles?(urls) }
        container.addSubview(webView)
        self.webView = webView
        isNewWebView = true
        loadPage()
    }

    /// One one-shot release `delay` seconds from now (replacing an armed one). Nothing to do without a web view.
    func scheduleIdleRelease(after delay: TimeInterval) {
        cancelIdleRelease()
        guard webView != nil else { return }
        let item = DispatchWorkItem { [weak self] in
            MainActor.assumeIsolated { self?.releaseAfterFlush() }
        }
        idleRelease = item
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
    }

    func cancelIdleRelease() {
        idleRelease?.cancel()
        idleRelease = nil
        releaseGeneration += 1
    }

    private func releaseAfterFlush() {
        idleRelease = nil
        let generation = releaseGeneration
        Task { [weak self] in
            guard let self else { return }
            for edit in await self.flush() { self.onChanged?(edit) }
            let scroll = try? await self.call("scrollPositions", "return flypad.scrollPositions()", [:])
            // A show while the flush ran keeps the web view.
            guard generation == self.releaseGeneration else { return }
            self.savedScroll = scroll as? [String: Any] ?? [:]
            self.destroyWebView()
        }
    }

    /// Tears the web view down so it (and its WebContent process) goes away.
    private func destroyWebView() {
        guard let webView else { return }
        #if DEBUG
        let pid = Self.processIdentifier(of: webView)
        #endif
        webView.configuration.userContentController.removeScriptMessageHandler(forName: Self.handlerName)
        webView.navigationDelegate = nil
        webView.uiDelegate = nil
        webView.onAppearanceChange = nil
        webView.onToggleWrap = nil
        webView.onOpenFiles = nil
        webView.stopLoading()
        webView.removeFromSuperview()
        self.webView = nil
        isPageLoaded = false
        isNewWebView = false
        liveTabs = []
        #if DEBUG
        Log.bridge.notice("webview released pid=\(pid, privacy: .public)")
        #else
        Log.bridge.notice("webview released")
        #endif
        onPageReset?()
    }

    private func loadPage() {
        isPageLoaded = false
        guard let webView, let editorFolder, let editorPage else {
            Log.bridge.error("editor page missing from the app bundle")
            return
        }
        allowsNextPageLoad = true
        webView.loadFileURL(editorPage, allowingReadAccessTo: editorFolder)
    }

    #if DEBUG
    /// The WebContent process id (private WebKit key; Debug only, for the release check).
    private static func processIdentifier(of webView: WKWebView) -> Int32 {
        (webView.value(forKey: "_webProcessIdentifier") as? NSNumber)?.int32Value ?? 0
    }
    #endif

    // MARK: Bridge calls

    func open(_ tabId: String, _ options: EditorTabOptions) async throws {
        try await call("open", "await flypad.open(tabId, options)", ["tabId": tabId, "options": options.arguments])
        liveTabs.removeAll { $0 == tabId }
        liveTabs.append(tabId)
        if liveTabs.count > Self.maxLive { liveTabs.removeFirst(liveTabs.count - Self.maxLive) }
    }

    /// False when the tab has no live editor (then `open` it).
    func activate(_ tabId: String) async -> Bool {
        let live = (try? await call("activate", "return await flypad.activate(tabId)", ["tabId": tabId])) as? Bool
        guard live == true else { return false }
        liveTabs.removeAll { $0 == tabId }
        liveTabs.append(tabId)
        return true
    }

    func replace(_ tabId: String, text: String, rev: Int) async -> Bool {
        let result = try? await call("replace", "return await flypad.replace(tabId, text, rev)",
                                     ["tabId": tabId, "text": text, "rev": rev])
        return result as? Bool == true
    }

    func setMode(_ tabId: String, _ mode: EditorMode) async -> Bool {
        let result = try? await call("setMode", "return await flypad.setMode(tabId, mode)",
                                     ["tabId": tabId, "mode": mode.rawValue])
        return result as? Bool == true
    }

    func setWrap(_ on: Bool) async {
        do { try await call("setWrap", "await flypad.setWrap(on)", ["on": on]) } catch { return }
        Log.bridge.notice("setWrap \(on ? "on" : "off", privacy: .public)")
    }

    func setTheme(_ theme: EditorTheme) async {
        pageTheme = theme
        // The body returns nothing (nil): only a throw means it failed.
        do { try await call("setTheme", "await flypad.setTheme(theme)", ["theme": theme.rawValue]) } catch { return }
        Log.bridge.notice("setTheme \(theme.rawValue, privacy: .public)")
    }

    /// The unsent edits of one tab, or of every live tab; they count as sent.
    func flush(_ tabId: String? = nil) async -> [EditorEdit] {
        let result = if let tabId {
            try? await call("flush", "return flypad.flush(tabId)", ["tabId": tabId])
        } else {
            try? await call("flush", "return flypad.flush()", [:])
        }
        return (result as? [[String: Any]] ?? []).compactMap(Self.edit)
    }

    func close(_ tabId: String) async {
        _ = try? await call("close", "await flypad.close(tabId)", ["tabId": tabId])
        liveTabs.removeAll { $0 == tabId }
    }

    #if DEBUG
    /// Types `text` into the tab's editor as a user edit (DebugHooks' `insert`). False when the tab has no live editor
    /// (`debugInsert` exists only once an `open` passed `debug`).
    func debugInsert(_ tabId: String, _ text: String) async -> Bool {
        let result = try? await call(
            "debugInsert", "return flypad.debugInsert ? await flypad.debugInsert(tabId, text) : false",
            ["tabId": tabId, "text": text])
        return result as? Bool == true
    }
    #endif

    /// The tab's Markdown headings in order (level 1-6 and text), for the table of contents; empty for code tabs.
    func headings(_ tabId: String) async -> [TOCHeading] {
        let result = try? await call("headings", "return await flypad.headings(tabId)", ["tabId": tabId])
        return (result as? [[String: Any]] ?? []).enumerated().compactMap { index, item in
            guard let level = (item["level"] as? NSNumber)?.intValue, let text = item["text"] as? String else {
                return nil
            }
            return TOCHeading(index: index, level: level, text: text)
        }
    }

    /// Gives the web view the keyboard, then puts the caret at the tab's `index`-th heading and scrolls to it.
    func scrollToHeading(_ tabId: String, index: Int) async -> Bool {
        guard let webView else { return false }
        webView.window?.makeFirstResponder(webView)
        let result = try? await call("scrollToHeading", "return await flypad.scrollToHeading(tabId, index)",
                                     ["tabId": tabId, "index": index])
        return result as? Bool == true
    }

    /// Selects a search match in the tab (1-based `line`, UTF-16 columns `from`..<`to` in it) and scrolls it into view.
    /// The web view and the editor take the keyboard only when `focus`. False when the tab has no live editor, or a
    /// WYSIWYG tab's rendered text has no such occurrence (nothing changes then).
    func revealMatch(id: UUID, line: Int, from: Int, to: Int, focus: Bool) async -> Bool {
        guard let webView else { return false }
        if focus { webView.window?.makeFirstResponder(webView) }
        let result = try? await call(
            "revealMatch", "return await flypad.revealMatch(tabId, line, from, to, focus)",
            ["tabId": id.uuidString, "line": line, "from": from, "to": to, "focus": focus])
        return result as? Bool == true
    }

    /// Gives the web view the keyboard and puts the caret in the active editor.
    func focus() async {
        guard let webView else { return }
        webView.window?.makeFirstResponder(webView)
        _ = try? await call("focus", "await flypad.focus()", [:])
    }

    @discardableResult
    private func call(_ name: String, _ body: String, _ arguments: [String: Any]) async throws -> Any? {
        guard let webView, isPageLoaded else { throw HostError.noPage }
        do {
            return try await webView.callAsyncJavaScript(body, arguments: arguments, in: nil, contentWorld: .page)
        } catch {
            let error = error as NSError
            Log.bridge.error(
                "bridge call failed name=\(name, privacy: .public) domain=\(error.domain, privacy: .public) code=\(error.code, privacy: .public)")
            throw error
        }
    }

    private static func edit(_ entry: [String: Any]) -> EditorEdit? {
        guard let tabId = entry["tabId"] as? String, let text = entry["text"] as? String,
              let rev = (entry["rev"] as? NSNumber)?.intValue else { return nil }
        return EditorEdit(tabId: tabId, text: text, rev: rev)
    }

    private func appearanceChanged() {
        guard isPageLoaded else { return }
        let theme = theme
        // AppKit can report one change twice, the first time with the old appearance: send only a new theme.
        guard theme != pageTheme else { return }
        pageTheme = theme
        Task { await setTheme(theme) }
    }

    // MARK: Messages

    fileprivate func receive(_ message: WKScriptMessage) {
        guard message.frameInfo.isMainFrame, message.webView === webView,
              let body = message.body as? [String: Any], let type = body["type"] as? String else { return }
        switch type {
        case "ready":
            guard let tabId = body["tabId"] as? String else { return }
            onReady?(tabId, (body["ms"] as? NSNumber)?.intValue ?? -1)
        case "changed":
            guard let edit = Self.edit(body) else { return }
            onChanged?(edit)
        case "escape":
            onEscape?()
        case "find":
            // The find widget opened or closed: nothing to do here, the page owns Esc while the web view has the focus.
            break
        case "openLink":
            openLink(body["url"] as? String ?? "")
        case "copy":
            guard let text = body["text"] as? String else { return }
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(text, forType: .string)
            Log.bridge.notice("copy bytes=\(text.utf8.count, privacy: .public)")
        default:
            Log.bridge.notice("bridge unknown message type=\(type, privacy: .public)")
        }
    }

    private func openLink(_ href: String) {
        switch LinkPolicy.decide(href) {
        case .open(let url):
            Log.bridge.notice("link opened scheme=\(url.scheme?.lowercased() ?? "", privacy: .public)")
            NSWorkspace.shared.open(url)
        case .refuse(let scheme):
            Log.bridge.notice("link refused scheme=\(scheme, privacy: .public)")
        }
    }

    // MARK: WKNavigationDelegate

    /// Only the editor page, once per load; links never navigate (the page posts `openLink`).
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                 decisionHandler: @escaping @MainActor (WKNavigationActionPolicy) -> Void) {
        if allowsNextPageLoad, navigationAction.targetFrame?.isMainFrame == true,
           isEditorPage(navigationAction.request.url) {
            allowsNextPageLoad = false
            decisionHandler(.allow)
        } else {
            Log.bridge.notice("navigation refused scheme=\(navigationAction.request.url?.scheme ?? "none", privacy: .public)")
            decisionHandler(.cancel)
        }
    }

    private func isEditorPage(_ url: URL?) -> Bool {
        guard let url, url.isFileURL, let editorPage else { return false }
        return url.standardizedFileURL.path == editorPage.standardizedFileURL.path
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        guard webView === self.webView else { return }
        isPageLoaded = true
        #if DEBUG
        let pid = Self.processIdentifier(of: webView)
        if isNewWebView {
            Log.bridge.notice("webview created pid=\(pid, privacy: .public)")
        } else {
            Log.bridge.notice("webview reloaded pid=\(pid, privacy: .public)")
        }
        #else
        if isNewWebView {
            Log.bridge.notice("webview created")
        } else {
            Log.bridge.notice("webview reloaded")
        }
        #endif
        isNewWebView = false
        let reopen = liveTabs
        liveTabs = []
        let theme = theme
        let scroll = savedScroll
        savedScroll = [:]
        Task { [weak self] in
            // Before the first `open`: tabs open where they were scrolled to, and the page starts light.
            if !scroll.isEmpty {
                _ = try? await self?.call("restoreScroll", "flypad.restoreScroll(positions)", ["positions": scroll])
            }
            await self?.setTheme(theme)
            guard let self, self.isPageLoaded else { return }
            self.onPageLoaded?(reopen)
        }
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        logLoadFailure(error)
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        logLoadFailure(error)
    }

    private func logLoadFailure(_ error: Error) {
        guard !isPageLoaded else { return }
        let error = error as NSError
        Log.bridge.error(
            "editor page failed to load domain=\(error.domain, privacy: .public) code=\(error.code, privacy: .public)")
    }

    /// The WebContent process died: reload the page, then `onPageLoaded` re-opens the live tabs from Swift's text.
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        guard webView === self.webView else { return }
        Log.bridge.notice("webcontent terminated")
        isPageLoaded = false
        onPageReset?()
        loadPage()
    }

    // MARK: WKUIDelegate

    /// No new windows (`target=_blank`, `window.open`).
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        nil
    }
}

/// Forwards script messages without the user content controller retaining the host.
private final class WeakScriptMessageHandler: NSObject, WKScriptMessageHandler {
    private weak var host: EditorHost?

    init(_ host: EditorHost) {
        self.host = host
    }

    func userContentController(_ userContentController: WKUserContentController,
                               didReceive message: WKScriptMessage) {
        host?.receive(message)
    }
}
