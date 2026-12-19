using FlyPad.Linux.Core.Desktop;

namespace FlyPad.Linux.Tests.Desktop;

public sealed class DesktopEntryTests
{
    [Fact]
    public void TheLauncherEntryExecsTheAppImageWithTheFilesFieldAndIsMarkedGenerated()
    {
        var text = DesktopEntry.Launcher("/home/u/Apps/FlyPad-0.2.0-x86_64.AppImage");
        Assert.Contains("Exec=\"/home/u/Apps/FlyPad-0.2.0-x86_64.AppImage\" %F\n", text);
        Assert.Contains("Icon=com.math2it.flypad\n", text);
        Assert.DoesNotContain("MimeType", text);
        Assert.True(DesktopEntry.IsGenerated(text));
    }

    [Fact]
    public void TheAutostartEntryIsEnabledAndMarkedGenerated()
    {
        var text = DesktopEntry.Autostart("/usr/bin/flypad");
        Assert.Contains("Exec=\"/usr/bin/flypad\"\n", text);
        Assert.Contains("X-GNOME-Autostart-enabled=true\n", text);
        Assert.True(DesktopEntry.IsGenerated(text));
        Assert.EndsWith("\n", text);
    }

    [Fact]
    public void EveryGeneratedEntryNamesTheWindowClass()
    {
        Assert.Contains("StartupWMClass=FlyPad\n", DesktopEntry.Launcher("/a/FlyPad.AppImage"));
        Assert.Contains("StartupWMClass=FlyPad\n", DesktopEntry.Autostart("/usr/bin/flypad"));
    }

    [Fact]
    public void AnOldGeneratedEntryWithoutTheWindowClassDiffersFromTheCurrentOneSoItIsRewritten()
    {
        var old = DesktopEntry.Launcher("/a/FlyPad.AppImage").Replace("StartupWMClass=FlyPad\n", "");
        Assert.True(DesktopEntry.IsGenerated(old));
        Assert.NotEqual(DesktopEntry.Launcher("/a/FlyPad.AppImage"), old);
        var oldAuto = DesktopEntry.Autostart("/usr/bin/flypad").Replace("StartupWMClass=FlyPad\n", "");
        Assert.True(DesktopEntry.IsGenerated(oldAuto));
        Assert.NotEqual(DesktopEntry.Autostart("/usr/bin/flypad"), oldAuto);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("[Desktop Entry]\nName=FlyPad\n", false)]
    [InlineData("[Desktop Entry]\r\nX-FlyPad-Generated=true\r\n", true)]
    [InlineData("[Desktop Entry]\nComment=X-FlyPad-Generated=true\n", false)]
    public void OnlyAWholeMarkerLineMarksAGeneratedFile(string? text, bool generated) =>
        Assert.Equal(generated, DesktopEntry.IsGenerated(text));

    [Theory]
    [InlineData(null, false)]
    [InlineData("[Desktop Entry]\nExec=x\n", false)]
    [InlineData("[Desktop Entry]\nHidden=true\n", true)]
    [InlineData("[Desktop Entry]\nX-GNOME-Autostart-enabled=false\r\n", true)]
    [InlineData("[Desktop Entry]\nX-GNOME-Autostart-enabled=true\n", false)]
    public void AnAutostartEntryCanBeSwitchedOffWithoutDeletingIt(string? text, bool disabled) =>
        Assert.Equal(disabled, DesktopEntry.IsAutostartDisabled(text));

    [Theory]
    [InlineData("/usr/bin/flypad", "\"/usr/bin/flypad\"")]
    [InlineData("/home/a b/FlyPad", "\"/home/a b/FlyPad\"")]
    [InlineData("/x/a\"b", "\"/x/a\\\\\"b\"")]
    [InlineData("/x/a$b", "\"/x/a\\\\$b\"")]
    [InlineData("/x/a`b", "\"/x/a\\\\`b\"")]
    [InlineData("/x/a\\b", "\"/x/a\\\\\\\\b\"")]
    [InlineData("/x/100%", "\"/x/100%%\"")]
    public void ExecArgumentsAreQuotedPerTheDesktopEntrySpec(string argument, string expected) =>
        Assert.Equal(expected, DesktopEntry.QuoteExec(argument));

    [Fact]
    public void AControlCharacterCannotBeWritten() => Assert.Throws<ArgumentException>(() => DesktopEntry.QuoteExec("/x/a\nb"));
}

public sealed class LaunchTargetTests
{
    private const string Image = "/home/u/FlyPad.AppImage";

    [Fact]
    public void AnAppImageRunUsesTheImageFile() =>
        Assert.Equal(new LaunchTarget(InstallKind.AppImage, Image),
            LaunchTarget.Resolve(Image, "/tmp/.mount_FlyPad1", true, false, false, "/tmp/.mount_FlyPad1/usr/bin/FlyPad"));

    [Fact]
    public void AnAppImageVariableLeakedFromAParentIsIgnored() =>
        Assert.Equal(new LaunchTarget(InstallKind.Loose, "/opt/x/FlyPad"),
            LaunchTarget.Resolve(Image, "/tmp/.mount_Other", true, false, false, "/opt/x/FlyPad"));

    [Fact]
    public void ADirectoryWithTheSamePrefixIsNotTheAppDir() =>
        Assert.Equal(InstallKind.Loose,
            LaunchTarget.Resolve(Image, "/tmp/.mount_A", true, false, false, "/tmp/.mount_AB/FlyPad")!.Kind);

    [Fact]
    public void AMissingImageFileIsIgnored() =>
        Assert.Equal(InstallKind.Loose, LaunchTarget.Resolve(Image, "/tmp/m", false, false, false, "/tmp/m/FlyPad")!.Kind);

    [Fact]
    public void ADebRunUsesTheInstalledWrapper() =>
        Assert.Equal(new LaunchTarget(InstallKind.Deb, "/usr/bin/flypad"),
            LaunchTarget.Resolve(null, null, false, true, true, "/usr/lib/flypad/FlyPad"));

    [Fact]
    public void ALooseRunUsesTheProcessPath() =>
        Assert.Equal(new LaunchTarget(InstallKind.Loose, "/home/u/publish/FlyPad"),
            LaunchTarget.Resolve(null, null, false, false, false, "/home/u/publish/FlyPad"));

    [Fact]
    public void NoKnownPathIsNull() => Assert.Null(LaunchTarget.Resolve(null, null, false, false, false, null));
}

public sealed class XdgPathsTests
{
    [Fact]
    public void AnAbsoluteVariableWins()
    {
        Assert.Equal("/data", XdgPaths.DataHome("/data", "/home/u"));
        Assert.Equal("/cfg", XdgPaths.ConfigHome("/cfg", "/home/u"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/dir")]
    public void AMissingOrRelativeVariableFallsBackToTheHome(string? variable)
    {
        Assert.Equal("/home/u/.local/share", XdgPaths.DataHome(variable, "/home/u"));
        Assert.Equal("/home/u/.config", XdgPaths.ConfigHome(variable, "/home/u"));
    }

    [Fact]
    public void TheFilesLiveUnderTheirHomes()
    {
        Assert.Equal("/d/applications/com.math2it.flypad.desktop", XdgPaths.LauncherEntry("/d"));
        Assert.Equal("/d/icons/hicolor/256x256/apps/com.math2it.flypad.png", XdgPaths.LauncherIcon("/d"));
        Assert.Equal("/c/autostart/com.math2it.flypad.desktop", XdgPaths.AutostartEntry("/c"));
        Assert.Equal("/usr/share/applications/com.math2it.flypad.desktop", XdgPaths.SystemLauncherEntry);
    }
}
