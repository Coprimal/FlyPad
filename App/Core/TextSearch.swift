// The sidebar search: a line matcher and the walk over a root folder. Pure Foundation (compiled into the test target):
// the caller runs `search` off the main thread and appends the batches it reports.
import Foundation

/// Text search in the files under a root folder, line by line. Files are read like the editor reads them: valid UTF-8
/// only, a leading BOM dropped, lines broken at the one line separator the editor picks for the file (`lines(of:)`), so
/// lines (1-based) and columns (UTF-16 units of the line) match the editor's `doc.line(n)`.
enum TextSearch {
    /// Files larger than this are skipped.
    static let maxFileSize = 2 * 1024 * 1024
    /// A NUL byte in this many first bytes marks a binary file (skipped).
    static let binaryProbe = 8 * 1024
    /// The length of a match's preview, in UTF-16 units (about: it never cuts a character).
    static let previewLength = 250
    /// Only this many first UTF-16 units of a line are matched (a longer line, e.g. minified code, is matched as if it
    /// ended there), in every mode, so a regex's work per line stays bounded.
    static let maxLineLength = 10_000
    /// A regex that runs longer than this on one line stops the run with `Failure.regexTimeout` (like .NET's match
    /// timeout).
    static let regexLineTimeout = Duration.milliseconds(250)
    /// Names skipped while the ignore rules are on, besides the .gitignore files' rules.
    static let ignoredNames = FileTree.hiddenNames.union(["node_modules"])

    /// Why a search cannot run.
    enum Failure: Error, Equatable, Sendable {
        /// The query is not a valid regular expression (the message says why).
        case invalidRegex(String)
        /// The regex ran past `regexLineTimeout` on one line.
        case regexTimeout
        /// A file pattern (include / exclude) or a .gitignore rule ran past `regexLineTimeout` on one path.
        case patternTimeout
    }

    /// One match: its line, its UTF-16 columns `from..<to` in the line, and a preview of the line around it with the
    /// match's range in the preview.
    struct LineMatch: Equatable, Sendable {
        var line: Int
        var from: Int
        var to: Int
        var preview: String
        var highlight: Range<Int>
    }

    /// The matches of one file, in line order.
    struct FileResult: Equatable, Sendable {
        var path: String
        /// `path` relative to the root, with "/" separators.
        var relativePath: String
        var matches: [LineMatch]
    }

    /// What the walk skips. `include` and `exclude` match the path relative to the root.
    struct Options: Sendable {
        /// Skip `ignoredNames` and what the .gitignore files (root and nested) ignore.
        var useIgnore = true
        var include = SearchGlob("")
        var exclude = SearchGlob("")
        /// The walk stops after this many matches (`Summary.limited`).
        var maxMatches = 10_000
    }

    /// A finished (or stopped) walk's totals.
    struct Summary: Equatable, Sendable {
        var files = 0
        var matches = 0
        /// The walk stopped at `Options.maxMatches`.
        var limited = false
        /// The walk stopped on this error (what it found before is reported).
        var failure: Failure?
    }

    /// The query compiled once per run: literal or regular expression, case-sensitive or not, whole word or not. A
    /// regular expression matches within one line.
    struct Matcher: Sendable {
        private let regex: NSRegularExpression
        /// A user regex can backtrack for ages: it runs with a deadline and cancellation checks (a literal cannot).
        private let guarded: Bool

        init(query: String, matchCase: Bool, wholeWord: Bool, useRegex: Bool) throws {
            guarded = useRegex
            var pattern = useRegex ? query : NSRegularExpression.escapedPattern(for: query)
            if wholeWord { pattern = "\\b(?:" + pattern + ")\\b" }
            do {
                regex = try NSRegularExpression(pattern: pattern, options: matchCase ? [] : [.caseInsensitive])
            } catch {
                throw Failure.invalidRegex(error.localizedDescription)
            }
        }

        /// The non-empty matches in `line` (no line separator in it) within its first `maxLineLength` units, numbered
        /// `number`: at most `limit` + 1 of them (one more tells the caller its limit was passed). A regex query throws
        /// `Failure.regexTimeout` past `regexLineTimeout`, and `CancellationError` as soon as `isCancelled` says so.
        func matches(in line: String, number: Int, limit: Int = .max,
                     isCancelled: () -> Bool = { false }) throws -> [LineMatch] {
            let text = line as NSString
            var length = min(text.length, maxLineLength)
            // Never cut a surrogate pair in two.
            if length < text.length, length > 0, UTF16.isLeadSurrogate(text.character(at: length - 1)) { length -= 1 }
            let deadline = guarded ? ContinuousClock.now + regexLineTimeout : nil
            var failure: Error?
            var found: [LineMatch] = []
            regex.enumerateMatches(in: line, options: guarded ? .reportProgress : [],
                                   range: NSRange(location: 0, length: length)) { match, _, stop in
                guard let range = match?.range else {
                    // A progress call (regex only): the match is still running.
                    if isCancelled() {
                        failure = CancellationError()
                    } else if let deadline, ContinuousClock.now >= deadline {
                        failure = Failure.regexTimeout
                    }
                    if failure != nil { stop.pointee = true }
                    return
                }
                guard range.length > 0 else { return }
                let (preview, highlight) = TextSearch.preview(of: text, around: range)
                found.append(LineMatch(line: number, from: range.location, to: NSMaxRange(range), preview: preview,
                                       highlight: highlight))
                if found.count > limit { stop.pointee = true }
            }
            if let failure { throw failure }
            return found
        }
    }

    /// Searches the files under `root` in the tree's order (depth first, folders first, then names in Finder order),
    /// never entering a symlinked folder and skipping binary files, files that are not valid UTF-8 and files over
    /// `maxFileSize`. Reports the files with matches in batches through `onBatch` (on the calling thread): the first one
    /// at once, then at most every 100 ms or 20 files. Stops at `options.maxMatches` or on a regex or pattern timeout
    /// (`Summary.failure`; the file being searched is dropped) after reporting what it found, or when `isCancelled` says
    /// so (checked per file, per line and while a regex or pattern runs; nothing more is reported).
    static func search(root: URL, matcher: Matcher, options: Options, isCancelled: () -> Bool = { Task.isCancelled },
                       onBatch: ([FileResult]) -> Void) -> Summary {
        var summary = Summary()
        var pending: [FileResult] = []
        var lastFlush = ContinuousClock.now
        var stopped = false
        var cancelled = false

        func flush() {
            if !pending.isEmpty { onBatch(pending) }
            pending = []
            lastFlush = .now
        }

        func searchFile(_ url: URL, relativePath: String, size: Int) {
            // The editor's own check (DocumentIO): not valid UTF-8 means it cannot open the file.
            guard size <= maxFileSize, let data = try? Data(contentsOf: url), data.count <= maxFileSize,
                  !data.prefix(binaryProbe).contains(0), String(data: data, encoding: .utf8) != nil else { return }
            // Foundation's UTF-8 decoding (the editor's) drops a leading BOM, so line 1's columns start after it.
            let bom: [UInt8] = [0xEF, 0xBB, 0xBF]
            let text = data.starts(with: bom) ? data.dropFirst(bom.count) : data[...]
            var found: [LineMatch] = []
            for (index, bytes) in lines(of: text).enumerated() {
                if isCancelled() {
                    cancelled = true
                    stopped = true
                    return
                }
                let line = String(decoding: bytes, as: UTF8.self)
                let room = options.maxMatches - summary.matches - found.count
                let matches: [LineMatch]
                do {
                    matches = try matcher.matches(in: line, number: index + 1, limit: room, isCancelled: isCancelled)
                } catch let failure as Failure {
                    summary.failure = failure
                    stopped = true
                    return
                } catch {
                    cancelled = true
                    stopped = true
                    return
                }
                if matches.count > room {
                    found += matches.prefix(room)
                    summary.limited = true
                    stopped = true
                    break
                }
                found += matches
            }
            guard !found.isEmpty else { return }
            summary.files += 1
            summary.matches += found.count
            pending.append(FileResult(path: url.path, relativePath: relativePath, matches: found))
            if summary.files == 1 || pending.count >= 20 || ContinuousClock.now - lastFlush >= .milliseconds(100) {
                flush()
            }
        }

        func walk(_ folder: URL, relativePath: String, ignores: [GitIgnore]) {
            var ignores = ignores
            if options.useIgnore, let text = gitIgnoreText(in: folder) {
                ignores.append(GitIgnore(contents: text, base: relativePath))
            }
            for (entry, url, size) in listing(of: folder) {
                if stopped { return }
                if isCancelled() {
                    cancelled = true
                    stopped = true
                    return
                }
                // A match found earlier is not held back while many files without one are walked.
                if !pending.isEmpty && ContinuousClock.now - lastFlush >= .milliseconds(100) { flush() }
                let path = relativePath.isEmpty ? entry.name : relativePath + "/" + entry.name
                do {
                    if options.useIgnore, try ignoredNames.contains(entry.name)
                        || GitIgnore.isIgnored(path, isDirectory: entry.isDirectory, by: ignores,
                                               isCancelled: isCancelled) { continue }
                    if try options.exclude.matches(path, isCancelled: isCancelled) { continue }
                    if entry.isDirectory {
                        walk(url, relativePath: path, ignores: ignores)
                    } else if try options.include.isEmpty || options.include.matches(path, isCancelled: isCancelled) {
                        searchFile(url, relativePath: path, size: size)
                    }
                } catch let failure as Failure {
                    summary.failure = failure
                    stopped = true
                    return
                } catch {
                    cancelled = true
                    stopped = true
                    return
                }
            }
        }

        walk(root.standardizedFileURL, relativePath: "", ignores: [])
        if !cancelled { flush() }
        return summary
    }

    // MARK: - Helpers

    /// `text`'s lines as the editor splits them (editor/src/code.ts `detectLineBreak`): the one line separator the text
    /// uses most (CRLF, lone LF or lone CR; a tie goes to LF), the whole text when it has none, without the separators.
    /// Other breaks stay in the line's text (e.g. the "\r" of a CRLF when LF wins), as the editor shows them. CR and LF
    /// bytes never occur inside a UTF-8 sequence, so they are counted on the bytes and each line decodes on its own.
    static func lines(of text: Data.SubSequence) -> [Data.SubSequence] {
        var crlf = 0, lf = 0, cr = 0
        var index = text.startIndex
        while index < text.endIndex {
            if text[index] == 0x0A {
                lf += 1
            } else if text[index] == 0x0D {
                if index + 1 < text.endIndex, text[index + 1] == 0x0A {
                    crlf += 1
                    index += 1
                } else {
                    cr += 1
                }
            }
            index += 1
        }
        guard crlf + lf + cr > 0 else { return [text] }
        let separator: [UInt8] = lf >= crlf && lf >= cr ? [0x0A] : crlf >= cr ? [0x0D, 0x0A] : [0x0D]
        var lines: [Data.SubSequence] = []
        var start = text.startIndex
        index = start
        while index < text.endIndex {
            if text[index] == separator[0], text[index...].starts(with: separator) {
                lines.append(text[start..<index])
                index += separator.count
                start = index
            } else {
                index += 1
            }
        }
        lines.append(text[start..<text.endIndex])
        return lines
    }

    /// The text of `folder`'s .gitignore, valid UTF-8, read only when it is a regular file of at most `maxFileSize` and
    /// not a symlink (git 2.32+ ignores an in-tree symlinked one too): an opened, untrusted folder may hold one that is a
    /// FIFO or a symlink to a device, whose read would block or never end.
    private static func gitIgnoreText(in folder: URL) -> String? {
        let url = folder.appendingPathComponent(".gitignore")
        guard let values = try? url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey]),
              values.isRegularFile == true, values.isSymbolicLink != true, (values.fileSize ?? 0) <= maxFileSize,
              let data = try? Data(contentsOf: url), data.count <= maxFileSize else { return nil }
        return String(data: data, encoding: .utf8)
    }

    /// `folder`'s folders and regular files in the tree's order, with each file's size. A symlink counts as the regular
    /// file it points to; symlinked folders and other entries (pipes, sockets, devices) are left out.
    private static func listing(of folder: URL) -> [(FileTree.Entry, URL, Int)] {
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey]
        guard let urls = try? FileManager.default.contentsOfDirectory(at: folder,
                                                                      includingPropertiesForKeys: Array(keys))
        else { return [] }
        let entries: [(FileTree.Entry, URL, Int)] = urls.compactMap { url in
            guard var values = try? url.resourceValues(forKeys: keys) else { return nil }
            if values.isSymbolicLink == true {
                guard let target = try? url.resolvingSymlinksInPath().resourceValues(forKeys: keys),
                      target.isRegularFile == true else { return nil }
                values = target
            }
            let name = url.lastPathComponent
            if values.isDirectory == true { return (FileTree.Entry(name: name, isDirectory: true), url, 0) }
            guard values.isRegularFile == true else { return nil }
            return (FileTree.Entry(name: name, isDirectory: false), url, values.fileSize ?? 0)
        }
        return entries.sorted { FileTree.inOrder($0.0, $1.0) }
    }

    /// About `previewLength` units of `line` around `match` (whole characters), and the match's range in it (clamped
    /// to the preview when the match is longer).
    static func preview(of line: NSString, around match: NSRange) -> (String, Range<Int>) {
        guard line.length > previewLength else {
            return (line as String, match.location..<NSMaxRange(match))
        }
        var start = max(0, match.location - max(0, (previewLength - match.length) / 2))
        let end = min(line.length, start + previewLength)
        start = max(0, end - previewLength)
        let window = line.rangeOfComposedCharacterSequences(for: NSRange(location: start, length: end - start))
        let from = max(match.location, window.location) - window.location
        let to = min(NSMaxRange(match), NSMaxRange(window)) - window.location
        return (line.substring(with: window), from..<max(from, to))
    }
}
