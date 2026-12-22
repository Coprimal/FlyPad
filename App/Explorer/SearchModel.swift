// The sidebar search's state and actions: the fields, the live run over the open folder (`TextSearch`, off the main
// thread), its results as flattened rows, and the clicks and keys on them. `SearchView` draws it.
import Foundation
import Observation
import os

/// The search in the Explorer's open folder. Any field change runs it again ~300 ms later (debounced); a new run
/// cancels the previous one, whose late batches are dropped (generation guard). The walk runs in a detached task; its
/// batches and its summary come back to the main actor in order through the main queue. Owned by `ExplorerModel`,
/// which clears it when the folder closes or changes.
@MainActor
@Observable
final class SearchModel {
    /// The wait after a field change before the search runs.
    static let debounce: Duration = .milliseconds(300)

    /// One line of the results: a file's header, or one of its matches (`index` in `file.matches`).
    enum Row: Identifiable {
        case file(TextSearch.FileResult)
        case match(TextSearch.FileResult, index: Int)

        /// A match's id joins its path and index with NUL, which no path holds, so no two rows share one.
        var id: String {
            switch self {
            case .file(let file): file.path
            case .match(let file, let index): "\(file.path)\u{0}\(index)"
            }
        }
    }

    var query = "" { didSet { if query != oldValue { schedule() } } }
    var matchCase = false { didSet { if matchCase != oldValue { schedule() } } }
    var wholeWord = false { didSet { if wholeWord != oldValue { schedule() } } }
    var regex = false { didSet { if regex != oldValue { schedule() } } }
    /// "files to include" / "files to exclude": comma-separated globs (`SearchGlob`).
    var include = "" { didSet { if include != oldValue { schedule() } } }
    var exclude = "" { didSet { if exclude != oldValue { schedule() } } }
    /// "Use Exclude Settings and Ignore Files".
    var useIgnore = true { didSet { if useIgnore != oldValue { schedule() } } }

    /// The files with matches so far, in the walk's order.
    private(set) var results: [TextSearch.FileResult] = []
    private(set) var matchCount = 0
    /// The last run stopped at `TextSearch.Options.maxMatches`.
    private(set) var limited = false
    /// Why the last run could not run (invalid regex) or stopped early (a regex or pattern timeout; what it found
    /// before stays).
    private(set) var error: String?
    /// From a field change until the run it starts has finished (debounce and walk).
    private(set) var running = false
    /// The last run finished (not cancelled): "No results" may show.
    private(set) var finished = false
    /// Files whose matches are hidden (their header was clicked).
    private(set) var collapsed: Set<String> = []
    /// The selected row's id (↑↓, clicks).
    var selection: String?
    /// ⇧⌘F asked for the query field to take the keyboard; the view sets it back to false once done.
    var queryFocusRequested = false
    /// The query field has SwiftUI's focus (set by the view; Debug's `focusState` logs it).
    @ObservationIgnored var queryHasFocus = false

    /// The results flattened: each file's header, then its matches unless it is collapsed.
    var rows: [Row] {
        var rows: [Row] = []
        for file in results {
            rows.append(.file(file))
            if !collapsed.contains(file.path) { rows += file.matches.indices.map { .match(file, index: $0) } }
        }
        return rows
    }

    /// Set by `ExplorerModel`: the root searched, and the editor that opens a match.
    @ObservationIgnored weak var explorer: ExplorerModel?
    @ObservationIgnored private var debounceTask: Task<Void, Never>?
    @ObservationIgnored private var runTask: Task<Void, Never>?
    /// Bumped at every field change, run and clear: a batch or summary of an earlier run is dropped.
    @ObservationIgnored private var generation = 0

    // MARK: Running

    /// The Search view showed again (or a folder opened under it): runs now.
    func refresh() {
        debounceTask?.cancel()
        run()
    }

    /// The folder closed or changed: no results, nothing running; the fields stay.
    func clear() {
        cancel()
        running = false
        reset()
    }

    func requestQueryFocus() {
        queryFocusRequested = true
    }

    /// A field changed: the running search stops now, the new one runs after `debounce` (an empty query clears at
    /// once).
    private func schedule() {
        cancel()
        guard !query.isEmpty, explorer?.root != nil else { return run() }
        running = true
        debounceTask = Task { [weak self] in
            try? await Task.sleep(for: Self.debounce)
            guard !Task.isCancelled else { return }
            self?.run()
        }
    }

    private func cancel() {
        debounceTask?.cancel()
        debounceTask = nil
        runTask?.cancel()
        runTask = nil
        generation += 1
    }

    /// Starts a run with the current fields; an empty query or no folder only clears.
    private func run() {
        cancel()
        reset()
        let generation = generation
        guard let root = explorer?.root, !query.isEmpty else {
            running = false
            return
        }
        let matcher: TextSearch.Matcher
        do {
            matcher = try TextSearch.Matcher(query: query, matchCase: matchCase, wholeWord: wholeWord, useRegex: regex)
        } catch {
            if case TextSearch.Failure.invalidRegex(let message) = error { self.error = message }
            running = false
            finished = true
            return
        }
        var options = TextSearch.Options()
        options.useIgnore = useIgnore
        options.include = SearchGlob(include)
        options.exclude = SearchGlob(exclude)
        running = true
        let started = ContinuousClock.now
        Log.panel.notice("search run regex=\(self.regex, privacy: .public) ignore=\(self.useIgnore, privacy: .public)")
        runTask = Task.detached { [weak self] in
            let summary = TextSearch.search(root: URL(filePath: root), matcher: matcher, options: options) { batch in
                DispatchQueue.main.async {
                    MainActor.assumeIsolated { self?.append(batch, generation: generation) }
                }
            }
            // Through the main queue too, so it lands after every batch.
            DispatchQueue.main.async {
                MainActor.assumeIsolated { self?.finish(summary, generation: generation, started: started) }
            }
        }
    }

    private func append(_ batch: [TextSearch.FileResult], generation: Int) {
        guard generation == self.generation else { return }
        results += batch
        matchCount += batch.reduce(0) { $0 + $1.matches.count }
    }

    private func finish(_ summary: TextSearch.Summary, generation: Int, started: ContinuousClock.Instant) {
        guard generation == self.generation else { return }
        running = false
        finished = true
        limited = summary.limited
        switch summary.failure {
        case .regexTimeout: error = "The regular expression took too long on a line."
        case .patternTimeout: error = "A file pattern or .gitignore rule took too long"
        case .invalidRegex(let message): error = message
        case nil: break
        }
        let milliseconds = started.duration(to: .now) / .milliseconds(1)
        Log.panel.notice(
            "search done files=\(summary.files, privacy: .public) matches=\(summary.matches, privacy: .public) limited=\(summary.limited, privacy: .public) failure=\(String(describing: summary.failure), privacy: .public) ms=\(Int(milliseconds), privacy: .public)")
    }

    /// The results and their state, for a new run or a clear.
    private func reset() {
        results = []
        matchCount = 0
        limited = false
        error = nil
        finished = false
        collapsed = []
        selection = nil
    }

    // MARK: Clicks and keys

    /// A single click: the row is selected; a header collapses or expands its file, a match opens as the preview tab
    /// at the match (the results keep the keyboard).
    func click(_ row: Row) {
        selection = row.id
        switch row {
        case .file(let file): toggleCollapsed(file.path)
        case .match(let file, let index): open(file, index, permanent: false)
        }
    }

    /// A double click (added to the single click): a match's tab becomes permanent and the editor takes the keyboard.
    func doubleClick(_ row: Row) {
        guard case .match(let file, let index) = row else { return }
        open(file, index, permanent: true)
    }

    /// ↓ (`offset` 1) and ↑ (-1); with nothing selected, the first or the last row.
    func moveSelection(_ offset: Int) {
        let rows = rows
        guard !rows.isEmpty else { return }
        let index = if let selection, let current = rows.firstIndex(where: { $0.id == selection }) {
            min(max(current + offset, 0), rows.count - 1)
        } else {
            offset > 0 ? 0 : rows.count - 1
        }
        selection = rows[index].id
    }

    /// Enter: a match opens as a permanent tab with the keyboard in the editor; a header collapses or expands.
    func openSelection() {
        guard let row = rows.first(where: { $0.id == selection }) else { return }
        switch row {
        case .file(let file): toggleCollapsed(file.path)
        case .match(let file, let index): open(file, index, permanent: true)
        }
    }

    private func toggleCollapsed(_ path: String) {
        if collapsed.remove(path) == nil { collapsed.insert(path) }
    }

    private func open(_ file: TextSearch.FileResult, _ index: Int, permanent: Bool) {
        guard file.matches.indices.contains(index) else { return }
        explorer?.editor?.openMatch(URL(filePath: file.path), file.matches[index], permanent: permanent)
    }
}
