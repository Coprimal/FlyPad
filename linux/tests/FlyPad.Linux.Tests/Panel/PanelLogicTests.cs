using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Linux.Core.Panel;

namespace FlyPad.Linux.Tests.Panel;

public class PanelLogicTests
{
    private static Document Scratch(bool pinned = false) => new() { Kind = DocumentKind.Scratch, Title = "Untitled 1", Pinned = pinned };

    private static Document File(DocumentState? state = null, bool pinned = false) => new()
    {
        Kind = DocumentKind.File, Path = "/home/u/a.md", Title = "a.md", Pinned = pinned, State = state ?? new DocumentState.Ok(),
    };

    private static string[] Labels(IReadOnlyList<TabMenuEntry> items) => [.. items.Select(item => item.Action is null ? "-" : item.Label)];

    [Fact]
    public void ScratchMenuHasRenameSaveAndSaveAs() =>
        Assert.Equal(["Rename\u2026", "-", "Save\u2026", "Save As\u2026", "-", "Pin Tab", "-", "Close", "Close Others"],
            Labels(TabMenuModel.Build(Scratch(), hasEditor: true, canCloseOthers: true)));

    [Fact]
    public void FileMenuHasPathsAndShowInFiles() =>
        Assert.Equal(["Rename\u2026", "-", "Save As\u2026", "-", "Pin Tab", "-", "Copy Path", "Copy Relative Path", "Show in Files", "-", "Close", "Close Others"],
            Labels(TabMenuModel.Build(File(), hasEditor: true, canCloseOthers: true)));

    [Fact]
    public void MissingFileHasNoRenameOrShowInFiles()
    {
        var items = TabMenuModel.Build(File(new DocumentState.Missing()), hasEditor: true, canCloseOthers: false);
        Assert.Equal(["Save As\u2026", "-", "Pin Tab", "-", "Copy Path", "Copy Relative Path", "-", "Close", "Close Others"], Labels(items));
    }

    [Fact]
    public void UnavailableFileHasNoSave()
    {
        var items = TabMenuModel.Build(File(new DocumentState.Unavailable(UnavailableReason.NotUtf8)), hasEditor: false, canCloseOthers: true);
        Assert.DoesNotContain(items, item => item.Action is TabMenuAction.SaveAs or TabMenuAction.Rename);
    }

    [Fact]
    public void PinnedTabCannotCloseAndShowsUnpin()
    {
        var items = TabMenuModel.Build(Scratch(pinned: true), hasEditor: true, canCloseOthers: false);
        Assert.False(items.Single(item => item.Action == TabMenuAction.Close).Enabled);
        Assert.False(items.Single(item => item.Action == TabMenuAction.CloseOthers).Enabled);
        Assert.Contains(items, item => item.Label == "Unpin Tab");
    }

    [Fact]
    public void ChipsReflectActiveUnsavedAndMissing()
    {
        var a = File();
        var b = File(new DocumentState.Missing()) with { Id = Guid.NewGuid() };
        var state = TabRowState.From([a, b], b.Id, new HashSet<Guid> { a.Id });
        Assert.False(state.Tabs[0].Active);
        Assert.Equal("Not saved", state.Tabs[0].Label);
        Assert.True(state.Tabs[0].ShowsDot);
        Assert.True(state.Tabs[1].Active);
        Assert.Equal("Missing", state.Tabs[1].Label);
        Assert.False(state.Tabs[1].ShowsDot);
    }

    [Fact]
    public void RowStatesWithTheSameChipsAreEqual()
    {
        var a = Scratch();
        var one = TabRowState.From([a], a.Id, new HashSet<Guid>());
        var two = TabRowState.From([a], a.Id, new HashSet<Guid>());
        Assert.Equal(one, two);
        Assert.NotEqual(one, TabRowState.From([a], a.Id, new HashSet<Guid> { a.Id }));
    }

    [Theory]
    [InlineData(1, 3, 0)]
    [InlineData(3, 3, 2)]
    [InlineData(9, 3, 2)]
    [InlineData(9, 12, 11)]
    [InlineData(5, 3, null)]
    public void NumberSelectsTabOrLast(int number, int count, int? expected) => Assert.Equal(expected, TabNavigation.IndexForNumber(number, count));

    [Theory]
    [InlineData(0, 1, 3, 1)]
    [InlineData(2, 1, 3, 0)]
    [InlineData(0, -1, 3, 2)]
    [InlineData(0, 1, 1, null)]
    public void AdjacentWraps(int current, int offset, int count, int? expected) => Assert.Equal(expected, TabNavigation.Adjacent(current, offset, count));

    [Fact]
    public void UnavailableMessagesMatchMac()
    {
        Assert.Equal("This file is not UTF-8 text.", PanelText.UnavailableMessage(new DocumentState.Unavailable(UnavailableReason.NotUtf8)));
        Assert.Equal("This file is larger than 10 MB.", PanelText.UnavailableMessage(new DocumentState.Unavailable(UnavailableReason.TooLarge)));
        Assert.Null(PanelText.UnavailableMessage(new DocumentState.Missing()));
        Assert.Null(PanelText.UnavailableMessage(null));
    }

    [Fact]
    public void ToolbarPathUsesTildeUnderHome()
    {
        Assert.Equal("~/notes/a.md", PanelText.ToolbarPath("/home/u/notes/a.md", "/home/u"));
        Assert.Equal("/srv/a.md", PanelText.ToolbarPath("/srv/a.md", "/home/u"));
    }

    [Fact]
    public void TocIndentsFromTheShallowestHeading()
    {
        EditorHeading[] headings = [new(2, "a"), new(3, "b"), new(2, "c")];
        Assert.Equal([0, 12, 0], headings.Select(heading => PanelText.TocIndent(heading, headings)));
    }

    [Theory]
    [InlineData(EditorMode.Wysiwyg, false, false)]
    [InlineData(EditorMode.Source, false, true)]
    [InlineData(null, false, true)]
    [InlineData(null, true, false)]
    public void WrapIsDisabledInWysiwygAndSettings(EditorMode? mode, bool settings, bool expected) =>
        Assert.Equal(expected, PanelText.WrapEnabled(mode, settings));

    [Theory]
    [InlineData("notes.md", 5)]
    [InlineData("Untitled 1", 10)]
    [InlineData(".hidden", 7)]
    [InlineData("a.b.txt", 3)]
    [InlineData("end.", 4)]
    [InlineData("", 0)]
    [InlineData(".gitignore", 10)]
    [InlineData("\U0001F600a.md", 2)]
    [InlineData("a.\U0001F600md", 1)]
    [InlineData("\U0001F600\U0001F600", 2)]
    public void RenameSelectsTheNameWithoutItsExtension(string title, int expected) =>
        Assert.Equal(expected, SaveNaming.RenameSelectionLength(title));
}
