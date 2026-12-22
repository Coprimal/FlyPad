using FlyPad.Core.Bridge;
using FlyPad.Linux.Core.Panel;

namespace FlyPad.Linux.Tests.Panel;

public class ShortcutKeysTests
{
    // X11 keycodes: Q 24, W 25, T 28, S 39, Z 52, Tab 23, "1" 10, "9" 18.
    private static string? M(uint keyval, uint keycode, bool ctrl = false, bool shift = false, bool alt = false, bool super = false) =>
        ShortcutKeys.Match(keyval, keycode, ctrl, shift, alt, super);

    [Theory]
    [InlineData('t', 28u, "t")]
    [InlineData('w', 25u, "w")]
    [InlineData('s', 39u, "s")]
    public void CtrlLetter(char key, uint code, string expected) => Assert.Equal(expected, M(key, code, ctrl: true));

    [Fact]
    public void CtrlShiftTIsReopenWithUppercaseKeyval() => Assert.Equal("t", M('T', 28, ctrl: true, shift: true));

    [Fact]
    public void CtrlShiftWAndCtrlShiftSAreNotShortcuts()
    {
        Assert.Null(M('W', 25, ctrl: true, shift: true));
        Assert.Null(M('S', 39, ctrl: true, shift: true));
    }

    [Fact]
    public void CtrlShiftEAndCtrlShiftOAreTheExplorerShortcuts()
    {
        // E 26, O 32.
        Assert.Equal("e", M('E', 26, ctrl: true, shift: true));
        Assert.Equal("o", M('O', 32, ctrl: true, shift: true));
        Assert.Null(M('e', 26, ctrl: true));
        Assert.Null(M('o', 32, ctrl: true));
        Assert.Null(M('E', 26, ctrl: true, shift: true, alt: true));
    }

    [Fact]
    public void CtrlShiftFIsTheSearchShortcutAndCtrlFStaysWithThePage()
    {
        // F 41.
        Assert.Equal("f", M('F', 41, ctrl: true, shift: true));
        Assert.Null(M('f', 41, ctrl: true));
        Assert.Null(M('F', 41, ctrl: true, shift: true, alt: true));
    }

    [Fact]
    public void CtrlBStaysWithThePage()
    {
        // B 56: bold in the editor.
        Assert.Null(M('b', 56, ctrl: true));
        Assert.Null(M('B', 56, ctrl: true, shift: true));
    }

    [Fact]
    public void AltZ()
    {
        Assert.Equal("z", M('z', 52, alt: true));
        Assert.Null(M('z', 52, ctrl: true, alt: true));
        Assert.Null(M('z', 52, ctrl: true));
    }

    [Fact]
    public void TabAndShiftTabNeedCtrl()
    {
        Assert.Equal("tab", M(0xff09, 23, ctrl: true));
        Assert.Equal("tab", M(0xfe20, 23, ctrl: true, shift: true));
        Assert.Null(M(0xff09, 23));
        Assert.Null(M(0xff09, 23, ctrl: true, alt: true));
    }

    [Fact]
    public void DigitsMatchThePhysicalKeyEvenWhenTheLayoutTypesOtherCharacters()
    {
        // AZERTY: the "1" key types "&" without Shift.
        Assert.Equal("1", M('&', 10, ctrl: true));
        Assert.Equal("9", M('9', 18, ctrl: true));
        Assert.Null(M('1', 10, ctrl: true, shift: true));
        Assert.Null(M('1', 10));
        Assert.Null(M('0', 19, ctrl: true));
    }

    [Fact]
    public void LettersFollowTheLayoutNotThePhysicalKey()
    {
        // Dvorak: the physical T key (28) types "y"; the physical Y key (29) types "t"... Ctrl+typed-t is the shortcut.
        Assert.Null(M('y', 28, ctrl: true));
        Assert.Equal("t", M('t', 29, ctrl: true));
    }

    [Fact]
    public void NonLatinLayoutFallsBackToThePhysicalKey()
    {
        // Russian: the physical T key (28) types "e" (Cyrillic, keyval 0x06c5): Ctrl+T still means T.
        Assert.Equal("t", M(0x06c5, 28, ctrl: true));
        Assert.Equal("w", M(0x01000446, 25, ctrl: true));
    }

    [Fact]
    public void ALatinLetterOutsideAToZIsThatLetterNotThePhysicalKey()
    {
        // BEPO: e-acute (U+00E9) on the physical W key.
        Assert.Null(M(0xe9, 25, ctrl: true));
        Assert.Null(M(0x01000151, 28, ctrl: true));
    }

    [Fact]
    public void SuperNeverMatches() => Assert.Null(M('t', 28, ctrl: true, super: true));

    [Fact]
    public void EditingKeysStayWithTheEditor()
    {
        Assert.Null(M('z', 52, ctrl: true));
        Assert.Null(M('y', 29, ctrl: true));
        Assert.Null(M('x', 53, ctrl: true));
        Assert.Null(M('c', 54, ctrl: true));
        Assert.Null(M('v', 55, ctrl: true));
        Assert.Null(M('a', 38, ctrl: true));
    }
}

public class SaveNamingTests
{
    [Fact]
    public void RealFileKeepsItsName() => Assert.Equal("notes.txt", SaveNaming.SuggestedFilename("/home/a/notes.txt", "notes"));

    [Theory]
    [InlineData("Untitled 3", "Untitled 3.md")]
    [InlineData("a/b", "a-b.md")]
    [InlineData("  ", "Untitled.md")]
    public void UntitledTabIsNamedAfterItsTitle(string title, string expected) => Assert.Equal(expected, SaveNaming.SuggestedFilename(null, title));

    [Theory]
    [InlineData("/x/a", "/x/a.md")]
    [InlineData("/x/a.txt", "/x/a.txt.md")]
    [InlineData("/x/a.md", "/x/a.md")]
    [InlineData("/x/a.MARKDOWN", "/x/a.MARKDOWN")]
    public void MarkdownGetsMd(string path, string expected) => Assert.Equal(expected, SaveNaming.ForceExtension(path, EditorTabKind.Markdown));

    [Fact]
    public void CodeKeepsTheName() => Assert.Equal("/x/a.txt", SaveNaming.ForceExtension("/x/a.txt", EditorTabKind.Code));

    [Fact]
    public void SuggestedNameReplacesControlCharacters() => Assert.Equal("a-b-c.md", SaveNaming.SuggestedFilename(null, "a\nb\tc"));

    [Theory]
    [InlineData("/x/notes", "/x/notes.md", true, true)]
    [InlineData("/x/notes", "/x/notes.md", false, false)]
    [InlineData("/x/notes.md", "/x/notes.md", true, false)]
    public void OverwriteConfirmOnlyWhenTheExtensionRedirectedToAnExistingFile(string chosen, string final, bool exists, bool expected) =>
        Assert.Equal(expected, SaveNaming.NeedsOverwriteConfirm(chosen, final, exists));
}
