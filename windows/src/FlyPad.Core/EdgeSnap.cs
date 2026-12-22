namespace FlyPad.Core;

public readonly record struct ScreenSize(double Width, double Height);

/// <summary>A rectangle in screen coordinates, y growing downward (see <see cref="EdgeSnap"/>).</summary>
public readonly record struct ScreenRect(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double MidX => X + Width / 2;
    public double MidY => Y + Height / 2;

    public ScreenRect Inset(double by) => new(X + by, Y + by, Width - 2 * by, Height - 2 * by);
}

/// <summary>The button's side of the panel: <c>Bottom</c> opens the panel above the button, <c>Top</c> below it.</summary>
public enum ButtonEdge { Top, Bottom }

/// <summary>
/// Where the floating button sits on one display, anywhere on it: its x and y positions along the work area, 0 at the
/// left (bottom) end of the track and 1 at the right (top) end, and its side of the panel.
/// </summary>
public readonly record struct ButtonPlacement(double XFraction, double YFraction, ButtonEdge Edge)
{
    /// <summary>Bottom-right.</summary>
    public static readonly ButtonPlacement Default = new(1, 0, ButtonEdge.Bottom);
}

/// <summary>
/// Pure placement math for the floating button and its panel. Rects are in screen coordinates with y growing downward,
/// the mirror of the macOS app's; only <see cref="ButtonPlacement.YFraction"/> still counts from the bottom, so a saved
/// placement means the same spot on both. <c>visible</c> is the display's work area (without the taskbar), which may have a
/// non-zero or negative origin on secondary displays. Every length is in the unit of the constants (1/96 inch at 100 %).
/// </summary>
public static class EdgeSnap
{
    /// <summary>Distance from the work area's edges that the button and the panel keep.</summary>
    public const double ScreenInset = 16;

    /// <summary>Space between the button and the panel.</summary>
    public const double PanelGap = 8;

    /// <summary>Smallest panel size.</summary>
    public static readonly ScreenSize MinPanelSize = new(360, 240);

    /// <summary>The panel's size until the user resizes it, and after a double-click on the empty part of its tab row.</summary>
    public static readonly ScreenSize DefaultPanelSize = new(520, 420);

    /// <summary>
    /// Where the button may go on a display: all of <paramref name="screen"/> (the taskbar's or dock's strip included,
    /// whichever side it is on) except the part above <paramref name="visible"/> (the top bar), <see cref="ScreenInset"/>
    /// from the edges.
    /// </summary>
    public static ScreenRect ButtonArea(ScreenRect screen, ScreenRect visible) =>
        new ScreenRect(screen.Left, visible.Top, screen.Width, screen.Bottom - visible.Top).Inset(ScreenInset);

    /// <summary>
    /// The button's frame for <paramref name="placement"/>. The fractions run along <paramref name="visible"/>'s track:
    /// without <paramref name="limit"/> they are clamped to 0...1; with it they may go beyond (into the taskbar's strip) and
    /// the frame is kept inside <paramref name="limit"/>.
    /// </summary>
    public static ScreenRect ButtonFrame(ButtonPlacement placement, ScreenSize buttonSize, ScreenRect visible,
        ScreenRect? limit = null)
    {
        var fx = limit is null ? Math.Clamp(placement.XFraction, 0, 1) : placement.XFraction;
        var fy = limit is null ? Math.Clamp(placement.YFraction, 0, 1) : placement.YFraction;
        var x = visible.Left + ScreenInset + fx * TrackLength(visible.Width, buttonSize.Width);
        var bottom = visible.Bottom - ScreenInset - fy * TrackLength(visible.Height, buttonSize.Height);
        var frame = new ScreenRect(x, bottom - buttonSize.Height, buttonSize.Width, buttonSize.Height);
        return limit is { } area ? Clamp(frame, area) : frame;
    }

    /// <summary>
    /// The placement for a button dropped at <paramref name="frame"/>: where it is, kept <see cref="ScreenInset"/> inside
    /// <paramref name="visible"/> (inside <paramref name="limit"/> when given), on <paramref name="edge"/> (when null, the
    /// side <see cref="EdgeForButton"/> gives).
    /// </summary>
    public static ButtonPlacement Placement(ScreenRect frame, ScreenRect visible, ButtonEdge? edge = null,
        ScreenRect? limit = null)
    {
        var kept = limit is { } area ? Clamp(frame, area) : frame;
        var xLength = TrackLength(visible.Width, kept.Width);
        var yLength = TrackLength(visible.Height, kept.Height);
        var x = xLength > 0 ? (kept.Left - (visible.Left + ScreenInset)) / xLength : 0;
        var y = yLength > 0 ? (visible.Bottom - ScreenInset - kept.Bottom) / yLength : 0;
        return limit is null
            ? new ButtonPlacement(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1), edge ?? EdgeForButton(kept, visible))
            : new ButtonPlacement(x, y, edge ?? EdgeForButton(kept, visible));
    }

    /// <summary><paramref name="frame"/> moved the least to sit inside <paramref name="area"/> (kept at its size).</summary>
    public static ScreenRect Clamp(ScreenRect frame, ScreenRect area) => frame with
    {
        X = Math.Min(Math.Max(frame.X, area.Left), Math.Max(area.Right - frame.Width, area.Left)),
        Y = Math.Min(Math.Max(frame.Y, area.Top), Math.Max(area.Bottom - frame.Height, area.Top)),
    };

    /// <summary>The button's side of the panel for a button at <paramref name="button"/>: the panel opens towards the screen's larger half.</summary>
    public static ButtonEdge EdgeForButton(ScreenRect button, ScreenRect visible) =>
        button.MidY <= visible.MidY ? ButtonEdge.Top : ButtonEdge.Bottom;

    /// <summary>
    /// The button's side of a panel moved to <paramref name="panel"/>: the side facing the nearer screen edge (above the
    /// panel in the upper half, below it in the lower half), or the other one when only that one has room for a button of
    /// <paramref name="buttonHeight"/> inside <paramref name="visible"/>, <see cref="ScreenInset"/> from its edges. So the
    /// panel opens where it was dropped.
    /// </summary>
    public static ButtonEdge EdgeForPanel(ScreenRect panel, double buttonHeight, ScreenRect visible)
    {
        var area = visible.Inset(ScreenInset);
        var fitsAbove = panel.Top - PanelGap - buttonHeight >= area.Top;
        var fitsBelow = panel.Bottom + PanelGap + buttonHeight <= area.Bottom;
        var above = panel.MidY < visible.MidY ? fitsAbove || !fitsBelow : fitsAbove && !fitsBelow;
        return above ? ButtonEdge.Top : ButtonEdge.Bottom;
    }

    /// <summary>
    /// The panel's frame for a wanted editor <paramref name="size"/> (the sidebar excluded), anchored to
    /// <paramref name="button"/> on <paramref name="edge"/>: it opens upward from a bottom button and downward from a top
    /// one, the editor part centred on the button's x and a <paramref name="sidebar"/> wide strip on its left, and stays
    /// inside <paramref name="visible"/>, <see cref="ScreenInset"/> from its edges (so near the left edge the whole frame is
    /// pushed right, away from it). The size is clamped to at least <see cref="MinPanelSize"/> (its width plus
    /// <paramref name="sidebar"/>), at most that inset width and the height left beyond the button (so the panel never
    /// covers it). Used on open.
    /// </summary>
    public static ScreenRect PanelFrame(ScreenSize size, ScreenRect button, ButtonEdge edge, ScreenRect visible,
        double sidebar = 0)
    {
        var area = PanelArea(visible);
        var width = Math.Min(Math.Max(size.Width, MinPanelSize.Width) + sidebar, area.Width);
        var editorWidth = width - sidebar;
        var x = Math.Min(Math.Max(button.MidX - editorWidth / 2 - sidebar, area.Left), area.Right - width);
        var (y, height) = AnchoredSpan(size.Height, button, edge, area);
        return new ScreenRect(x, y, width, height);
    }

    /// <summary>
    /// The middle x of <paramref name="frame"/>'s editor part, right of a <paramref name="sidebar"/> wide strip: where the
    /// button goes for a panel moved to <paramref name="frame"/>, so <see cref="PanelFrame"/> gives that frame back.
    /// </summary>
    public static double EditorMidX(ScreenRect frame, double sidebar) => frame.MidX + sidebar / 2;

    /// <summary>
    /// The panel's frame during a live resize, from the frame <paramref name="proposed"/> for the drag: the button-side edge
    /// goes back to its anchor (so a drag of that edge grows the far one instead), the height is clamped as in
    /// <see cref="PanelFrame"/>, and the x edges stay where the drag put them (the non-dragged one fixed, not re-centred on
    /// the button), cut <see cref="ScreenInset"/> inside the work area's sides. A panel left narrower than
    /// <see cref="MinPanelSize"/> (its width plus <paramref name="sidebar"/>) by that cut (only one pushed off-screen) is
    /// shifted back in.
    /// </summary>
    public static ScreenRect LiveResizedPanelFrame(ScreenRect proposed, ScreenRect button, ButtonEdge edge, ScreenRect visible,
        double sidebar = 0)
    {
        var area = PanelArea(visible);
        var minWidth = MinPanelSize.Width + sidebar;
        var left = Math.Max(proposed.Left, area.Left);
        var right = Math.Min(proposed.Right, area.Right);
        if (right - left < minWidth)
        {
            var width = Math.Min(minWidth, area.Width);
            left = Math.Min(Math.Max(proposed.Left, area.Left), area.Right - width);
            right = left + width;
        }
        var (y, height) = AnchoredSpan(proposed.Height, button, edge, area);
        return new ScreenRect(left, y, right - left, height);
    }

    /// <summary>
    /// The panel's y and height for a <paramref name="wanted"/> height: at least <see cref="MinPanelSize"/>'s, at most the
    /// room beyond the button and the area's height, starting <see cref="PanelGap"/> past the button, inside
    /// <paramref name="area"/>.
    /// </summary>
    private static (double Y, double Height) AnchoredSpan(double wanted, ScreenRect button, ButtonEdge edge, ScreenRect area)
    {
        var room = edge == ButtonEdge.Bottom
            ? button.Top - PanelGap - area.Top
            : area.Bottom - (button.Bottom + PanelGap);
        var height = Math.Min(Math.Min(Math.Max(wanted, MinPanelSize.Height), Math.Max(room, MinPanelSize.Height)), area.Height);
        var anchoredY = edge == ButtonEdge.Bottom ? button.Top - PanelGap - height : button.Bottom + PanelGap;
        return (Math.Min(Math.Max(anchoredY, area.Top), area.Bottom - height), height);
    }

    /// <summary>
    /// The part of <paramref name="visible"/> the panel stays in: <see cref="ScreenInset"/> from each edge, or all of it on a
    /// display too small for the inset and <see cref="MinPanelSize"/>.
    /// </summary>
    private static ScreenRect PanelArea(ScreenRect visible)
    {
        var area = visible.Inset(ScreenInset);
        return area.Width >= MinPanelSize.Width && area.Height >= MinPanelSize.Height ? area : visible;
    }

    /// <summary>How far a button of <paramref name="length"/> can move along a work area side of <paramref name="visibleLength"/>.</summary>
    private static double TrackLength(double visibleLength, double length) =>
        Math.Max(visibleLength - 2 * ScreenInset - length, 0);
}
