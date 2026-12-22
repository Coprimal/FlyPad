import Foundation
import Testing

@Suite struct TextSearchTests {
    private func columns(_ matcher: TextSearch.Matcher, _ line: String) -> [Range<Int>] {
        (try? matcher.matches(in: line, number: 1).map { $0.from..<$0.to }) ?? []
    }

    @Test func matcherCaseWholeWordRegexAndUTF16Columns() throws {
        let plain = try TextSearch.Matcher(query: "needle", matchCase: false, wholeWord: false, useRegex: false)
        let cased = try TextSearch.Matcher(query: "needle", matchCase: true, wholeWord: false, useRegex: false)
        let word = try TextSearch.Matcher(query: "needle", matchCase: false, wholeWord: true, useRegex: false)
        let line = "Needle needles needle"
        #expect(columns(plain, line) == [0..<6, 7..<13, 15..<21])
        #expect(columns(cased, line) == [7..<13, 15..<21])
        #expect(columns(word, line) == [0..<6, 15..<21])
        // A literal query is not a pattern; a regex is; zero-length regex matches are dropped.
        let dots = try TextSearch.Matcher(query: "a.c", matchCase: true, wholeWord: false, useRegex: false)
        #expect(columns(dots, "abc a.c") == [4..<7])
        let regex = try TextSearch.Matcher(query: "ne+dle|x*", matchCase: true, wholeWord: false, useRegex: true)
        #expect(columns(regex, "a needle") == [2..<8])
        // Columns are UTF-16 units: "é" is 1, "😀" is 2.
        let match = try #require(try plain.matches(in: "é😀 needle", number: 7).first)
        #expect(match.line == 7 && match.from == 4 && match.to == 10 && match.preview == "é😀 needle")
        #expect(match.highlight == 4..<10)
        // A long line: a preview of about 250 units around the match, the highlight inside it.
        let long = String(repeating: "a", count: 600) + "needle" + String(repeating: "b", count: 600)
        let far = try #require(try plain.matches(in: long, number: 1).first)
        #expect(far.from == 600 && far.to == 606)
        #expect(far.preview.utf16.count == TextSearch.previewLength)
        let preview = far.preview as NSString
        #expect(preview.substring(with: NSRange(far.highlight)) == "needle")
        // Only the first `maxLineLength` units of a line are matched.
        #expect(columns(plain, String(repeating: "a", count: TextSearch.maxLineLength) + "needle").isEmpty)
        // A catastrophic regex on a long line stops at the per-line time limit with an error, well within seconds.
        let evil = try TextSearch.Matcher(query: "(a+)+b", matchCase: true, wholeWord: false, useRegex: true)
        let start = ContinuousClock.now
        #expect(throws: TextSearch.Failure.regexTimeout) {
            try evil.matches(in: String(repeating: "a", count: 20_000), number: 1)
        }
        #expect(ContinuousClock.now - start < .seconds(5))
        // An invalid regex is an error value.
        #expect(throws: TextSearch.Failure.self) {
            try TextSearch.Matcher(query: "(unclosed", matchCase: false, wholeWord: false, useRegex: true)
        }
    }

    @Test func walkerSkipsBinaryBigAndIgnoredFilesAndStopsAtTheCap() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("TextSearchTests-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: root) }
        func write(_ path: String, _ data: Data) throws {
            let url = root.appendingPathComponent(path)
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: url)
        }
        func write(_ path: String, _ text: String) throws { try write(path, Data(text.utf8)) }
        try write(".gitignore", "*.log\n!keep.log\nbuild/\n")
        try write("a.txt", "x\r\n\rneedle\r\n")
        try write("latin1.txt", Data("needle caf".utf8) + Data([0xE9]))
        try write("evil.txt", String(repeating: "a", count: 5_000))
        try write("bin.dat", Data("needle\0binary".utf8))
        try write("big.txt", Data(repeating: 0x61, count: TextSearch.maxFileSize) + Data(" needle".utf8))
        try write("debug.log", "needle")
        try write("keep.log", Data([0xEF, 0xBB, 0xBF]) + Data("needle".utf8))
        try write("build/out.txt", "needle")
        try write("node_modules/pkg/i.js", "needle")
        try write("sub/.gitignore", "draft.md\n")
        try write("sub/draft.md", "needle")
        try write("sub/z.md", "needle")
        try write("many.txt", String(repeating: "needle\n", count: 5))
        try FileManager.default.createSymbolicLink(at: root.appendingPathComponent("link"),
                                                   withDestinationURL: root.appendingPathComponent("sub"))
        let matcher = try TextSearch.Matcher(query: "needle", matchCase: false, wholeWord: false, useRegex: false)
        func run(_ options: TextSearch.Options,
                 using other: TextSearch.Matcher? = nil) -> (TextSearch.Summary, [TextSearch.FileResult]) {
            var results: [TextSearch.FileResult] = []
            let summary = TextSearch.search(root: root, matcher: other ?? matcher, options: options,
                                            isCancelled: { false }) {
                results += $0
            }
            return (summary, results)
        }

        // Ignore rules on: binary, big, not UTF-8, ignored (incl. nested), node_modules and the symlinked folder are
        // skipped; folders first; lines break at the dominant separator only (CRLF here: the lone CR stays in line 2's
        // text); a BOM is dropped (as the editor does).
        let (summary, results) = run(TextSearch.Options())
        #expect(results.map(\.relativePath) == ["sub/z.md", "a.txt", "keep.log", "many.txt"])
        #expect(results.first { $0.relativePath == "a.txt" }?.matches
            == [TextSearch.LineMatch(line: 2, from: 1, to: 7, preview: "\rneedle", highlight: 1..<7)])
        #expect(results.first { $0.relativePath == "keep.log" }?.matches
            == [TextSearch.LineMatch(line: 1, from: 0, to: 6, preview: "needle", highlight: 0..<6)])
        #expect(summary == TextSearch.Summary(files: 4, matches: 8, limited: false))

        // Ignore rules off: the ignored files show, binary and big files still do not.
        var all = TextSearch.Options()
        all.useIgnore = false
        #expect(run(all).1.map(\.relativePath) == ["build/out.txt", "node_modules/pkg/i.js", "sub/draft.md",
                                                   "sub/z.md", "a.txt", "debug.log", "keep.log", "many.txt"])

        // Include and exclude globs on the relative path.
        var globbed = TextSearch.Options()
        globbed.include = SearchGlob("*.txt, *.md")
        globbed.exclude = SearchGlob("sub")
        #expect(run(globbed).1.map(\.relativePath) == ["a.txt", "many.txt"])

        // The cap: stops after `maxMatches`, reporting what it found.
        var capped = TextSearch.Options()
        capped.maxMatches = 3
        let (cappedSummary, cappedResults) = run(capped)
        #expect(cappedSummary == TextSearch.Summary(files: 3, matches: 3, limited: true))
        #expect(cappedResults.flatMap(\.matches).count == 3)

        // A regex timeout stops the run with an error.
        var evilOnly = TextSearch.Options()
        evilOnly.include = SearchGlob("evil.txt")
        let evil = try TextSearch.Matcher(query: "(a+)+b", matchCase: true, wholeWord: false, useRegex: true)
        #expect(run(evilOnly, using: evil).0.failure == .regexTimeout)
    }

    @Test func linesSplitAtTheEditorsOneSeparator() throws {
        func lines(_ text: String) -> [String] {
            TextSearch.lines(of: Data(text.utf8)[...]).map { String(decoding: $0, as: UTF8.self) }
        }
        // LF wins (2 lone LFs against 1 CRLF and 1 lone CR): the CRLF's "\r" and the lone CR stay in the lines.
        #expect(lines("a\nb\r\nc\rneedle\n") == ["a", "b\r", "c\rneedle", ""])
        let matcher = try TextSearch.Matcher(query: "needle", matchCase: true, wholeWord: false, useRegex: false)
        let found = try lines("a\nb\r\nc\rneedle\n").enumerated().flatMap {
            try matcher.matches(in: $0.element, number: $0.offset + 1)
        }
        #expect(found.map { [$0.line, $0.from, $0.to] } == [[3, 2, 8]])
        // CRLF and lone CR win in turn; a tie goes to LF; no break is one line.
        #expect(lines("a\r\nb\nc\r\n") == ["a", "b\nc", ""])
        #expect(lines("a\rb\r\nc\r") == ["a", "b", "\nc", ""])
        #expect(lines("a\r\nb\nc") == ["a\r", "b", "c"])
        #expect(lines("abc") == ["abc"])
    }

    @Test func aSymlinkedGitIgnoreIsNotRead() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("TextSearchTests-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: root) }
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try Data("*.txt\n".utf8).write(to: root.appendingPathComponent("rules"))
        try FileManager.default.createSymbolicLink(at: root.appendingPathComponent(".gitignore"),
                                                   withDestinationURL: root.appendingPathComponent("rules"))
        try Data("needle".utf8).write(to: root.appendingPathComponent("a.txt"))
        let matcher = try TextSearch.Matcher(query: "needle", matchCase: false, wholeWord: false, useRegex: false)
        var results: [TextSearch.FileResult] = []
        _ = TextSearch.search(root: root, matcher: matcher, options: TextSearch.Options(), isCancelled: { false }) {
            results += $0
        }
        #expect(results.map(\.relativePath) == ["a.txt"])
    }

    @Test func aSlowGitIgnoreRuleStopsTheRunWithAnError() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("TextSearchTests-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: root) }
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try Data("*a*a*a*a*a*a*a*a*b\n".utf8).write(to: root.appendingPathComponent(".gitignore"))
        try Data("needle".utf8).write(to: root.appendingPathComponent(String(repeating: "a", count: 200)))
        let matcher = try TextSearch.Matcher(query: "needle", matchCase: false, wholeWord: false, useRegex: false)
        let start = ContinuousClock.now
        let summary = TextSearch.search(root: root, matcher: matcher, options: TextSearch.Options(),
                                        isCancelled: { false }) { _ in }
        #expect(summary.failure == .patternTimeout)
        #expect(ContinuousClock.now - start < .seconds(5))
    }
}
