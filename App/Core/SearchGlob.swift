// The sidebar search's path filters: VS Code-style globs ("files to include" / "files to exclude") and .gitignore
// rules. Pure Foundation (compiled into the test target). Paths are relative to the searched root, with "/" separators
// and no leading "/". Matching is case-sensitive, as in VS Code and git.
import Foundation

/// The globs of one comma-separated field, compiled once per search run. `*` and `?` stay inside one path segment,
/// `**` spans segments, `{a,b}` is either, `[...]` a character class (`[!...]` negated). As in VS Code's search, a
/// pattern gets "**/" in front (so it matches at any depth) unless it starts with "**" or "./" (anchored to the root,
/// the "./" dropped); a leading "/" is dropped; a pattern matching a folder also matches everything under it. A pattern
/// that does not compile (e.g. "[z-a]") matches nothing.
struct SearchGlob: Sendable {
    /// One per pattern; nil for a pattern that does not compile.
    private let regexes: [NSRegularExpression?]

    /// True when the field holds no pattern (it filters nothing). A field of invalid patterns is not empty.
    var isEmpty: Bool { regexes.isEmpty }

    init(_ field: String) {
        regexes = Self.splitOutsideBraces(field).compactMap { raw -> NSRegularExpression?? in
            var pattern = raw.trimmingCharacters(in: .whitespaces)
            let rooted = pattern.hasPrefix("./")
            while pattern.hasPrefix("./") { pattern.removeFirst(2) }
            while pattern.hasPrefix("/") { pattern.removeFirst() }
            while pattern.hasSuffix("/") { pattern.removeLast() }
            guard !pattern.isEmpty else { return nil }
            let anyDepth = rooted || pattern.hasPrefix("**") ? "" : "(?:.*/)?"
            let body = GlobRegex.translate(pattern, braces: true)
            return .some(try? NSRegularExpression(pattern: "^" + anyDepth + body + "(?:/.*)?$"))
        }
    }

    /// True when a pattern matches `path` or a folder above it. Throws like `GlobRegex.matches`.
    func matches(_ path: String, isCancelled: () -> Bool = { false }) throws -> Bool {
        try regexes.contains { regex in
            try regex.map { try GlobRegex.matches($0, path, isCancelled: isCancelled) } ?? false
        }
    }

    /// The field's patterns: split at commas outside `{...}` and `[...]`.
    private static func splitOutsideBraces(_ field: String) -> [String] {
        var parts: [String] = []
        var current = ""
        var braces = 0
        var inClass = false
        for char in field {
            switch char {
            case "[" where !inClass: inClass = true
            case "]" where inClass: inClass = false
            case "{" where !inClass: braces += 1
            case "}" where !inClass && braces > 0: braces -= 1
            case "," where !inClass && braces == 0:
                parts.append(current)
                current = ""
                continue
            default: break
            }
            current.append(char)
        }
        parts.append(current)
        return parts
    }
}

/// The rules of one .gitignore file, scoped to its folder. Blank lines and "#" comments are skipped; trailing spaces
/// are trimmed (unless escaped); `\#` and `\!` start a literal; `!` negates; a trailing "/" matches folders only; a
/// pattern with a "/" at its start or middle is anchored to the file's folder, one without matches at any depth under
/// it. Within a file and across files (parent to child) the last matching rule wins.
struct GitIgnore: Sendable {
    private struct Rule: Sendable {
        var regex: NSRegularExpression
        var negated: Bool
        var directoryOnly: Bool
    }

    /// The file's folder relative to the root ("" for the root).
    let base: String
    private let rules: [Rule]

    /// The rules of the .gitignore in `base` (relative to the root, "" for the root) holding `contents`.
    init(contents: String, base: String) {
        self.base = base
        // Lines split at LF only, a trailing CR dropped (`rule`), as git does: "\r\n" is one Character, so the split is on
        // unicode scalars.
        rules = contents.unicodeScalars.split(separator: "\n", omittingEmptySubsequences: false)
            .compactMap { Self.rule(String($0)) }
    }

    /// True when the rule that matches `path` last says ignored, false when it re-includes it, nil when no rule of this
    /// file matches (or `path` is not under `base`). Only `path` itself is matched: the walker never enters an ignored
    /// folder, so nothing under it can be re-included. Throws like `GlobRegex.matches`.
    func match(_ path: String, isDirectory: Bool, isCancelled: () -> Bool = { false }) throws -> Bool? {
        let local: String
        if base.isEmpty {
            local = path
        } else {
            guard path.hasPrefix(base + "/") else { return nil }
            local = String(path.dropFirst(base.count + 1))
        }
        for rule in rules.reversed() where isDirectory || !rule.directoryOnly {
            if try GlobRegex.matches(rule.regex, local, isCancelled: isCancelled) { return !rule.negated }
        }
        return nil
    }

    /// True when the .gitignore files in scope (parent to child) ignore `path`: the deepest file with a matching rule
    /// decides. Throws like `GlobRegex.matches`.
    static func isIgnored(_ path: String, isDirectory: Bool, by stack: [GitIgnore],
                          isCancelled: () -> Bool = { false }) throws -> Bool {
        for file in stack.reversed() {
            if let ignored = try file.match(path, isDirectory: isDirectory, isCancelled: isCancelled) { return ignored }
        }
        return false
    }

    private static func rule(_ rawLine: String) -> Rule? {
        var line = rawLine
        if line.hasSuffix("\r") { line.removeLast() }
        // Trailing spaces go, unless the last one is escaped ("\ ").
        while line.hasSuffix(" ") && !line.hasSuffix("\\ ") { line.removeLast() }
        guard !line.isEmpty, !line.hasPrefix("#") else { return nil }
        var negated = false
        if line.hasPrefix("!") {
            negated = true
            line.removeFirst()
        } else if line.hasPrefix("\\#") || line.hasPrefix("\\!") {
            line.removeFirst()
        }
        var directoryOnly = false
        if line.hasSuffix("/") {
            directoryOnly = true
            while line.hasSuffix("/") { line.removeLast() }
        }
        guard !line.isEmpty else { return nil }
        let anchored = line.contains("/")
        while line.hasPrefix("/") { line.removeFirst() }
        guard !line.isEmpty else { return nil }
        let pattern = "^" + (anchored ? "" : "(?:.*/)?") + GlobRegex.translate(line, braces: false) + "$"
        guard let regex = try? NSRegularExpression(pattern: pattern) else { return nil }
        return Rule(regex: regex, negated: negated, directoryOnly: directoryOnly)
    }
}

/// Glob to ICU regex (the body, no anchors). A "**" segment spans folders ("**/" also matches none, a trailing "**"
/// everything below); other `*` and `?` stay in one segment; `\x` is a literal x; `[...]` a class (`!` or `^` negates);
/// `{a,b}` alternatives when `braces` (gitignore has none).
enum GlobRegex {
    /// True when `regex` matches `path`. A glob or .gitignore rule (from an opened, untrusted folder) can backtrack for
    /// ages: past `TextSearch.regexLineTimeout` it throws `TextSearch.Failure.patternTimeout`, and `CancellationError`
    /// as soon as `isCancelled` says so.
    static func matches(_ regex: NSRegularExpression, _ path: String, isCancelled: () -> Bool) throws -> Bool {
        let deadline = ContinuousClock.now + TextSearch.regexLineTimeout
        var found = false
        var failure: Error?
        regex.enumerateMatches(in: path, options: .reportProgress, range: NSRange(path.startIndex..., in: path)) {
            match, _, stop in
            if match != nil {
                found = true
            } else if isCancelled() {
                // A progress call: the match is still running.
                failure = CancellationError()
            } else if ContinuousClock.now >= deadline {
                failure = TextSearch.Failure.patternTimeout
            } else {
                return
            }
            stop.pointee = true
        }
        if let failure { throw failure }
        return found
    }

    static func translate(_ glob: String, braces: Bool) -> String {
        let chars = Array(glob)
        var out = ""
        var depth = 0
        var i = 0
        while i < chars.count {
            let char = chars[i]
            switch char {
            case "*":
                var end = i
                while end < chars.count && chars[end] == "*" { end += 1 }
                let wholeSegment = end - i == 2 && (i == 0 || chars[i - 1] == "/")
                    && (end == chars.count || chars[end] == "/")
                if wholeSegment && end == chars.count {
                    out += ".*"
                } else if wholeSegment {
                    out += "(?:.*/)?"
                    end += 1
                } else {
                    out += "[^/]*"
                }
                i = end
                continue
            case "?":
                out += "[^/]"
            case "\\" where i + 1 < chars.count:
                i += 1
                out += NSRegularExpression.escapedPattern(for: String(chars[i]))
            case "[":
                if let close = classEnd(chars, from: i) {
                    out += characterClass(Array(chars[(i + 1)..<close]))
                    i = close
                } else {
                    out += "\\["
                }
            case "{" where braces:
                depth += 1
                out += "(?:"
            case "}" where braces && depth > 0:
                depth -= 1
                out += ")"
            case "," where braces && depth > 0:
                out += "|"
            default:
                out += NSRegularExpression.escapedPattern(for: String(char))
            }
            i += 1
        }
        out += String(repeating: ")", count: depth)
        return out
    }

    /// The index of the "]" closing the class opened at `start` (a "]" right after "[", "[!" or "[^" is literal).
    private static func classEnd(_ chars: [Character], from start: Int) -> Int? {
        var i = start + 1
        if i < chars.count && (chars[i] == "!" || chars[i] == "^") { i += 1 }
        if i < chars.count && chars[i] == "]" { i += 1 }
        while i < chars.count {
            if chars[i] == "]" { return i }
            i += 1
        }
        return nil
    }

    private static func characterClass(_ body: [Character]) -> String {
        var out = "["
        var rest = body[...]
        if let first = rest.first, first == "!" || first == "^" {
            out += "^/"
            rest = rest.dropFirst()
        }
        for char in rest {
            out += char == "-" || char.isLetter || char.isNumber ? String(char) : "\\" + String(char)
        }
        return out + "]"
    }
}
