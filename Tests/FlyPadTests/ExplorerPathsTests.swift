import Foundation
import Testing

@Suite struct ExplorerPathsTests {
    @Test func aValidNameIsTrimmedAndNamesThatLeaveTheFolderAreRefused() {
        #expect(ExplorerPaths.validName(" a.md\n") == "a.md")
        #expect(ExplorerPaths.validName("..") == nil)
        #expect(ExplorerPaths.validName("a/b") == nil)
        #expect(ExplorerPaths.validName("") == nil)
        #expect(ExplorerPaths.validName("a:b") == nil)
    }

    @Test func aFolderMoveRePathsOnlyPathsUnderItAtASeparator() {
        #expect(ExplorerPaths.relocated("/a/b", from: "/a/b", to: "/a/z") == "/a/z")
        #expect(ExplorerPaths.relocated("/a/b/c/d.md", from: "/a/b", to: "/a/z") == "/a/z/c/d.md")
        #expect(ExplorerPaths.relocated("/a/bc", from: "/a/b", to: "/a/z") == nil)
        #expect(ExplorerPaths.relocated("/a/bc/d.md", from: "/a/b", to: "/a/z") == nil)
    }

    @Test func movesIntoItselfOutOfTheRootOrOntoATakenNameAreRefused() {
        func check(_ target: String, existing: Set<String> = []) -> ExplorerPaths.Refusal? {
            ExplorerPaths.moveCheck(source: "/r/a", targetFolder: target, root: "/r", existing: existing)
        }
        #expect(check("/r/a/sub") == .intoItself)
        #expect(check("/other") == .outsideRoot)
        #expect(check("/rx") == .outsideRoot)
        #expect(check("/r/b", existing: ["A"]) == .nameTaken)
        #expect(check("/r/b", existing: ["ab"]) == nil)
    }

    @Test func copyNameNeverTakesAUsedName() {
        #expect(ExplorerPaths.copyName("x.md", taken: ["x.md"]) == "x copy.md")
        #expect(ExplorerPaths.copyName("x.md", taken: ["x.md", "x copy.md"]) == "x copy 2.md")
        #expect(ExplorerPaths.copyName("x.md", taken: ["x.md", "X Copy.md", "x copy 2.md"]) == "x copy 3.md")
    }

    @Test func copyingAFolderIntoItsOwnSubfolderIsRefused() {
        #expect(ExplorerPaths.copyCheck(source: "/r/a", targetFolder: "/r/a/sub", root: "/r") == .intoItself)
        // A copy into its own folder is fine: it takes a copy name.
        #expect(ExplorerPaths.copyCheck(source: "/r/a", targetFolder: "/r", root: "/r") == nil)
    }

    @Test func aPlainSourceInsideTheRootMayMove() {
        #expect(ExplorerPaths.isMovableSource("/r/a.md", root: "/r"))
        #expect(ExplorerPaths.isMovableSource("/r/a/b.md", root: "/r"))
    }

    @Test func aSourceWithAnEmptyDotOrDotDotSegmentIsRefused() {
        #expect(!ExplorerPaths.isMovableSource("/r/../etc/passwd", root: "/r"))
        #expect(!ExplorerPaths.isMovableSource("/r/./a.md", root: "/r"))
        #expect(!ExplorerPaths.isMovableSource("/r//a.md", root: "/r"))
        #expect(!ExplorerPaths.isMovableSource("r/a.md", root: "/r"))
    }

    @Test func aSourceOutsideTheRootOrTheRootItselfIsRefused() {
        #expect(!ExplorerPaths.isMovableSource("/r", root: "/r"))
        #expect(!ExplorerPaths.isMovableSource("/rx/a.md", root: "/r"))
        #expect(!ExplorerPaths.isMovableSource("/other/a.md", root: "/r"))
    }
}
