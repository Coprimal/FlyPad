// "Copy Relative Path": a file's path from its git repository's root. Pure Foundation (compiled into the test target).
import Foundation

/// The relative path "Copy Relative Path" puts on the pasteboard.
enum RelativePath {
    /// `path` relative to the nearest ancestor folder holding a `.git` entry (a folder, or a file in a worktree or a
    /// submodule); else under `home` as "~/…"; else `path` itself. `exists` tells whether something is at a path, so
    /// tests need no real repository.
    static func display(for path: String, home: String, exists: (String) -> Bool) -> String {
        let components = path.split(separator: "/", omittingEmptySubsequences: true).map(String.init)
        // Folders from the file's own up to the root.
        for depth in stride(from: components.count - 1, through: 0, by: -1) {
            let folder = "/" + components[..<depth].joined(separator: "/")
            let marker = folder == "/" ? "/.git" : folder + "/.git"
            if exists(marker) { return components[depth...].joined(separator: "/") }
        }
        let homeFolder = home.hasSuffix("/") ? String(home.dropLast()) : home
        if !homeFolder.isEmpty, path.hasPrefix(homeFolder + "/") {
            return "~/" + path.dropFirst(homeFolder.count + 1)
        }
        return path
    }
}
