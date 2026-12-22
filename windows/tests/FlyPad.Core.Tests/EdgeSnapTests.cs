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
    public void TheSidebarAlwaysFitsAndTheEditorKeeps240()
    {
        // Wide: the wanted width, kept within 160...400.
        Assert.Equal(240, EdgeSnap.SidebarWidth(240, 1000));
        Assert.Equal(400, EdgeSnap.SidebarWidth(600, 1000));
        Assert.Equal(160, EdgeSnap.SidebarWidth(100, 1000));
        // The default 520: at most 280, so the editor keeps 240.
        Assert.Equal(240, EdgeSnap.SidebarWidth(240, 520));
        Assert.Equal(280, EdgeSnap.SidebarWidth(400, 520));
        // The minimum 360: 160 whatever is wanted, the editor gives way.
        Assert.Equal(160, EdgeSnap.SidebarWidth(240, 360));
        Assert.Equal(160, EdgeSnap.SidebarWidth(100, 360));
        for (double wanted = 0; wanted <= 600; wanted += 20)
        {
            foreach (double width in new double[] { 360, 380, 400, 520, 1000 })
            {
                double sidebar = EdgeSnap.SidebarWidth(wanted, width);
                Assert.True(sidebar >= 160);
                Assert.True(width - sidebar >= Math.Min(EdgeSnap.MinEditorWidth, width - 160));
            }
        }
    }
}
