import Foundation
import Testing

@Suite struct SearchGlobTests {
    @Test func vsCodeGlobSemantics() throws {
        // A pattern gets "**/" in front (any depth) unless it starts with "**" or "./"; `*` stays in one segment.
        let ts = SearchGlob("*.ts")
        #expect(try ts.matches("a.ts") && ts.matches("src/deep/a.ts"))
        #expect(try !ts.matches("a.tsx"))
        // A pattern with "/" matches at any depth too, "./" anchors it at the root; `*` never crosses "/", `**` does (and
        // matches no folder too).
        #expect(try SearchGlob("src/*.ts").matches("src/a.ts") && SearchGlob("src/*.ts").matches("lib/src/a.ts"))
        #expect(try !SearchGlob("src/*.ts").matches("src/deep/a.ts"))
        #expect(try SearchGlob("./src/*.ts").matches("src/a.ts") && !SearchGlob("./src/*.ts").matches("lib/src/a.ts"))
        #expect(try SearchGlob("src/**/*.ts").matches("src/a.ts") && SearchGlob("src/**/*.ts").matches("src/x/y/a.ts"))
        #expect(try SearchGlob("**/test").matches("test") && SearchGlob("**/test").matches("a/test/b.md"))
        // Comma-separated patterns, braces kept whole, `?` and classes.
        let multi = SearchGlob("*.{ts,js}, docs/")
        #expect(try multi.matches("a.ts") && multi.matches("b/c.js") && multi.matches("docs/guide.md"))
        #expect(try multi.matches("sub/docs/x.md") && !multi.matches("a.md") && !multi.matches("docs.md"))
        #expect(try SearchGlob("file?.txt").matches("file1.txt") && !SearchGlob("file?.txt").matches("file10.txt"))
        #expect(try SearchGlob("[ab].md").matches("a.md") && !SearchGlob("[!ab].md").matches("b.md"))
        // A folder path includes its subtree; "./" anchors and is dropped; empty fields filter nothing; case counts.
        #expect(try SearchGlob("./src/lib").matches("src/lib/x/y.swift") && !SearchGlob("./src/lib").matches("x/src/lib/y.md"))
        #expect(try !SearchGlob("src/lib").matches("src/library.swift"))
        #expect(SearchGlob(" , ").isEmpty && !SearchGlob("a").isEmpty)
        #expect(try !SearchGlob("*.MD").matches("a.md"))
        // A pattern that does not compile matches nothing (the field is not empty, so it does not include everything).
        #expect(try !SearchGlob("[z-a]").isEmpty && !SearchGlob("[z-a]").matches("z"))
        #expect(try SearchGlob("[z-a], *.md").matches("a.md"))
    }

    @Test func gitIgnoreNegationDirectoryOnlyAnchoringAndNestedScope() throws {
        let root = GitIgnore(contents: """
            # comment
            *.log
            !keep.log
            build/
            /top.txt
            doc/*.tmp   \n\
            \\#hash
            """, base: "")
        // Negation: the last matching rule wins.
        #expect(try root.match("debug.log", isDirectory: false) == true)
        #expect(try root.match("a/b/keep.log", isDirectory: false) == false)
        #expect(try root.match("readme.md", isDirectory: false) == nil)
        // A trailing "/" matches folders only.
        #expect(try root.match("x/build", isDirectory: true) == true)
        #expect(try root.match("x/build", isDirectory: false) == nil)
        // A leading "/" or a middle "/" anchors to the file's folder; trailing spaces trimmed; `\#` is a literal.
        #expect(try root.match("top.txt", isDirectory: false) == true)
        #expect(try root.match("sub/top.txt", isDirectory: false) == nil)
        #expect(try root.match("doc/a.tmp", isDirectory: false) == true)
        #expect(try root.match("x/doc/a.tmp", isDirectory: false) == nil)
        #expect(try root.match("#hash", isDirectory: false) == true)

        // A nested .gitignore applies under its folder only, and overrides its parent.
        let docs = GitIgnore(contents: "draft.md\n!important.log\n/local.txt", base: "docs")
        let stack = [root, docs]
        #expect(try GitIgnore.isIgnored("docs/draft.md", isDirectory: false, by: stack))
        #expect(try GitIgnore.isIgnored("docs/deep/draft.md", isDirectory: false, by: stack))
        #expect(try !GitIgnore.isIgnored("draft.md", isDirectory: false, by: stack))
        #expect(try !GitIgnore.isIgnored("docs/important.log", isDirectory: false, by: stack))
        #expect(try GitIgnore.isIgnored("docs/other.log", isDirectory: false, by: stack))
        #expect(try GitIgnore.isIgnored("docs/local.txt", isDirectory: false, by: stack))
        #expect(try !GitIgnore.isIgnored("docs/deep/local.txt", isDirectory: false, by: stack))

        // CRLF lines are split too, each "\r" dropped.
        let crlf = GitIgnore(contents: "*.log\r\n!keep.log\r\nbuild/\r\n", base: "")
        #expect(try crlf.match("debug.log", isDirectory: false) == true)
        #expect(try crlf.match("keep.log", isDirectory: false) == false)
        #expect(try crlf.match("x/build", isDirectory: true) == true)
    }
}
