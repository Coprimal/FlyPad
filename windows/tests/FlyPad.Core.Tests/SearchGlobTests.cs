using FlyPad.Core.Search;

namespace FlyPad.Core.Tests;

public class SearchGlobTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void VsCodeGlobSemantics()
    {
        // A pattern gets "**/" in front (any depth) unless it starts with "**" or "./"; `*` stays in one segment.
        var ts = new SearchGlob("*.ts");
        Assert.True(Matches(ts, "a.ts") && Matches(ts, "src/deep/a.ts"));
        Assert.False(Matches(ts, "a.tsx"));
        // A pattern with "/" matches at any depth too, "./" anchors it at the root; `*` never crosses "/", `**` does (and
        // matches no folder too).
        Assert.True(Matches(new SearchGlob("src/*.ts"), "src/a.ts") && Matches(new SearchGlob("src/*.ts"), "lib/src/a.ts"));
        Assert.False(Matches(new SearchGlob("src/*.ts"), "src/deep/a.ts"));
        Assert.True(Matches(new SearchGlob("./src/*.ts"), "src/a.ts") && !Matches(new SearchGlob("./src/*.ts"), "lib/src/a.ts"));
        Assert.True(Matches(new SearchGlob("src/**/*.ts"), "src/a.ts") && Matches(new SearchGlob("src/**/*.ts"), "src/x/y/a.ts"));
        Assert.True(Matches(new SearchGlob("**/test"), "test") && Matches(new SearchGlob("**/test"), "a/test/b.md"));
        // Comma-separated patterns, braces kept whole, `?` and classes (punctuation in a class too).
        var multi = new SearchGlob("*.{ts,js}, docs/");
        Assert.True(Matches(multi, "a.ts") && Matches(multi, "b/c.js") && Matches(multi, "docs/guide.md"));
        Assert.True(Matches(multi, "sub/docs/x.md") && !Matches(multi, "a.md") && !Matches(multi, "docs.md"));
        Assert.True(Matches(new SearchGlob("file?.txt"), "file1.txt") && !Matches(new SearchGlob("file?.txt"), "file10.txt"));
        Assert.True(Matches(new SearchGlob("[ab].md"), "a.md") && !Matches(new SearchGlob("[!ab].md"), "b.md"));
        Assert.True(Matches(new SearchGlob("[_.]x"), "_x") && Matches(new SearchGlob("[_.]x"), ".x"));
        // A folder path includes its subtree; "./" anchors and is dropped; empty fields filter nothing; case is
        // ignored on Windows only (Git for Windows' core.ignorecase).
        Assert.True(Matches(new SearchGlob("./src/lib"), "src/lib/x/y.swift") && !Matches(new SearchGlob("./src/lib"), "x/src/lib/y.md"));
        Assert.False(Matches(new SearchGlob("src/lib"), "src/library.swift"));
        Assert.True(new SearchGlob(" , ").IsEmpty && !new SearchGlob("a").IsEmpty);
        Assert.Equal(OperatingSystem.IsWindows(), Matches(new SearchGlob("*.MD"), "a.md"));
        // A pattern that does not compile matches nothing (the field is not empty, so it does not include everything).
        Assert.True(!new SearchGlob("[z-a]").IsEmpty && !Matches(new SearchGlob("[z-a]"), "z"));
        Assert.True(Matches(new SearchGlob("[z-a], *.md"), "a.md"));
    }

    [Fact]
    public void GitIgnoreNegationDirectoryOnlyAnchoringAndNestedScope()
    {
        var root = new GitIgnore("# comment\n*.log\n!keep.log\nbuild/\n/top.txt\ndoc/*.tmp   \n\\#hash", "");
        // Negation: the last matching rule wins.
        Assert.True(root.Match("debug.log", isDirectory: false, cancellation: Token));
        Assert.False(root.Match("a/b/keep.log", isDirectory: false, cancellation: Token));
        Assert.Null(root.Match("readme.md", isDirectory: false, cancellation: Token));
        // A trailing "/" matches folders only.
        Assert.True(root.Match("x/build", isDirectory: true, cancellation: Token));
        Assert.Null(root.Match("x/build", isDirectory: false, cancellation: Token));
        // A leading "/" or a middle "/" anchors to the file's folder; trailing spaces trimmed; `\#` is a literal.
        Assert.True(root.Match("top.txt", isDirectory: false, cancellation: Token));
        Assert.Null(root.Match("sub/top.txt", isDirectory: false, cancellation: Token));
        Assert.True(root.Match("doc/a.tmp", isDirectory: false, cancellation: Token));
        Assert.Null(root.Match("x/doc/a.tmp", isDirectory: false, cancellation: Token));
        Assert.True(root.Match("#hash", isDirectory: false, cancellation: Token));

        // A nested .gitignore applies under its folder only, and overrides its parent.
        var docs = new GitIgnore("draft.md\n!important.log\n/local.txt", "docs");
        GitIgnore[] stack = [root, docs];
        Assert.True(GitIgnore.IsIgnored("docs/draft.md", false, stack, cancellation: Token));
        Assert.True(GitIgnore.IsIgnored("docs/deep/draft.md", false, stack, cancellation: Token));
        Assert.False(GitIgnore.IsIgnored("draft.md", false, stack, cancellation: Token));
        Assert.False(GitIgnore.IsIgnored("docs/important.log", false, stack, cancellation: Token));
        Assert.True(GitIgnore.IsIgnored("docs/other.log", false, stack, cancellation: Token));
        Assert.True(GitIgnore.IsIgnored("docs/local.txt", false, stack, cancellation: Token));
        Assert.False(GitIgnore.IsIgnored("docs/deep/local.txt", false, stack, cancellation: Token));

        // CRLF lines are split too, each "\r" dropped.
        var crlf = new GitIgnore("*.log\r\n!keep.log\r\nbuild/\r\n", "");
        Assert.True(crlf.Match("debug.log", isDirectory: false, cancellation: Token));
        Assert.False(crlf.Match("keep.log", isDirectory: false, cancellation: Token));
        Assert.True(crlf.Match("x/build", isDirectory: true, cancellation: Token));
    }

    [Fact]
    public void GitIgnoreKeepsItsFirstRulesOnlyAndHonoursCancellation()
    {
        // The rules past MaxRules are ignored.
        var many = new GitIgnore(string.Concat(Enumerable.Repeat("filler\n", GitIgnore.MaxRules)) + "x.md\n", "");
        Assert.Null(many.Match("x.md", isDirectory: false, cancellation: Token));
        Assert.True(many.Match("filler", isDirectory: false, cancellation: Token));
        // A cancelled run stops between rules and globs.
        GitIgnore[] stack = [new GitIgnore("*.log", "")];
        Assert.Throws<OperationCanceledException>(() => GitIgnore.IsIgnored("a.log", false, stack, cancellation: new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() => new SearchGlob("*.md").Matches("a.md", cancellation: new CancellationToken(true)));
    }

    private static bool Matches(SearchGlob glob, string path) => glob.Matches(path, cancellation: Token);
}
