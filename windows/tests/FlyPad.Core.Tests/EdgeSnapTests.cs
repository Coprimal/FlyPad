namespace FlyPad.Core.Tests;

public class EdgeSnapTests
{
    // A secondary display's work area (non-zero origin): x 100...1100, y 50...750.
    private static readonly ScreenRect Visible = new(100, 50, 1000, 700);
    private static readonly ScreenSize ButtonSize = new(40, 40);

    // Every rect below has the numbers of EdgeSnapTests.swift, whose y grows upward; this turns it into the same spot with y
    // growing downward. So "y 66" in a comment is 16 above the bottom of the work area.
    private static ScreenRect YUp(double x, double y, double width, double height) =>
        new(x, Visible.Top + Visible.Bottom - y - height, width, height);

    [Fact]
    public void ADropStaysWhereItIsKeptInsideTheScreen()
    {
        // y track: 66...694 (628 long), so y 380 is its middle.
        var middleRight = EdgeSnap.Placement(YUp(2000, 380, 40, 40), Visible);
        Assert.Equal(new ButtonPlacement(1, 0.5, ButtonEdge.Top), middleRight);
        Assert.Equal(YUp(1044, 380, 40, 40), EdgeSnap.ButtonFrame(middleRight, ButtonSize, Visible));

        var offBottomLeft = EdgeSnap.Placement(YUp(0, -100, 40, 40), Visible);
        Assert.Equal(new ButtonPlacement(0, 0, ButtonEdge.Bottom), offBottomLeft);
        Assert.Equal(YUp(116, 66, 40, 40), EdgeSnap.ButtonFrame(offBottomLeft, ButtonSize, Visible));
    }

    [Fact]
    public void AButtonCanSitInTheTaskbarStripAndStaysThere()
    {
        // The screen reaches 50 below the work area (a taskbar strip): y 0...800 in the macOS numbers.
        var screen = new ScreenRect(100, 0, 1000, 800);
        var limit = EdgeSnap.ButtonArea(screen, Visible);
        Assert.Equal(new ScreenRect(116, 66, 968, 718), limit);

        var spot = YUp(600, 20, 40, 40);
        var dropped = EdgeSnap.Placement(spot, Visible, limit: limit);
        Assert.True(dropped.YFraction < 0);
        Assert.Equal(spot, EdgeSnap.ButtonFrame(dropped, ButtonSize, Visible, limit));

        // Below the screen it is kept at the inset; the default placement is unchanged.
        var low = EdgeSnap.Placement(YUp(600, -90, 40, 40), Visible, limit: limit);
        Assert.Equal(limit.Bottom, EdgeSnap.ButtonFrame(low, ButtonSize, Visible, limit).Bottom);
        Assert.Equal(EdgeSnap.ButtonFrame(ButtonPlacement.Default, ButtonSize, Visible),
            EdgeSnap.ButtonFrame(ButtonPlacement.Default, ButtonSize, Visible, limit));
    }

    [Fact]
    public void ThePanelOpensTowardsTheScreensLargerHalf()
    {
        // Centre 400: a button at y 380 (centre 400) opens the panel below it, one at 300 above it.
        var upper = YUp(600, 380, 40, 40);
        Assert.Equal(ButtonEdge.Top, EdgeSnap.EdgeForButton(upper, Visible));
        Assert.Equal(ButtonEdge.Bottom, EdgeSnap.EdgeForButton(YUp(600, 300, 40, 40), Visible));

        // Below the button, capped by the room under it (380 - 8 - 66 = 306).
        var panel = EdgeSnap.PanelFrame(new ScreenSize(520, 420), upper, ButtonEdge.Top, Visible);
        Assert.Equal(YUp(360, 66, 520, 306), panel);
    }

    [Fact]
    public void ABottomRightButtonOpensThePanelAboveKeptOffTheRightEdge()
    {
        var button = EdgeSnap.ButtonFrame(ButtonPlacement.Default, ButtonSize, Visible);
        Assert.Equal(YUp(1044, 66, 40, 40), button);

        var panel = EdgeSnap.PanelFrame(new ScreenSize(520, 420), button, ButtonEdge.Bottom, Visible);
        // The panel keeps 16 from the right edge (1100) instead of touching it.
        Assert.Equal(YUp(564, 114, 520, 420), panel);

        // Too small: grows to the minimum size, the bottom edge stays above the button.
        var small = EdgeSnap.PanelFrame(new ScreenSize(100, 100), button, ButtonEdge.Bottom, Visible);
        Assert.Equal(YUp(724, 114, 360, 240), small);
    }

    [Fact]
    public void ATopLeftButtonOpensThePanelBelowKeptOffTheLeftAndBottomEdges()
    {
        var button = EdgeSnap.ButtonFrame(new ButtonPlacement(0, 1, ButtonEdge.Top), ButtonSize, Visible);
        Assert.Equal(YUp(116, 694, 40, 40), button);

        // Too tall: the height is capped by the room below the button, the top edge stays below it.
        var panel = EdgeSnap.PanelFrame(new ScreenSize(520, 2000), button, ButtonEdge.Top, Visible);
        Assert.Equal(YUp(116, 66, 520, 620), panel);
    }

    [Fact]
    public void ALiveResizeKeepsTheButtonSideAndTheNonDraggedXEdgeFixed()
    {
        var button = EdgeSnap.ButtonFrame(ButtonPlacement.Default, ButtonSize, Visible);

        // Left edge dragged: the right edge stays at 1084, not re-centred on the button.
        var left = EdgeSnap.LiveResizedPanelFrame(YUp(300, 114, 784, 420), button, ButtonEdge.Bottom, Visible);
        Assert.Equal(YUp(300, 114, 784, 420), left);

        // Bottom-left corner dragged past the screen: cut 16 inside both sides, the bottom edge back above the button.
        var corner = EdgeSnap.LiveResizedPanelFrame(YUp(50, 80, 1050, 500), button, ButtonEdge.Bottom, Visible);
        Assert.Equal(YUp(116, 114, 968, 500), corner);
    }

    [Fact]
    public void ASidebarPanelKeepsTheEditorFrameGrowsRightNearTheLeftEdgeAndHasAWiderMinimum()
    {
        var button = YUp(580, 66, 40, 40);
        var size = new ScreenSize(520, 420);
        var plain = EdgeSnap.PanelFrame(size, button, ButtonEdge.Bottom, Visible);
        var panel = EdgeSnap.PanelFrame(size, button, ButtonEdge.Bottom, Visible, sidebar: 200);
        Assert.Equal(YUp(340, 114, 520, 420), plain);
        Assert.Equal(YUp(140, 114, 720, 420), panel);
        // The editor part is the sidebar-less frame; the sidebar is the 200 left of it.
        Assert.Equal(plain.Right, panel.Right);
        Assert.Equal(plain.Left - 200, panel.Left);

        // Near the left edge: kept 16 from it (100), the editor part (316...836) pushed right of the button.
        var left = EdgeSnap.ButtonFrame(new ButtonPlacement(0, 0, ButtonEdge.Bottom), ButtonSize, Visible);
        Assert.Equal(YUp(116, 114, 720, 420), EdgeSnap.PanelFrame(size, left, ButtonEdge.Bottom, Visible, sidebar: 200));

        // The minimum width is 360 + 200, on open and in a live resize cut to 184 by the right edge.
        var right = EdgeSnap.ButtonFrame(ButtonPlacement.Default, ButtonSize, Visible);
        Assert.Equal(560, EdgeSnap.PanelFrame(new ScreenSize(100, 100), right, ButtonEdge.Bottom, Visible, sidebar: 200).Width);
        var cut = EdgeSnap.LiveResizedPanelFrame(YUp(900, 114, 400, 420), right, ButtonEdge.Bottom, Visible, sidebar: 200);
        Assert.Equal(YUp(524, 114, 560, 420), cut);
    }

    [Fact]
    public void AButtonAtTheEditorMidXReopensTheSameSidebarFrame()
    {
        var moved = YUp(300, 114, 720, 420);
        var midX = EdgeSnap.EditorMidX(moved, 200);
        var button = YUp(midX - 20, 66, 40, 40);
        Assert.Equal(moved, EdgeSnap.PanelFrame(new ScreenSize(520, 420), button, ButtonEdge.Bottom, Visible, sidebar: 200));
    }
}
