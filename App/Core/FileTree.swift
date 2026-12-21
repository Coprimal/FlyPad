// The Explorer's tree of one root folder: the loaded folders' entries, which are expanded, and the rows shown. Pure
// Foundation (compiled into the test target): the caller lists folders on disk and passes the listings in.
import Foundation

/// One root folder's loaded folders, for the Explorer sidebar. A folder is loaded once its listing was merged in;
/// only expanded and loaded folders show their children. Paths are absolute, with "/" separators.
struct FileTree: Equatable, Sendable {
    /// One entry of a folder's listing.
    struct Entry: Equatable, Sendable {
        var name: String
        var isDirectory: Bool
    }

    /// One shown row. `depth` is 0 for the root's children.
    struct Row: Equatable, Sendable {
        var path: String
        var name: String
        var depth: Int
        var isDirectory: Bool
        var expanded: Bool
    }

    /// Names never shown (VS Code's `files.exclude` defaults). Other dotfiles show.
    static let hiddenNames: Set<String> = [".git", ".svn", ".hg", "CVS", ".DS_Store", "Thumbs.db"]

    /// The root folder's path.
    let root: String
    /// Each loaded folder's entries: folders first, then names in Finder order; hidden names left out.
    private(set) var entries: [String: [Entry]] = [:]
    /// The expanded folders' paths (the root's children show whenever the root is loaded).
    var expanded: Set<String> = []

    init(root: String) {
        self.root = root
    }

    /// The shown rows: the root's children, and the children of every expanded and loaded folder under them. A row's
    /// `expanded` tells whether its folder is in `expanded`, loaded or not yet.
    var rows: [Row] {
        var result: [Row] = []
        appendRows(of: root, depth: 0, to: &result)
        return result
    }

    /// The rows whose name contains `query` (ignoring case) among all loaded entries, expanded or not, with the
    /// folders above each match kept. A kept row's `expanded` tells whether rows under it are shown. An empty query
    /// gives `rows`.
    func filter(_ query: String) -> [Row] {
        guard !query.isEmpty else { return rows }
        var result: [Row] = []
        _ = appendMatches(of: root, depth: 0, query: query, to: &result)
        return result
    }

    /// Replaces `folder`'s entries with `listing` (hidden names left out, sorted) and marks it loaded. Folders under
    /// it whose child of `folder` is no longer a folder in the listing leave `expanded` and the loaded folders, with
    /// everything under them; the others keep their state.
    mutating func merge(listing: [Entry], for folder: String) {
        let kept = listing.filter { !Self.hiddenNames.contains($0.name) }.sorted(by: Self.inOrder)
        entries[folder] = kept
        let folderNames = Set(kept.filter(\.isDirectory).map(\.name))
        let prefix = Self.childPath(folder, "")
        func survives(_ path: String) -> Bool {
            guard path.hasPrefix(prefix), path.count > prefix.count else { return true }
            let child = path.dropFirst(prefix.count).split(separator: "/", maxSplits: 1).first.map(String.init) ?? ""
            return folderNames.contains(child)
        }
        expanded = expanded.filter(survives)
        entries = entries.filter { survives($0.key) }
    }

    /// The row of the folder holding the row at `path`, in `rows` (shown or filtered): the nearest row above it one
    /// level up. Nil for the root's children and for a path not in `rows`.
    static func parentRow(of path: String, in rows: [Row]) -> Row? {
        guard let index = rows.firstIndex(where: { $0.path == path }) else { return nil }
        let depth = rows[index].depth
        return rows[..<index].last { $0.depth == depth - 1 }
    }

    /// The first row under the expanded folder at `path`, in `rows` (shown or filtered). Nil when the row is not an
    /// expanded folder, shows no children or is not in `rows`.
    static func firstChild(of path: String, in rows: [Row]) -> Row? {
        guard let index = rows.firstIndex(where: { $0.path == path }), rows[index].isDirectory,
              rows[index].expanded, index + 1 < rows.count, rows[index + 1].depth == rows[index].depth + 1
        else { return nil }
        return rows[index + 1]
    }

    // MARK: - Helpers

    private func appendRows(of folder: String, depth: Int, to result: inout [Row]) {
        for entry in entries[folder] ?? [] {
            let path = Self.childPath(folder, entry.name)
            let open = entry.isDirectory && expanded.contains(path)
            result.append(Row(path: path, name: entry.name, depth: depth, isDirectory: entry.isDirectory,
                              expanded: open))
            if open { appendRows(of: path, depth: depth + 1, to: &result) }
        }
    }

    /// Appends `folder`'s matching rows and the folders holding matches; true when it appended any.
    private func appendMatches(of folder: String, depth: Int, query: String, to result: inout [Row]) -> Bool {
        var found = false
        for entry in entries[folder] ?? [] {
            let path = Self.childPath(folder, entry.name)
            let rowIndex = result.count
            let below = entry.isDirectory && appendMatches(of: path, depth: depth + 1, query: query, to: &result)
            guard below || entry.name.range(of: query, options: .caseInsensitive) != nil else { continue }
            result.insert(Row(path: path, name: entry.name, depth: depth, isDirectory: entry.isDirectory,
                              expanded: below), at: rowIndex)
            found = true
        }
        return found
    }

    /// Folders first, then names as Finder orders them (ignoring case, numbers by value: "file2" before "file10").
    private static func inOrder(_ a: Entry, _ b: Entry) -> Bool {
        if a.isDirectory != b.isDirectory { return a.isDirectory }
        switch a.name.localizedStandardCompare(b.name) {
        case .orderedAscending: return true
        case .orderedDescending: return false
        case .orderedSame: return a.name < b.name
        }
    }

    /// `name` inside `folder`, with one "/" between them (also for a root of "/" or one ending in "/").
    private static func childPath(_ folder: String, _ name: String) -> String {
        folder.hasSuffix("/") ? folder + name : folder + "/" + name
    }
}
