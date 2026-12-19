using FlyPad.Linux.Core.Cli;

namespace FlyPad.Linux.Tests.Cli;

public sealed class LaunchRequestTests
{
    [Fact]
    public void NoArgumentsIsEmpty() => Assert.True(LaunchRequest.Parse([], "/w").IsEmpty);

    [Fact]
    public void TheFlagsAreRead()
    {
        var request = LaunchRequest.Parse(["--toggle", "--show", "--new-tab"], "/w");
        Assert.True(request.Toggle && request.Show && request.NewTab);
        Assert.Empty(request.Paths);
    }

    [Fact]
    public void RelativePathsResolveAgainstTheCallersDirectory()
    {
        var request = LaunchRequest.Parse(["a.md", "/abs/b.md", "../c.md"], "/work/dir");
        Assert.Equal(["/work/dir/a.md", "/abs/b.md", "/work/c.md"], request.Paths);
    }

    [Fact]
    public void FileUrisAreDecoded() =>
        Assert.Equal(["/tmp/a b.md"], LaunchRequest.Parse(["file:///tmp/a%20b.md"], "/w").Paths);

    [Fact]
    public void DebugOptionValuesAreNotPaths()
    {
        var request = LaunchRequest.Parse(["--debug", "show\ntoggle", "--data-dir", "/d", "--idle-release-seconds", "3", "--wait", "x.md"], "/w");
        Assert.Equal(["/w/x.md"], request.Paths);
        Assert.False(request.Toggle);
    }

    [Fact]
    public void AfterDoubleDashEverythingIsAPath()
    {
        var request = LaunchRequest.Parse(["--", "--toggle"], "/w");
        Assert.False(request.Toggle);
        Assert.Equal(["/w/--toggle"], request.Paths);
    }

    [Fact]
    public void UnknownOptionsAreIgnored() => Assert.True(LaunchRequest.Parse(["--nope", "--x=1", "-v"], "/w").IsEmpty);
}
