import Foundation
import Testing

@Suite struct FileTreeTests {
    private func file(_ name: String) -> FileTree.Entry { FileTree.Entry(name: name, isDirectory: false) }
    private func folder(_ name: String) -> FileTree.Entry { FileTree.Entry(name: name, isDirectory: true) }

    @Test func foldersComeFirstInFinderOrderWithHiddenEntriesLeftOut() {
        var tree = FileTree(root: "/r")
        tree.merge(listing: [file("file10.md"), folder(".git"), folder("src"), file("file2.md"), file(".DS_Store"),
                             file(".editorconfig"), folder("Docs")], for: "/r")
        // Other dotfiles show; numbers sort by value (file2 before file10).
        #expect(tree.rows.map(\.name) == ["Docs", "src", ".editorconfig", "file2.md", "file10.md"])
    }

    @Test func rowsShowOnlyExpandedSubtrees() {
        var tree = FileTree(root: "/r")
        tree.merge(listing: [folder("a"), folder("b"), file("c.md")], for: "/r")
        tree.merge(listing: [file("a1.md")], for: "/r/a")
        tree.merge(listing: [file("b1.md")], for: "/r/b")
        tree.expanded = ["/r/a"]

        #expect(tree.rows == [
            FileTree.Row(path: "/r/a", name: "a", depth: 0, isDirectory: true, expanded: true),
            FileTree.Row(path: "/r/a/a1.md", name: "a1.md", depth: 1, isDirectory: false, expanded: false),
            FileTree.Row(path: "/r/b", name: "b", depth: 0, isDirectory: true, expanded: false),
            FileTree.Row(path: "/r/c.md", name: "c.md", depth: 0, isDirectory: false, expanded: false),
        ])
    }

    @Test func filterKeepsTheFoldersAboveMatches() {
        var tree = FileTree(root: "/r")
        tree.merge(listing: [folder("a"), folder("b"), file("readme.md")], for: "/r")
        tree.merge(listing: [file("notes.md"), file("other.md")], for: "/r/a")
        tree.merge(listing: [file("x.md")], for: "/r/b")

        // "a" is collapsed, but its loaded entries are searched (ignoring case) and it is kept above the match.
        #expect(tree.filter("NOTE") == [
            FileTree.Row(path: "/r/a", name: "a", depth: 0, isDirectory: true, expanded: true),
            FileTree.Row(path: "/r/a/notes.md", name: "notes.md", depth: 1, isDirectory: false, expanded: false),
        ])
    }

    @Test func mergeKeepsTheStateOfFoldersStillPresentAndDropsVanishedOnes() {
        var tree = FileTree(root: "/r")
        tree.merge(listing: [folder("a"), folder("b")], for: "/r")
        tree.merge(listing: [folder("deep")], for: "/r/a")
        tree.merge(listing: [file("d.md")], for: "/r/a/deep")
        tree.merge(listing: [file("b1.md")], for: "/r/b")
        tree.expanded = ["/r/a", "/r/a/deep", "/r/b"]

        tree.merge(listing: [folder("a"), file("c.md")], for: "/r")

        #expect(tree.expanded == ["/r/a", "/r/a/deep"])
        #expect(tree.entries["/r/a/deep"] == [file("d.md")])
        #expect(tree.entries["/r/b"] == nil)
    }
}
