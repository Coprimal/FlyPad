namespace FlyPad.Core.Tests;

// The paths are only strings (nothing is read from the disk), and the path tells how it is split, not the OS: one starting
// with "/" on "/", a Windows one on "\" too.
public class RelativePathTests
{
    private const string Home = "/Users/me";

    private static string Display(string path, params string[] existing) => RelativePath.Display(path, Home, existing.Contains);

    [Fact]
    public void NestedFileIsRelativeToTheNearestRepositoryRoot()
    {
        string[] existing = ["/Users/me/git/app/.git", "/Users/me/git/app/vendor/lib/.git"];
        Assert.Equal("Sources/Core/a.swift", Display("/Users/me/git/app/Sources/Core/a.swift", existing));
        Assert.Equal("src/b.c", Display("/Users/me/git/app/vendor/lib/src/b.c", existing));
        Assert.Equal("README.md", Display("/Users/me/git/app/README.md", existing));
        Assert.Equal(@"src\Core\a.cs", RelativePath.Display(@"C:\Users\me\git\app\src\Core\a.cs", @"C:\Users\me",
                                                            path => path == @"C:\Users\me\git\app\.git"));
    }

    [Fact]
    public void GitFileOfAWorktreeCountsAsARoot()
    {
        // `exists` is true for a `.git` file as for a folder.
        Assert.Equal("notes/todo.md", Display("/tmp/wt/notes/todo.md", "/tmp/wt/.git"));
    }

    [Fact]
    public void OutsideAnyRepositoryUnderHomeIsTilde()
    {
        Assert.Equal("~/Documents/a.md", Display("/Users/me/Documents/a.md"));
        Assert.Equal(@"~\Documents\a.md", RelativePath.Display(@"C:\Users\me\Documents\a.md", @"C:\Users\me", _ => false));
        // A sibling whose name starts like home is not under it.
        Assert.Equal("/Users/meadow/a.md", Display("/Users/meadow/a.md"));
    }

    [Fact]
    public void OutsideHomeIsAbsolute()
    {
        Assert.Equal("/tmp/notes.md", Display("/tmp/notes.md"));
    }
}
