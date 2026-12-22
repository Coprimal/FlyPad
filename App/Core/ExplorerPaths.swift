// The Explorer's path rules: valid names, re-basing paths after a move, staying inside the root, copy names, and which
// moves and copies are refused. Pure Foundation (compiled into the test target): no file I/O, the caller passes in the
// names that exist.
import Foundation

/// Path rules for the Explorer sidebar's file operations. Paths are absolute, with "/" separators and no trailing "/"
/// (except a root of "/"). A path lies under a folder only at a separator boundary: "/a/bc" is not under "/a/b".
enum ExplorerPaths {
    /// Why a move or copy is refused.
    enum Refusal: Error, Equatable, Sendable {
        /// The target folder is outside the root.
        case outsideRoot
        /// The target folder is the source folder or lies under it.
        case intoItself
        /// The target folder already holds the source (a move there would do nothing).
        case sameFolder
        /// The target folder already holds an entry of the source's name.
        case nameTaken
    }

    /// `name` trimmed of whitespace and newlines, or nil when it is empty, "." or "..", or holds "/" or ":" (the rule
    /// `TabStore.renameFile` applies).
    static func validName(_ name: String) -> String? {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed != ".", trimmed != "..", !trimmed.contains("/"), !trimmed.contains(":")
        else { return nil }
        return trimmed
    }

    /// `path` re-based from `from` onto `to` when it is `from` or lies under it; nil otherwise (it does not move).
    static func relocated(_ path: String, from: String, to: String) -> String? {
        if path == from { return to }
        let prefix = folderPrefix(from)
        guard path.hasPrefix(prefix) else { return nil }
        return folderPrefix(to) + path.dropFirst(prefix.count)
    }

    /// True when `path` is `root` or lies under it.
    static func isInside(_ path: String, _ root: String) -> Bool {
        path == root || path.hasPrefix(folderPrefix(root))
    }

    /// A name for a copy of `name` that is not in `taken` (compared ignoring case, as the Mac's file system does):
    /// "name copy.ext", then "name copy 2.ext", "name copy 3.ext"… The extension is the part after the last "." when
    /// that dot is neither first nor last; a folder, a dotfile such as ".env" or a name without one gets "name copy".
    static func copyName(_ name: String, taken: Set<String>, isDirectory: Bool = false) -> String {
        var base = name
        var ext = ""
        if !isDirectory, let dot = name.lastIndex(of: "."), dot != name.startIndex,
           dot != name.index(before: name.endIndex) {
            base = String(name[..<dot])
            ext = String(name[dot...])
        }
        let used = Set(taken.map { $0.lowercased() })
        var candidate = base + " copy" + ext
        var number = 2
        while used.contains(candidate.lowercased()) {
            candidate = base + " copy \(number)" + ext
            number += 1
        }
        return candidate
    }

    /// Why moving `source` into `targetFolder` is refused, or nil when it may move. `existing` holds the names in
    /// `targetFolder` (compared ignoring case). Checked in order: a target outside `root`, a target that is the source
    /// or under it, the source's own folder (a no-op), a name already in the target.
    static func moveCheck(source: String, targetFolder: String, root: String, existing: Set<String>) -> Refusal? {
        if let refusal = copyCheck(source: source, targetFolder: targetFolder, root: root) { return refusal }
        let name = (source as NSString).lastPathComponent
        if (source as NSString).deletingLastPathComponent == targetFolder { return .sameFolder }
        if existing.contains(where: { $0.lowercased() == name.lowercased() }) { return .nameTaken }
        return nil
    }

    /// Why copying `source` into `targetFolder` is refused, or nil when it may be copied: a target outside `root`, or a
    /// target that is the source or under it. A name clash is no refusal: the copy takes `copyName`.
    static func copyCheck(source: String, targetFolder: String, root: String) -> Refusal? {
        if !isInside(targetFolder, root) { return .outsideRoot }
        if isInside(targetFolder, source) { return .intoItself }
        return nil
    }

    /// True when `source` may be moved or copied by the Explorer: a plain absolute path (starts with "/", no empty, "."
    /// or ".." segment) inside `root` and not `root` itself. A dragged path comes from a pasteboard any app can write.
    static func isMovableSource(_ source: String, root: String) -> Bool {
        guard source.hasPrefix("/"), source.count > 1, source != root, isInside(source, root) else { return false }
        return !source.dropFirst().split(separator: "/", omittingEmptySubsequences: false)
            .contains { $0.isEmpty || $0 == "." || $0 == ".." }
    }

    // MARK: - Helpers

    /// `folder` with one trailing "/": the prefix of every path under it (also for a root of "/").
    private static func folderPrefix(_ folder: String) -> String {
        folder.hasSuffix("/") ? folder : folder + "/"
    }
}
