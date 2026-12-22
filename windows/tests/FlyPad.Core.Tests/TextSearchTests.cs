using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using FlyPad.Core.Search;

namespace FlyPad.Core.Tests;

public sealed class TextSearchTests : IDisposable
{
    // One folder per test.
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");

    public TextSearchTests() => Directory.CreateDirectory(_root);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void MatcherCaseWholeWordRegexAndUtf16Columns()
    {
        var plain = new TextSearch.Matcher("needle", matchCase: false, wholeWord: false, useRegex: false);
        var cased = new TextSearch.Matcher("needle", matchCase: true, wholeWord: false, useRegex: false);
        var word = new TextSearch.Matcher("needle", matchCase: false, wholeWord: true, useRegex: false);
        const string line = "Needle needles needle";
        Assert.Equal([(0, 6), (7, 13), (15, 21)], Columns(plain, line));
        Assert.Equal([(7, 13), (15, 21)], Columns(cased, line));
        Assert.Equal([(0, 6), (15, 21)], Columns(word, line));
        // A literal query is not a pattern; a regex is; zero-length regex matches are dropped.
        Assert.Equal([(4, 7)], Columns(new TextSearch.Matcher("a.c", true, false, false), "abc a.c"));
        Assert.Equal([(2, 8)], Columns(new TextSearch.Matcher("ne+dle|x*", true, false, true), "a needle"));
        // Columns are UTF-16 units: "é" is 1, "😀" is 2.
        Assert.Equal(new TextSearch.LineMatch(7, 4, 10, "é😀 needle", 4, 10), plain.Matches("é😀 needle", 7, cancellation: Token).Single());
        // A long line: a preview of about 250 units around the match, the highlight inside it.
        var far = plain.Matches(new string('a', 600) + "needle" + new string('b', 600), 1, cancellation: Token).Single();
        Assert.Equal((600, 606), (far.From, far.To));
        Assert.Equal(TextSearch.PreviewLength, far.Preview.Length);
        Assert.Equal("needle", far.Preview[far.HighlightFrom..far.HighlightTo]);
        // Only the first MaxLineLength units of a line are matched.
        Assert.Empty(Columns(plain, new string('a', TextSearch.MaxLineLength) + "needle"));
        // A catastrophic regex on a long line stops at the per-line time limit with an error, well within seconds.
        var evil = new TextSearch.Matcher("(a+)+b", true, false, true);
        var started = Stopwatch.GetTimestamp();
        Assert.Throws<RegexMatchTimeoutException>(() => evil.Matches(new string('a', 20_000), 1, cancellation: Token));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
        // An invalid regex is an error value.
        Assert.Throws<TextSearch.InvalidRegexException>(() => new TextSearch.Matcher("(unclosed", false, false, true));
    }

    [Fact]
    public void WalkerSkipsBinaryBigAndIgnoredFilesAndStopsAtTheCap()
    {
        Write(".gitignore", "*.log\n!keep.log\nbuild/\n");
        Write("a.txt", "x\r\n\rneedle\r\n");
        Write("latin1.txt", [.. "needle caf"u8, 0xE9]);
        Write("evil.txt", new string('a', 5_000));
        Write("bin.dat", "needle\0binary"u8.ToArray());
        Write("big.txt", [.. Enumerable.Repeat((byte)'a', TextSearch.MaxFileSize), .. " needle"u8]);
        Write("debug.log", "needle");
        Write("keep.log", [.. "\uFEFF"u8, .. "needle"u8]);
        Write("build/out.txt", "needle");
        Write("node_modules/pkg/i.js", "needle");
        Write("sub/.gitignore", "draft.md\n");
        Write("sub/draft.md", "needle");
        Write("sub/z.md", "needle");
        Write("many.txt", string.Concat(Enumerable.Repeat("needle\n", 5)));
        TryLink(Path.Combine(_root, "link"), Path.Combine(_root, "sub"), directory: true);
        var matcher = new TextSearch.Matcher("needle", false, false, false);

        // Ignore rules on: binary, big, not UTF-8, ignored (incl. nested), node_modules and the symlinked folder are
        // skipped; folders first; lines break at the dominant separator only (CRLF here: the lone CR stays in line 2's
        // text); a BOM is dropped (as the editor does).
        var (summary, results) = Run(new TextSearch.Options(), matcher);
        Assert.Equal(["sub/z.md", "a.txt", "keep.log", "many.txt"], results.Select(file => file.RelativePath));
        Assert.Equal([new TextSearch.LineMatch(2, 1, 7, "\rneedle", 1, 7)], results.Single(file => file.RelativePath == "a.txt").Matches);
        Assert.Equal([new TextSearch.LineMatch(1, 0, 6, "needle", 0, 6)], results.Single(file => file.RelativePath == "keep.log").Matches);
        Assert.Equal(new TextSearch.Summary { Files = 4, Matches = 8 }, summary);
        Assert.Equal(Path.Combine(_root, "sub", "z.md"), results[0].Path);

        // Ignore rules off: the ignored files show, binary and big files and the symlinked folder still do not.
        Assert.Equal(["build/out.txt", "node_modules/pkg/i.js", "sub/draft.md", "sub/z.md", "a.txt", "debug.log", "keep.log", "many.txt"],
            Run(new TextSearch.Options { UseIgnore = false }, matcher).Results.Select(file => file.RelativePath));

        // Include and exclude globs on the relative path.
        var globbed = new TextSearch.Options { Include = new SearchGlob("*.txt, *.md"), Exclude = new SearchGlob("sub") };
        Assert.Equal(["a.txt", "many.txt"], Run(globbed, matcher).Results.Select(file => file.RelativePath));

        // The cap: stops after MaxMatches, reporting what it found.
        var (cappedSummary, cappedResults) = Run(new TextSearch.Options { MaxMatches = 3 }, matcher);
        Assert.Equal(new TextSearch.Summary { Files = 3, Matches = 3, Limited = true }, cappedSummary);
        Assert.Equal(3, cappedResults.Sum(file => file.Matches.Count));
        // Exactly at the cap with no match beyond it: not limited.
        Assert.False(Run(new TextSearch.Options { MaxMatches = 8 }, matcher).Summary.Limited);

        // A regex timeout stops the run with an error.
        var evil = new TextSearch.Matcher("(a+)+b", true, false, true);
        Assert.Equal(TextSearch.Failure.RegexTimeout,
            Run(new TextSearch.Options { Include = new SearchGlob("evil.txt") }, evil).Summary.Failure);
    }

    [Fact]
    public void LinesSplitAtTheEditorsOneSeparator()
    {
        // LF wins (2 lone LFs against 1 CRLF and 1 lone CR): the CRLF's "\r" and the lone CR stay in the lines.
        Assert.Equal(["a", "b\r", "c\rneedle", ""], TextSearch.Lines("a\nb\r\nc\rneedle\n"));
        var matcher = new TextSearch.Matcher("needle", true, false, false);
        var found = TextSearch.Lines("a\nb\r\nc\rneedle\n").SelectMany((line, index) => matcher.Matches(line, index + 1));
        Assert.Equal([(3, 2, 8)], found.Select(match => (match.Line, match.From, match.To)));
        // CRLF and lone CR win in turn; a tie goes to LF; no break is one line.
        Assert.Equal(["a", "b\nc", ""], TextSearch.Lines("a\r\nb\nc\r\n"));
        Assert.Equal(["a", "b", "\nc", ""], TextSearch.Lines("a\rb\r\nc\r"));
        Assert.Equal(["a\r", "b", "c"], TextSearch.Lines("a\r\nb\nc"));
        Assert.Equal(["abc"], TextSearch.Lines("abc"));
    }

    [Fact]
    public void ASymlinkedGitIgnoreIsNotRead()
    {
        Write("rules", "*.txt\n");
        Write("a.txt", "needle");
        // No symlink here (Windows without the privilege): nothing to test.
        if (!TryLink(Path.Combine(_root, ".gitignore"), Path.Combine(_root, "rules"), directory: false)) return;

        var (_, results) = Run(new TextSearch.Options(), new TextSearch.Matcher("needle", false, false, false));

        Assert.Equal(["a.txt"], results.Select(file => file.RelativePath));
    }

    [Fact]
    public void ASlowGitIgnoreRuleStopsTheRunWithAnError()
    {
        Write(".gitignore", "*a*a*a*a*a*a*a*a*b\n");
        Write(new string('a', 100), "needle");
        var started = Stopwatch.GetTimestamp();

        var (summary, _) = Run(new TextSearch.Options(), new TextSearch.Matcher("needle", false, false, false));

        Assert.Equal(TextSearch.Failure.PatternTimeout, summary.Failure);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ManySlowGitIgnoreRulesShareOneTimeLimitPerPath()
    {
        // Each rule takes a few ms on the name, far under the per-match limit; 2,000 of them take seconds together.
        Write(".gitignore", string.Concat(Enumerable.Repeat("*a*a*b\n", 2_000)));
        Write(new string('a', 100), "needle");
        var started = Stopwatch.GetTimestamp();

        var (summary, _) = Run(new TextSearch.Options(), new TextSearch.Matcher("needle", false, false, false));

        Assert.Equal(TextSearch.Failure.PatternTimeout, summary.Failure);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ALinkToAFileIsSearchedThroughEveryHopExceptOnWindows()
    {
        Write("target.txt", "needle");
        // No symlink here (Windows without the privilege): nothing to test.
        if (!TryLink(Path.Combine(_root, "hop1.txt"), Path.Combine(_root, "target.txt"), directory: false)) return;
        TryLink(Path.Combine(_root, "hop2.txt"), "hop1.txt", directory: false);
        TryLink(Path.Combine(_root, "broken.txt"), "missing.txt", directory: false);

        var (_, results) = Run(new TextSearch.Options(), new TextSearch.Matcher("needle", false, false, false));

        // On Windows no link is followed (a UNC target, or a symlinked folder on its path, would leak the NTLM hash).
        string[] expected = OperatingSystem.IsWindows() ? ["target.txt"] : ["hop1.txt", "hop2.txt", "target.txt"];
        Assert.Equal(expected, results.Select(file => file.RelativePath));
    }

    private static List<(int, int)> Columns(TextSearch.Matcher matcher, string line) =>
        [.. matcher.Matches(line, 1).Select(match => (match.From, match.To))];

    private (TextSearch.Summary Summary, List<TextSearch.FileResult> Results) Run(TextSearch.Options options, TextSearch.Matcher matcher)
    {
        var results = new List<TextSearch.FileResult>();
        var summary = TextSearch.Search(_root, matcher, options, CancellationToken.None, results.AddRange);
        return (summary, results);
    }

    private void Write(string path, string text) => Write(path, Encoding.UTF8.GetBytes(text));

    private void Write(string path, byte[] data)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
    }

    /// <summary>Creates a symlink; false when the platform refuses (Windows without the privilege).</summary>
    private static bool TryLink(string link, string target, bool directory)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(link, target);
            else File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
