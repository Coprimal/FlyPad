namespace FlyPad.Core.Tests;

public class TabOrderTests
{
    // Tabs named by letter; an uppercase letter is pinned.
    private static IReadOnlyList<Document> Tabs(string names) =>
        [.. names.Select(name => new Document
        {
            Kind = DocumentKind.Scratch,
            Title = char.ToLowerInvariant(name).ToString(),
            Pinned = char.IsUpper(name),
        })];

    private static string Names(IReadOnlyList<Document> tabs) =>
        string.Concat(tabs.Select(tab => tab.Pinned ? tab.Title.ToUpperInvariant() : tab.Title));

    [Fact]
    public void NormalizedPutsPinnedFirstKeepingEachGroupsOrder()
    {
        Assert.Equal("BDace", Names(TabOrder.Normalized(Tabs("aBcDe"))));
    }

    [Fact]
    public void PinningMovesToTheEndOfThePinnedGroup()
    {
        Assert.Equal("ABDce", Names(TabOrder.SettingPinned(Tabs("ABcde"), 3, true)));
        Assert.Equal("Cab", Names(TabOrder.SettingPinned(Tabs("abc"), 2, true)));
    }

    [Fact]
    public void UnpinningMovesToTheStartOfTheUnpinnedGroup()
    {
        Assert.Equal("BCade", Names(TabOrder.SettingPinned(Tabs("ABCde"), 0, false)));
        Assert.Equal("Ab", Names(TabOrder.SettingPinned(Tabs("AB"), 1, false)));
    }

    [Fact]
    public void MovesStayInsideTheirGroup()
    {
        // An unpinned tab never goes before the pinned ones, a pinned one never after them.
        Assert.Equal("ABecd", Names(TabOrder.Moving(Tabs("ABcde"), from: 4, to: 0)));
        Assert.Equal("BAcde", Names(TabOrder.Moving(Tabs("ABcde"), from: 0, to: 4)));
        Assert.Equal("ABdce", Names(TabOrder.Moving(Tabs("ABcde"), from: 2, to: 3)));
    }

    [Fact]
    public void DropIndexCountsTheGroupsOtherTabsLeftOfTheCursor()
    {
        var order = Tabs("Abcd");
        double[] midXs = [10, 30, 50, 70];
        // Dragging b (index 1).
        Assert.Equal(1, TabOrder.DropIndex(1, 5, midXs, order));
        Assert.Equal(2, TabOrder.DropIndex(1, 55, midXs, order));
        Assert.Equal(3, TabOrder.DropIndex(1, 90, midXs, order));
        // The pinned tab stays in its group of one.
        Assert.Equal(0, TabOrder.DropIndex(0, 90, midXs, order));
    }
}
