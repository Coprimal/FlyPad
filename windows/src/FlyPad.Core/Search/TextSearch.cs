// The sidebar search: a line matcher and the walk over a root folder (mirror of App/Core/TextSearch.swift). The caller
// runs Search off the UI thread and appends the batches it reports.
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using FlyPad.Core.Explorer;

namespace FlyPad.Core.Search;

/// <summary>
/// Text search in the files under a root folder, line by line. Files are read like the editor reads them: valid UTF-8 only,
/// a leading BOM dropped (<see cref="TextFile.Decode"/>), lines broken at the one line separator the editor picks for the
/// file (<see cref="Lines"/>), so lines (1-based) and columns (UTF-16 units of the line) match the editor's
/// <c>doc.line(n)</c>.
/// </summary>
public static class TextSearch
{
    /// <summary>Files larger than this are skipped.</summary>
    public const int MaxFileSize = 2 * 1024 * 1024;

    /// <summary>A NUL byte in this many first bytes marks a binary file (skipped).</summary>
    public const int BinaryProbe = 8 * 1024;

    /// <summary>The length of a match's preview, in UTF-16 units (about: it never cuts a surrogate pair).</summary>
    public const int PreviewLength = 250;

    /// <summary>
    /// Only this many first UTF-16 units of a line are matched (a longer line, e.g. minified code, is matched as if it ended
    /// there), in every mode, so a regex's work per line stays bounded.
    /// </summary>
    public const int MaxLineLength = 10_000;

    /// <summary>
    /// A regex that runs longer than this on one line stops the run with <see cref="Failure.RegexTimeout"/>; the globs and
    /// .gitignore rules that together run longer than this on one path with <see cref="Failure.PatternTimeout"/>.
    /// </summary>
    public static readonly TimeSpan RegexLineTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Names skipped while the ignore rules are on, besides the .gitignore files' rules.</summary>
    public static readonly IReadOnlySet<string> IgnoredNames =
        new HashSet<string>([.. FileTree.HiddenNames, "node_modules"], StringComparer.Ordinal);

    /// <summary>A file's batch goes out at the latest this long after the previous one.</summary>
    private static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(100);

    private const int BatchFiles = 20;

    /// <summary>Every entry: dotfiles and hidden or system entries too.</summary>
    private static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    /// <summary>Why a run stopped early (what it found before is reported).</summary>
    public enum Failure
    {
        /// <summary>The query's regex ran past <see cref="RegexLineTimeout"/> on one line.</summary>
        RegexTimeout,

        /// <summary>The file patterns (include / exclude) and .gitignore rules ran past <see cref="RegexLineTimeout"/> on one path, all together.</summary>
        PatternTimeout,
    }

    /// <summary>The query is not a valid regular expression (the message says why).</summary>
    public sealed class InvalidRegexException(string message) : Exception(message);

    /// <summary>
    /// One match: its line, its UTF-16 columns <c>From..To</c> in the line, and a preview of the line around it with the
    /// match's range <c>HighlightFrom..HighlightTo</c> in the preview.
    /// </summary>
    public sealed record LineMatch(int Line, int From, int To, string Preview, int HighlightFrom, int HighlightTo);

    /// <summary>The matches of one file, in line order. <see cref="RelativePath"/>: relative to the root, with "/" separators.</summary>
    public sealed record FileResult(string Path, string RelativePath, IReadOnlyList<LineMatch> Matches);

    /// <summary>What the walk skips. <see cref="Include"/> and <see cref="Exclude"/> match the path relative to the root.</summary>
    public sealed record Options
    {
        /// <summary>Skip <see cref="IgnoredNames"/> and what the .gitignore files (root and nested) ignore.</summary>
        public bool UseIgnore { get; init; } = true;

        public SearchGlob Include { get; init; } = new("");

        public SearchGlob Exclude { get; init; } = new("");

        /// <summary>The walk stops after this many matches (<see cref="Summary.Limited"/>).</summary>
        public int MaxMatches { get; init; } = 10_000;
    }

    /// <summary>A finished (or stopped) walk's totals.</summary>
    public sealed record Summary
    {
        public int Files { get; init; }

        public int Matches { get; init; }

        /// <summary>The walk stopped at <see cref="Options.MaxMatches"/>.</summary>
        public bool Limited { get; init; }

        /// <summary>The walk stopped on this error (what it found before is reported).</summary>
        public Failure? Failure { get; init; }
    }

    /// <summary>
    /// The query compiled once per run: literal or regular expression, case-sensitive or not, whole word or not. A regular
    /// expression matches within one line.
    /// </summary>
    public sealed class Matcher
    {
        private readonly Regex _regex;

        /// <summary>A user regex can backtrack for ages: it runs with a time limit (a literal cannot).</summary>
        private readonly bool _guarded;

        /// <summary>Throws <see cref="InvalidRegexException"/> when the query is not a valid regular expression.</summary>
        public Matcher(string query, bool matchCase, bool wholeWord, bool useRegex)
        {
            _guarded = useRegex;
            var pattern = useRegex ? query : Regex.Escape(query);
            if (wholeWord) pattern = @"\b(?:" + pattern + @")\b";
            var options = RegexOptions.CultureInvariant | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
            try
            {
                _regex = new Regex(pattern, options, useRegex ? RegexLineTimeout : Regex.InfiniteMatchTimeout);
            }
            catch (ArgumentException error)
            {
                throw new InvalidRegexException(error.Message);
            }
        }

        /// <summary>
        /// The non-empty matches in <paramref name="line"/> (no line separator in it) within its first
        /// <see cref="MaxLineLength"/> units, numbered <paramref name="number"/>: at most <paramref name="limit"/> + 1 of them
        /// (one more tells the caller its limit was passed). A regex query throws <see cref="RegexMatchTimeoutException"/>
        /// past <see cref="RegexLineTimeout"/> on the line, and <see cref="OperationCanceledException"/> once
        /// <paramref name="cancellation"/> is cancelled (checked between matches: one match is bounded by the time limit).
        /// </summary>
        public IReadOnlyList<LineMatch> Matches(string line, int number, int limit = int.MaxValue,
            CancellationToken cancellation = default)
        {
            var length = Math.Min(line.Length, MaxLineLength);
            // Never cut a surrogate pair in two.
            if (length < line.Length && length > 0 && char.IsHighSurrogate(line[length - 1])) length--;
            var input = length == line.Length ? line : line[..length];
            var started = _guarded ? Stopwatch.GetTimestamp() : 0;
            var found = new List<LineMatch>();
            for (var match = _regex.Match(input); match.Success; match = match.NextMatch())
            {
                cancellation.ThrowIfCancellationRequested();
                // .NET's time limit is per match: the line's limit covers all of its matches together.
                if (_guarded && Stopwatch.GetElapsedTime(started) >= RegexLineTimeout)
                    throw new RegexMatchTimeoutException(input, _regex.ToString(), RegexLineTimeout);
                if (match.Length == 0) continue;
                var (preview, highlightFrom, highlightTo) = Preview(line, match.Index, match.Index + match.Length);
                found.Add(new LineMatch(number, match.Index, match.Index + match.Length, preview, highlightFrom, highlightTo));
                if (found.Count > limit) break;
            }
            return found;
        }
    }

    /// <summary>
    /// Searches the files under <paramref name="root"/> in the tree's order (depth first, folders first, then names in
    /// natural order), never entering a symlinked folder and skipping binary files, files that are not valid UTF-8 and files
    /// over <see cref="MaxFileSize"/>. Reports the files with matches in batches through <paramref name="onBatch"/> (on the
    /// calling thread): the first one at once, then at most every 100 ms or 20 files. Stops at
    /// <see cref="Options.MaxMatches"/> or on a regex or pattern timeout (<see cref="Summary.Failure"/>; the file being
    /// searched is dropped) after reporting what it found, or once <paramref name="cancellation"/> is cancelled (checked per
    /// entry, per file, per line and between a path's .gitignore rules and globs; nothing more is reported).
    /// </summary>
    public static Summary Search(string root, Matcher matcher, Options options, CancellationToken cancellation,
        Action<IReadOnlyList<FileResult>> onBatch)
    {
        int files = 0, matches = 0;
        var limited = false;
        Failure? failure = null;
        var pending = new List<FileResult>();
        var lastFlush = Stopwatch.GetTimestamp();
        var stopped = false;
        var cancelled = false;

        void Flush()
        {
            if (pending.Count > 0) onBatch(pending);
            pending = [];
            lastFlush = Stopwatch.GetTimestamp();
        }

        void SearchFile(string path, string relativePath, long size)
        {
            // An empty file has nothing to find; a pipe or a device has size 0 too, and opening it could block.
            if (size <= 0 || size > MaxFileSize || ReadCapped(path, size) is not { } data) return;
            if (data.AsSpan(0, Math.Min(data.Length, BinaryProbe)).Contains((byte)0)) return;
            // The editor's own check (TextFile.Decode): not valid UTF-8 means it cannot open the file; a BOM is dropped.
            if (TextFile.Decode(data) is not { } text) return;
            var found = new List<LineMatch>();
            var lines = Lines(text);
            for (var index = 0; index < lines.Count; index++)
            {
                if (cancellation.IsCancellationRequested)
                {
                    cancelled = stopped = true;
                    return;
                }
                var room = options.MaxMatches - matches - found.Count;
                IReadOnlyList<LineMatch> lineMatches;
                try
                {
                    lineMatches = matcher.Matches(lines[index], index + 1, room, cancellation);
                }
                catch (RegexMatchTimeoutException)
                {
                    failure = Failure.RegexTimeout;
                    stopped = true;
                    return;
                }
                catch (OperationCanceledException)
                {
                    cancelled = stopped = true;
                    return;
                }
                if (lineMatches.Count > room)
                {
                    found.AddRange(lineMatches.Take(room));
                    limited = stopped = true;
                    break;
                }
                found.AddRange(lineMatches);
            }
            if (found.Count == 0) return;
            files++;
            matches += found.Count;
            pending.Add(new FileResult(path, relativePath, found));
            if (files == 1 || pending.Count >= BatchFiles || Stopwatch.GetElapsedTime(lastFlush) >= BatchInterval) Flush();
        }

        void Walk(string folder, string relativePath, IReadOnlyList<GitIgnore> ignores)
        {
            if (options.UseIgnore && GitIgnoreText(folder) is { } rules) ignores = [.. ignores, new GitIgnore(rules, relativePath)];
            foreach (var (entry, path, size) in Listing(folder))
            {
                if (stopped) return;
                if (cancellation.IsCancellationRequested)
                {
                    cancelled = stopped = true;
                    return;
                }
                // A match found earlier is not held back while many files without one are walked.
                if (pending.Count > 0 && Stopwatch.GetElapsedTime(lastFlush) >= BatchInterval) Flush();
                var relative = relativePath.Length == 0 ? entry.Name : relativePath + "/" + entry.Name;
                // One time limit for all the path's checks: its .gitignore rules and the include and exclude globs.
                var started = Stopwatch.GetTimestamp();
                try
                {
                    if (options.UseIgnore && (IgnoredNames.Contains(entry.Name)
                        || GitIgnore.IsIgnored(relative, entry.IsDirectory, ignores, started, cancellation))) continue;
                    if (options.Exclude.Matches(relative, started, cancellation)) continue;
                    if (entry.IsDirectory) Walk(path, relative, ignores);
                    else if (options.Include.IsEmpty || options.Include.Matches(relative, started, cancellation)) SearchFile(path, relative, size);
                }
                catch (RegexMatchTimeoutException)
                {
                    failure = Failure.PatternTimeout;
                    stopped = true;
                    return;
                }
                catch (OperationCanceledException)
                {
                    cancelled = stopped = true;
                    return;
                }
            }
        }

        Walk(root, "", []);
        if (!cancelled) Flush();
        return new Summary { Files = files, Matches = matches, Limited = limited, Failure = failure };
    }

    // Helpers

    /// <summary>
    /// <paramref name="text"/>'s lines as the editor splits them (editor/src/code.ts <c>detectLineBreak</c>): at the one line
    /// separator the text uses most (CRLF, lone LF or lone CR; a tie goes to LF), the whole text when it has none, without
    /// the separators. Other breaks stay in the line's text (e.g. the "\r" of a CRLF when LF wins), as the editor shows them.
    /// </summary>
    public static IReadOnlyList<string> Lines(string text)
    {
        int crlf = 0, lf = 0, cr = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lf++;
            }
            else if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    crlf++;
                    i++;
                }
                else
                {
                    cr++;
                }
            }
        }
        if (crlf + lf + cr == 0) return [text];
        var separator = lf >= crlf && lf >= cr ? "\n" : crlf >= cr ? "\r\n" : "\r";
        return text.Split(separator);
    }

    /// <summary>
    /// About <see cref="PreviewLength"/> units of <paramref name="line"/> around the match <c>from..to</c> (whole text
    /// elements, like Swift's rangeOfComposedCharacterSequences), and the match's range in it (clamped to the preview when
    /// the match is longer).
    /// </summary>
    public static (string Preview, int HighlightFrom, int HighlightTo) Preview(string line, int from, int to)
    {
        if (line.Length <= PreviewLength) return (line, from, to);
        var start = Math.Max(0, from - Math.Max(0, (PreviewLength - (to - from)) / 2));
        var end = Math.Min(line.Length, start + PreviewLength);
        start = TextElementBounds(line, Math.Max(0, end - PreviewLength)).Before;
        end = TextElementBounds(line, end).After;
        var highlightFrom = Math.Max(from, start) - start;
        var highlightTo = Math.Min(to, end) - start;
        return (line[start..end], highlightFrom, Math.Max(highlightFrom, highlightTo));
    }

    /// <summary>
    /// The text-element boundaries around <paramref name="index"/> (both <paramref name="index"/> when it is one), walking
    /// from a few units before it (never from inside a surrogate pair) so a long line costs nothing extra.
    /// </summary>
    private static (int Before, int After) TextElementBounds(string line, int index)
    {
        var i = Math.Max(0, index - 32);
        if (i > 0 && char.IsLowSurrogate(line[i])) i--;
        var before = i;
        while (i < index)
        {
            before = i;
            // A bounded span: a line that is one huge cluster (2 MB of combining marks) is never scanned to its end.
            i += StringInfo.GetNextTextElementLength(line.AsSpan(i, Math.Min(line.Length - i, 64)));
        }
        return i == index ? (index, index) : (before, i);
    }

    /// <summary>
    /// The text of <paramref name="folder"/>'s .gitignore, valid UTF-8, read only when it is a file of 1 to
    /// <see cref="MaxFileSize"/> bytes and not a symlink (git 2.32+ ignores an in-tree symlinked one too): an opened,
    /// untrusted folder may hold one that is a FIFO or a symlink to a device, whose read would block or never end (a FIFO
    /// or a device has size 0; an empty file has no rules).
    /// </summary>
    private static string? GitIgnoreText(string folder)
    {
        try
        {
            var info = new FileInfo(Path.Join(folder, ".gitignore"));
            // The link check first: it reads the link itself, never its target (see Listing).
            if (info.LinkTarget is not null || !info.Exists || info.Length <= 0 || info.Length > MaxFileSize) return null;
            return ReadCapped(info.FullName, info.Length) is { } data ? TextFile.Decode(data) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// The file's bytes, or null when it cannot be read or holds more than <see cref="MaxFileSize"/> bytes (it never reads
    /// more than one byte past it). <paramref name="size"/>: its size when listed, the first buffer's length.
    /// </summary>
    private static byte[]? ReadCapped(string path, long size)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[Math.Clamp(size, 0, MaxFileSize) + 1];
            var total = 0;
            int read;
            while ((read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            {
                total += read;
                if (total > MaxFileSize) return null;
                // The file grew since it was listed.
                if (total == buffer.Length) Array.Resize(ref buffer, (int)Math.Min(buffer.Length * 2L, MaxFileSize + 1L));
            }
            return buffer[..total];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="folder"/>'s folders and files in the tree's order, with each file's size. A symlink to a file counts
    /// as that file (with its target's size); symlinked folders (and junctions) and broken links are left out. On Windows
    /// every link is left out. Empty when the folder cannot be listed.
    /// </summary>
    private static List<(FileTree.Entry Entry, string Path, long Size)> Listing(string folder)
    {
        var entries = new List<(FileTree.Entry Entry, string Path, long Size)>();
        List<FileSystemInfo> infos;
        try
        {
            infos = [.. new DirectoryInfo(folder).EnumerateFileSystemInfos("*", AllEntries)];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return entries;
        }
        foreach (var info in infos)
        {
            try
            {
                if (info.LinkTarget is not null)
                {
                    // On Windows a link is never followed: when its target, or a symlinked folder on its path, is a
                    // "\\server\share" path, touching it makes the OS connect to that server and send the user's NTLM hash.
                    if (OperatingSystem.IsWindows() || Directory.Exists(info.FullName)
                        || info.ResolveLinkTarget(returnFinalTarget: true) is not { } target || !File.Exists(target.FullName)) continue;
                    entries.Add((new FileTree.Entry(info.Name, false), info.FullName, new FileInfo(target.FullName).Length));
                }
                else if (info is FileInfo file)
                {
                    entries.Add((new FileTree.Entry(info.Name, false), info.FullName, file.Length));
                }
                else
                {
                    entries.Add((new FileTree.Entry(info.Name, true), info.FullName, 0));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Gone or unreadable since the listing: left out.
            }
        }
        entries.Sort((a, b) => FileTree.InOrder(a.Entry, b.Entry));
        return entries;
    }
}
