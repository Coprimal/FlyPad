using FlyPad.Core.Search;

namespace FlyPad.Core.Tests;

public class SearchGlobTests
{
    [Fact]
    public void VsCodeGlobSemantics()
    {
        // A pattern gets "**/" in front (any depth) unless it starts with "**" or "./"; `*` stays in one segment.
        var ts = new SearchGlob("*.ts");
        Assert.True(ts.Matches("a.ts") && ts.Matches("src/deep/a.ts"));
        Assert.False(ts.Matches("a.tsx"));
        // A pattern with "/" matches at any depth too, "./" anchors it at the root; `*` never crosses "/", `**` does (and
        // matches no folder too).
        Assert.True(new SearchGlob("src/*.ts").Matches("src/a.ts") && new SearchGlob("src/*.ts").Matches("lib/src/a.ts"));
        Assert.False(new SearchGlob("src/*.ts").Matches("src/deep/a.ts"));
        Assert.True(new SearchGlob("./src/*.ts").Matches("src/a.ts") && !new SearchGlob("./src/*.ts").Matches("lib/src/a.ts"));
        Assert.True(new SearchGlob("src/**/*.ts").Matches("src/a.ts") && new SearchGlob("src/**/*.ts").Matches("src/x/y/a.ts"));
        Assert.True(new SearchGlob("**/test").Matches("test") && new SearchGlob("**/test").Matches("a/test/b.md"));
        // Comma-separated patterns, braces kept whole, `?` and classes (punctuation in a class too).
        var multi = new SearchGlob("*.{ts,js}, docs/");
        Assert.True(multi.Matches("a.ts") && multi.Matches("b/c.js") && multi.Matches("docs/guide.md"));
        Assert.True(multi.Matches("sub/docs/x.md") && !multi.Matches("a.md") && !multi.Matches("docs.md"));
        Assert.True(new SearchGlob("file?.txt").Matches("file1.txt") && !new SearchGlob("file?.txt").Matches("file10.txt"));
        Assert.True(new SearchGlob("[ab].md").Matches("a.md") && !new SearchGlob("[!ab].md").Matches("b.md"));
        Assert.True(new SearchGlob("[_.]x").Matches("_x") && new SearchGlob("[_.]x").Matches(".x"));
        // A folder path includes its subtree; "./" anchors and is dropped; empty fields filter nothing; case is
        // ignored on Windows only (Git for Windows' core.ignorecase).
        Assert.True(new SearchGlob("./src/lib").Matches("src/lib/x/y.swift") && !new SearchGlob("./src/lib").Matches("x/src/lib/y.md"));
        Assert.False(new SearchGlob("src/lib").Matches("src/library.swift"));
        Assert.True(new SearchGlob(" , ").IsEmpty && !new SearchGlob("a").IsEmpty);
        Assert.Equal(OperatingSystem.IsWindows(), new SearchGlob("*.MD").Matches("a.md"));
        // A pattern that does not compile matches nothing (the field is not empty, so it does not include everything).
        Assert.True(!new SearchGlob("[z-a]").IsEmpty && !new SearchGlob("[z-a]").Matches("z"));
        Assert.True(new SearchGlob("[z-a], *.md").Matches("a.md"));
    }

    [Fact]
    public void GitIgnoreNegationDirectoryOnlyAnchoringAndNestedScope()
    {
        var root = new GitIgnore("# comment\n*.log\n!keep.log\nbuild/\n/top.txt\ndoc/*.tmp   \n\\#hash", "");
        // Negation: the last matching rule wins.
        Assert.True(root.Match("debug.log", isDirectory: false));
        Assert.False(root.Match("a/b/keep.log", isDirectory: false));
        Assert.Null(root.Match("readme.md", isDirectory: false));
        // A trailing "/" matches folders only.
        Assert.True(root.Match("x/build", isDirectory: true));
        Assert.Null(root.Match("x/build", isDirectory: false));
        // A leading "/" or a middle "/" anchors to the file's folder; trailing spaces trimmed; `\#` is a literal.
        Assert.True(root.Match("top.txt", isDirectory: false));
        Assert.Null(root.Match("sub/top.txt", isDirectory: false));
        Assert.True(root.Match("doc/a.tmp", isDirectory: false));
        Assert.Null(root.Match("x/doc/a.tmp", isDirectory: false));
        Assert.True(root.Match("#hash", isDirectory: false));

        // A nested .gitignore applies under its folder only, and overrides its parent.
        var docs = new GitIgnore("draft.md\n!important.log\n/local.txt", "docs");
        GitIgnore[] stack = [root, docs];
        Assert.True(GitIgnore.IsIgnored("docs/draft.md", false, stack));
        Assert.True(GitIgnore.IsIgnored("docs/deep/draft.md", false, stack));
        Assert.False(GitIgnore.IsIgnored("draft.md", false, stack));
        Assert.False(GitIgnore.IsIgnored("docs/important.log", false, stack));
        Assert.True(GitIgnore.IsIgnored("docs/other.log", false, stack));
        Assert.True(GitIgnore.IsIgnored("docs/local.txt", false, stack));
        Assert.False(GitIgnore.IsIgnored("docs/deep/local.txt", false, stack));

        // CRLF lines are split too, each "\r" dropped.
        var crlf = new GitIgnore("*.log\r\n!keep.log\r\nbuild/\r\n", "");
        Assert.True(crlf.Match("debug.log", isDirectory: false));
        Assert.False(crlf.Match("keep.log", isDirectory: false));
        Assert.True(crlf.Match("x/build", isDirectory: true));
    }
}
