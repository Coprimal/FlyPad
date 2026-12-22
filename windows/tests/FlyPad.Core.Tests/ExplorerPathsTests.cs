using FlyPad.Core.Explorer;

namespace FlyPad.Core.Tests;

// The path rules are lexical (no disk), so each case spells its paths in the mode it tests: "/r/a" with windows: false,
// @"C:\r\a" with windows: true. Both modes run on every OS.
public sealed class ExplorerPathsTests : IDisposable
{
    // One folder per test, for the ExplorerIO case.
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");
    private readonly UiThread _ui = new();

    public ExplorerPathsTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        _ui.Dispose();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AValidNameIsTrimmedAndNamesThatLeaveTheFolderAreRefused(bool windows)
    {
        Assert.Equal("a.md", ExplorerPaths.ValidName(" a.md\n", windows));
        Assert.Null(ExplorerPaths.ValidName("..", windows));
        Assert.Null(ExplorerPaths.ValidName(".", windows));
        Assert.Null(ExplorerPaths.ValidName("a/b", windows));
        Assert.Null(ExplorerPaths.ValidName("", windows));
        Assert.Null(ExplorerPaths.ValidName("a:b", windows));
    }

    [Theory]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a\"b")]
    [InlineData("a|b")]
    [InlineData("a?b")]
    [InlineData("a*b")]
    [InlineData("a\\b")]
    [InlineData("a\u0001b")]
    [InlineData("a.")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("Com1.md")]
    [InlineData("LPT9")]
    public void WindowsInvalidAndReservedNamesAreRefusedOnlyOnWindows(string name)
    {
        Assert.Null(ExplorerPaths.ValidName(name, windows: true));
        Assert.Equal(name, ExplorerPaths.ValidName(name, windows: false));
    }

    [Fact]
    public void NamesThatOnlyLookReservedAreValidOnWindows()
    {
        Assert.Equal("CONSOLE.md", ExplorerPaths.ValidName("CONSOLE.md", windows: true));
        Assert.Equal("COM10", ExplorerPaths.ValidName("COM10", windows: true));
        Assert.Equal(".env", ExplorerPaths.ValidName(".env", windows: true));
    }

    [Fact]
    public void AFolderMoveRePathsOnlyPathsUnderItAtASeparator()
    {
        Assert.Equal("/a/z", ExplorerPaths.Relocated("/a/b", "/a/b", "/a/z", windows: false));
        Assert.Equal("/a/z/c/d.md", ExplorerPaths.Relocated("/a/b/c/d.md", "/a/b", "/a/z", windows: false));
        Assert.Null(ExplorerPaths.Relocated("/a/bc", "/a/b", "/a/z", windows: false));
        Assert.Null(ExplorerPaths.Relocated("/a/bc/d.md", "/a/b", "/a/z", windows: false));
        // Off Windows "\" is a name character, not a separator.
        Assert.Null(ExplorerPaths.Relocated("/a/b\\d.md", "/a/b", "/a/z", windows: false));
    }

    [Fact]
    public void OnWindowsARePathIgnoresCaseAndTakesEitherSeparator()
    {
        Assert.Equal(@"C:\a\z\c\d.md", ExplorerPaths.Relocated(@"C:\a\b\c\d.md", @"c:/A/B", @"C:\a\z", windows: true));
        Assert.Null(ExplorerPaths.Relocated(@"C:\a\bc\d.md", @"C:\a\b", @"C:\a\z", windows: true));
        // Off Windows the same paths differ in case: no re-path.
        Assert.Null(ExplorerPaths.Relocated("/A/b/d.md", "/a/b", "/a/z", windows: false));
    }

    [Fact]
    public void MovesIntoItselfOutOfTheRootOrOntoATakenNameAreRefused()
    {
        ExplorerPaths.Refusal? Check(string target, params string[] existing) =>
            ExplorerPaths.MoveCheck("/r/a", target, "/r", existing, windows: false);

        Assert.Equal(ExplorerPaths.Refusal.IntoItself, Check("/r/a/sub"));
        Assert.Equal(ExplorerPaths.Refusal.IntoItself, Check("/r/a"));
        Assert.Equal(ExplorerPaths.Refusal.OutsideRoot, Check("/other"));
        Assert.Equal(ExplorerPaths.Refusal.OutsideRoot, Check("/rx"));
        Assert.Equal(ExplorerPaths.Refusal.SameFolder, Check("/r"));
        Assert.Equal(ExplorerPaths.Refusal.NameTaken, Check("/r/b", "A"));
        Assert.Null(Check("/r/b", "ab"));
    }

    [Fact]
    public void OnWindowsAMoveCheckIgnoresCaseAndTakesEitherSeparator()
    {
        ExplorerPaths.Refusal? Check(string target) =>
            ExplorerPaths.MoveCheck(@"C:\r\a", target, @"C:\r", [], windows: true);

        Assert.Equal(ExplorerPaths.Refusal.IntoItself, Check(@"c:/R/A/sub"));
        Assert.Equal(ExplorerPaths.Refusal.OutsideRoot, Check(@"C:\rx"));
        Assert.Equal(ExplorerPaths.Refusal.SameFolder, Check(@"c:\R"));
        Assert.Null(Check(@"C:\r\b"));
    }

    [Fact]
    public void CopyNameNeverTakesAUsedName()
    {
        Assert.Equal("x copy.md", ExplorerPaths.CopyName("x.md", ["x.md"]));
        Assert.Equal("x copy 2.md", ExplorerPaths.CopyName("x.md", ["x.md", "x copy.md"]));
        Assert.Equal("x copy 3.md", ExplorerPaths.CopyName("x.md", ["x.md", "X Copy.md", "x copy 2.md"]));
    }

    [Fact]
    public void CopyingAFolderIntoItsOwnSubfolderIsRefused()
    {
        Assert.Equal(ExplorerPaths.Refusal.IntoItself, ExplorerPaths.CopyCheck("/r/a", "/r/a/sub", "/r", windows: false));
        Assert.Equal(ExplorerPaths.Refusal.IntoItself, ExplorerPaths.CopyCheck(@"C:\r\a", @"c:/R/A/sub", @"C:\r", windows: true));
        // A copy into its own folder is fine: it takes a copy name.
        Assert.Null(ExplorerPaths.CopyCheck("/r/a", "/r", "/r", windows: false));
    }

    [Fact]
    public void APlainSourceInsideTheRootMayMove()
    {
        Assert.True(ExplorerPaths.IsMovableSource("/r/a.md", "/r", windows: false));
        Assert.True(ExplorerPaths.IsMovableSource("/r/a/b.md", "/r", windows: false));
        Assert.True(ExplorerPaths.IsMovableSource(@"C:\r\a\b.md", @"C:\r", windows: true));
        Assert.True(ExplorerPaths.IsMovableSource(@"\\server\share\r\a.md", @"\\server\share\r", windows: true));
    }

    [Fact]
    public void ASourceWithAnEmptyDotOrDotDotSegmentIsRefused()
    {
        Assert.False(ExplorerPaths.IsMovableSource("/r/../etc/passwd", "/r", windows: false));
        Assert.False(ExplorerPaths.IsMovableSource("/r/./a.md", "/r", windows: false));
        Assert.False(ExplorerPaths.IsMovableSource("/r//a.md", "/r", windows: false));
        Assert.False(ExplorerPaths.IsMovableSource("r/a.md", "/r", windows: false));
        Assert.False(ExplorerPaths.IsMovableSource(@"C:\r\..\Windows\win.ini", @"C:\r", windows: true));
        Assert.False(ExplorerPaths.IsMovableSource(@"C:\r/./a.md", @"C:\r", windows: true));
        Assert.False(ExplorerPaths.IsMovableSource(@"C:\r\\a.md", @"C:\r", windows: true));
        Assert.False(ExplorerPaths.IsMovableSource(@"r\a.md", @"C:\r", windows: true));
    }

    [Fact]
    public void ASourceOutsideTheRootOrTheRootItselfIsRefused()
    {
        Assert.False(ExplorerPaths.IsMovableSource("/r", "/r", windows: false));
        Assert.False(ExplorerPaths.IsMovableSource("/rx/a.md", "/r", windows: false));
        Assert.False(ExplorerPaths.IsMovableSource("/other/a.md", "/r", windows: false));
        Assert.False(ExplorerPaths.IsMovableSource(@"c:\R", @"C:\r", windows: true));
        Assert.False(ExplorerPaths.IsMovableSource(@"C:\rx\a.md", @"C:\r", windows: true));
    }

    [Fact]
    public Task CreatingAFileNeverReplacesAnExistingOne() => _ui.Run(async () =>
    {
        var path = Path.Combine(_folder, "notes.md");
        File.WriteAllText(path, "keep me\n");
        var io = new ExplorerIO(_ui.Post, _ => { });
        var done = new TaskCompletionSource<ExplorerIO.Result>(TaskCreationOptions.RunContinuationsAsynchronously);

        io.CreateFile("notes.md", _folder, done.SetResult);
        var result = await done.Task;

        Assert.Null(result.Path);
        Assert.Equal(ExplorerIO.Failure.Exists, result.Failure);
        Assert.Equal("keep me\n", File.ReadAllText(path));
    });

    [Fact]
    public Task AFolderIsNotCopiedIntoALinkThatPointsIntoIt() => _ui.Run(async () =>
    {
        var source = Path.Combine(_folder, "a");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "x.md"), "x\n");
        var link = Path.Combine(_folder, "l");
        try
        {
            Directory.CreateSymbolicLink(link, source);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // No symlink here (Windows without the privilege): nothing to test.
            return;
        }
        var io = new ExplorerIO(_ui.Post, _ => { });
        var done = new TaskCompletionSource<ExplorerIO.Result>(TaskCreationOptions.RunContinuationsAsynchronously);

        io.Copy(source, link, _folder, done.SetResult);
        var result = await done.Task;

        Assert.Equal(ExplorerIO.Failure.Refused, result.Failure);
        Assert.Equal(["x.md"], Directory.GetFileSystemEntries(source).Select(Path.GetFileName));
    });
}
