import Foundation
import Testing

@Suite struct RelativePathTests {
    private let home = "/Users/me"

    private func display(_ path: String, existing: Set<String>) -> String {
        RelativePath.display(for: path, home: home) { existing.contains($0) }
    }

    @Test func nestedFileIsRelativeToTheNearestRepositoryRoot() {
        let existing: Set = ["/Users/me/git/app/.git", "/Users/me/git/app/vendor/lib/.git"]
        #expect(display("/Users/me/git/app/Sources/Core/a.swift", existing: existing) == "Sources/Core/a.swift")
        #expect(display("/Users/me/git/app/vendor/lib/src/b.c", existing: existing) == "src/b.c")
        #expect(display("/Users/me/git/app/README.md", existing: existing) == "README.md")
    }

    @Test func gitFileOfAWorktreeCountsAsARoot() {
        // `exists` is true for a `.git` file as for a folder.
        #expect(display("/tmp/wt/notes/todo.md", existing: ["/tmp/wt/.git"]) == "notes/todo.md")
    }

    @Test func outsideAnyRepositoryUnderHomeIsTilde() {
        #expect(display("/Users/me/Documents/a.md", existing: []) == "~/Documents/a.md")
        // A sibling whose name starts like home is not under it.
        #expect(display("/Users/meadow/a.md", existing: []) == "/Users/meadow/a.md")
    }

    @Test func outsideHomeIsAbsolute() {
        #expect(display("/tmp/notes.md", existing: []) == "/tmp/notes.md")
    }
}
