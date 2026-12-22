// The sidebar search's path filters: VS Code-style globs ("files to include" / "files to exclude") and .gitignore rules
// (mirror of App/Core/SearchGlob.swift). Paths are relative to the searched root, with "/" separators and no leading "/".
// Matching ignores case on Windows (as Git for Windows does with its core.ignorecase=true) and is case-sensitive elsewhere,
// as git is there.
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace FlyPad.Core.Search;

/// <summary>
/// The globs of one comma-separated field, compiled once per search run. <c>*</c> and <c>?</c> stay inside one path
/// segment, <c>**</c> spans segments, <c>{a,b}</c> is either, <c>[...]</c> a character class (<c>[!...]</c> negated). As
/// in VS Code's search, a pattern gets "**/" in front (so it matches at any depth) unless it starts with "**" or "./"
/// (anchored to the root, the "./" dropped); a leading "/" is dropped; a pattern matching a folder also matches everything
/// under it. A pattern that does not compile (e.g. "[z-a]") matches nothing.
/// </summary>
public sealed class SearchGlob
{
    /// <summary>One per pattern; null for a pattern that does not compile.</summary>
    private readonly Regex?[] _regexes;

    public SearchGlob(string field)
    {
        var regexes = new List<Regex?>();
        foreach (var raw in SplitOutsideBraces(field))
        {
            var pattern = raw.Trim(' ', '\t');
            var rooted = pattern.StartsWith("./", StringComparison.Ordinal);
            while (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
            pattern = pattern.TrimStart('/').TrimEnd('/');
            if (pattern.Length == 0) continue;
            var anyDepth = rooted || pattern.StartsWith("**", StringComparison.Ordinal) ? "" : "(?:.*/)?";
            regexes.Add(GlobRegex.Compile("^" + anyDepth + GlobRegex.Translate(pattern, braces: true) + "(?:/.*)?$"));
        }
        _regexes = [.. regexes];
    }

    /// <summary>True when the field holds no pattern (it filters nothing). A field of invalid patterns is not empty.</summary>
    public bool IsEmpty => _regexes.Length == 0;

    /// <summary>
    /// True when a pattern matches <paramref name="path"/> or a folder above it. Throws
    /// <see cref="RegexMatchTimeoutException"/> once the path's checks together run past
    /// <see cref="TextSearch.RegexLineTimeout"/> from <paramref name="started"/> (a <see cref="Stopwatch"/> timestamp; now
    /// when null), and <see cref="OperationCanceledException"/> once <paramref name="cancellation"/> is cancelled (both
    /// checked between patterns).
    /// </summary>
    public bool Matches(string path, long? started = null, CancellationToken cancellation = default)
    {
        var since = started ?? Stopwatch.GetTimestamp();
        foreach (var regex in _regexes)
        {
            if (regex is null) continue;
            GlobRegex.CheckBudget(regex, path, since, cancellation);
            if (regex.IsMatch(path)) return true;
        }
        return false;
    }

    /// <summary>The field's patterns: split at commas outside <c>{...}</c> and <c>[...]</c>.</summary>
    private static List<string> SplitOutsideBraces(string field)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var braces = 0;
        var inClass = false;
        foreach (var c in field)
        {
            switch (c)
            {
                case '[' when !inClass: inClass = true; break;
                case ']' when inClass: inClass = false; break;
                case '{' when !inClass: braces++; break;
                case '}' when !inClass && braces > 0: braces--; break;
                case ',' when !inClass && braces == 0:
                    parts.Add(current.ToString());
                    current.Clear();
                    continue;
            }
            current.Append(c);
        }
        parts.Add(current.ToString());
        return parts;
    }
}

/// <summary>
/// The rules of one .gitignore file, scoped to its folder. Blank lines and "#" comments are skipped; trailing spaces are
/// trimmed (unless escaped); <c>\#</c> and <c>\!</c> start a literal; <c>!</c> negates; a trailing "/" matches folders
/// only; a pattern with a "/" at its start or middle is anchored to the file's folder, one without matches at any depth
/// under it. Within a file and across files (parent to child) the last matching rule wins.
/// </summary>
public sealed class GitIgnore
{
    private sealed record Rule(Regex Regex, bool Negated, bool DirectoryOnly);

    /// <summary>
    /// A .gitignore (from an opened, untrusted folder) keeps at most this many rules, its first ones; the lines after them
    /// are ignored. Every path is matched against each rule in scope, so a file of millions of rules would slow the walk to a
    /// crawl (the per-path time limit then stops it) and hold millions of regexes.
    /// </summary>
    public const int MaxRules = 10_000;

    private readonly Rule[] _rules;

    /// <summary>The rules of the .gitignore in <paramref name="base"/> (relative to the root, "" for the root) holding <paramref name="contents"/>.</summary>
    public GitIgnore(string contents, string @base)
    {
        Base = @base;
        // Lines split at LF only, a trailing CR dropped (ParseRule), as git does.
        _rules = [.. contents.Split('\n').Select(ParseRule).OfType<Rule>().Take(MaxRules)];
    }

    /// <summary>The file's folder relative to the root ("" for the root).</summary>
    public string Base { get; }

    /// <summary>
    /// True when the rule that matches <paramref name="path"/> last says ignored, false when it re-includes it, null when no
    /// rule of this file matches (or <paramref name="path"/> is not under <see cref="Base"/>). Only the path itself is
    /// matched: the walker never enters an ignored folder, so nothing under it can be re-included. Throws
    /// <see cref="RegexMatchTimeoutException"/> once the path's checks together run past
    /// <see cref="TextSearch.RegexLineTimeout"/> from <paramref name="started"/> (a <see cref="Stopwatch"/> timestamp; now
    /// when null), and <see cref="OperationCanceledException"/> once <paramref name="cancellation"/> is cancelled (both
    /// checked between rules).
    /// </summary>
    public bool? Match(string path, bool isDirectory, long? started = null, CancellationToken cancellation = default)
    {
        var since = started ?? Stopwatch.GetTimestamp();
        string local;
        if (Base.Length == 0)
        {
            local = path;
        }
        else
        {
            if (!path.StartsWith(Base + "/", StringComparison.Ordinal)) return null;
            local = path[(Base.Length + 1)..];
        }
        for (var i = _rules.Length - 1; i >= 0; i--)
        {
            var rule = _rules[i];
            if (!isDirectory && rule.DirectoryOnly) continue;
            GlobRegex.CheckBudget(rule.Regex, local, since, cancellation);
            if (rule.Regex.IsMatch(local)) return !rule.Negated;
        }
        return null;
    }

    /// <summary>
    /// True when the .gitignore files in scope (parent to child) ignore <paramref name="path"/>: the deepest file with a
    /// matching rule decides. Throws like <see cref="Match"/>, with one time limit for all the files' rules together.
    /// </summary>
    public static bool IsIgnored(string path, bool isDirectory, IReadOnlyList<GitIgnore> stack, long? started = null,
        CancellationToken cancellation = default)
    {
        var since = started ?? Stopwatch.GetTimestamp();
        for (var i = stack.Count - 1; i >= 0; i--)
            if (stack[i].Match(path, isDirectory, since, cancellation) is { } ignored) return ignored;
        return false;
    }

    private static Rule? ParseRule(string rawLine)
    {
        var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
        // Trailing spaces go, unless the last one is escaped ("\ ").
        while (line.EndsWith(' ') && !line.EndsWith("\\ ", StringComparison.Ordinal)) line = line[..^1];
        if (line.Length == 0 || line.StartsWith('#')) return null;
        var negated = false;
        if (line.StartsWith('!'))
        {
            negated = true;
            line = line[1..];
        }
        else if (line.StartsWith("\\#", StringComparison.Ordinal) || line.StartsWith("\\!", StringComparison.Ordinal))
        {
            line = line[1..];
        }
        var directoryOnly = false;
        if (line.EndsWith('/'))
        {
            directoryOnly = true;
            line = line.TrimEnd('/');
        }
        if (line.Length == 0) return null;
        var anchored = line.Contains('/', StringComparison.Ordinal);
        line = line.TrimStart('/');
        if (line.Length == 0) return null;
        var regex = GlobRegex.Compile("^" + (anchored ? "" : "(?:.*/)?") + GlobRegex.Translate(line, braces: false) + "$");
        return regex is null ? null : new Rule(regex, negated, directoryOnly);
    }
}

/// <summary>
/// Glob to .NET regex (the body, no anchors). A "**" segment spans folders ("**/" also matches none, a trailing "**"
/// everything below); other <c>*</c> and <c>?</c> stay in one segment; <c>\x</c> is a literal x; <c>[...]</c> a class
/// (<c>!</c> or <c>^</c> negates); <c>{a,b}</c> alternatives when <c>braces</c> (gitignore has none).
/// </summary>
public static class GlobRegex
{
    /// <summary>
    /// The regex of a translated glob, or null when it does not compile. A glob or .gitignore rule (from an opened,
    /// untrusted folder) can backtrack for ages: a match past <see cref="TextSearch.RegexLineTimeout"/> throws
    /// <see cref="RegexMatchTimeoutException"/> (the search's <c>PatternTimeout</c>). Case is ignored on Windows only.
    /// </summary>
    internal static Regex? Compile(string pattern)
    {
        var options = OperatingSystem.IsWindows() ? RegexOptions.CultureInvariant | RegexOptions.IgnoreCase : RegexOptions.CultureInvariant;
        try
        {
            return new Regex(pattern, options, TextSearch.RegexLineTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Before one more regex runs on <paramref name="path"/>: throws <see cref="OperationCanceledException"/> once
    /// <paramref name="cancellation"/> is cancelled, and <see cref="RegexMatchTimeoutException"/> once
    /// <see cref="TextSearch.RegexLineTimeout"/> has passed since <paramref name="started"/>. .NET's time limit is per
    /// match: this one covers all the globs and .gitignore rules a path is checked against.
    /// </summary>
    internal static void CheckBudget(Regex regex, string path, long started, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(started) >= TextSearch.RegexLineTimeout)
            throw new RegexMatchTimeoutException(path, regex.ToString(), TextSearch.RegexLineTimeout);
    }

    public static string Translate(string glob, bool braces)
    {
        var result = new StringBuilder();
        var depth = 0;
        var i = 0;
        while (i < glob.Length)
        {
            var c = glob[i];
            switch (c)
            {
                case '*':
                {
                    var end = i;
                    while (end < glob.Length && glob[end] == '*') end++;
                    var wholeSegment = end - i == 2 && (i == 0 || glob[i - 1] == '/') && (end == glob.Length || glob[end] == '/');
                    if (wholeSegment && end == glob.Length)
                    {
                        result.Append(".*");
                    }
                    else if (wholeSegment)
                    {
                        result.Append("(?:.*/)?");
                        end++;
                    }
                    else
                    {
                        result.Append("[^/]*");
                    }
                    i = end;
                    continue;
                }
                case '?':
                    result.Append("[^/]");
                    break;
                case '\\' when i + 1 < glob.Length:
                    i++;
                    result.Append(Regex.Escape(glob[i].ToString()));
                    break;
                case '[':
                    if (ClassEnd(glob, i) is { } close)
                    {
                        result.Append(CharacterClass(glob[(i + 1)..close]));
                        i = close;
                    }
                    else
                    {
                        result.Append("\\[");
                    }
                    break;
                case '{' when braces:
                    depth++;
                    result.Append("(?:");
                    break;
                case '}' when braces && depth > 0:
                    depth--;
                    result.Append(')');
                    break;
                case ',' when braces && depth > 0:
                    result.Append('|');
                    break;
                default:
                    result.Append(Regex.Escape(c.ToString()));
                    break;
            }
            i++;
        }
        result.Append(')', depth);
        return result.ToString();
    }

    /// <summary>The index of the "]" closing the class opened at <paramref name="start"/> (a "]" right after "[", "[!" or "[^" is literal).</summary>
    private static int? ClassEnd(string glob, int start)
    {
        var i = start + 1;
        if (i < glob.Length && (glob[i] == '!' || glob[i] == '^')) i++;
        if (i < glob.Length && glob[i] == ']') i++;
        while (i < glob.Length)
        {
            if (glob[i] == ']') return i;
            i++;
        }
        return null;
    }

    /// <summary>
    /// The class's regex. Every character but "-" and ASCII letters and digits is written as <c>\uXXXX</c>: .NET refuses a
    /// "\" before a word character it does not know (such as "\_"), where ICU takes it as the literal.
    /// </summary>
    private static string CharacterClass(string body)
    {
        var result = new StringBuilder("[");
        var rest = body.AsSpan();
        if (rest.Length > 0 && (rest[0] == '!' || rest[0] == '^'))
        {
            result.Append("^/");
            rest = rest[1..];
        }
        foreach (var c in rest)
        {
            if (c == '-' || char.IsAsciiLetterOrDigit(c)) result.Append(c);
            else result.Append("\\u").Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
        }
        return result.Append(']').ToString();
    }
}
