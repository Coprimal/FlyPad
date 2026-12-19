using System.Globalization;
using FlyPad.Core;

namespace FlyPad.Linux.Core.Windowing;

/// <summary>
/// The scale between logical px (EdgeSnap's unit, the desktop's) and X px (what XWayland and Xlib use): X px = logical px
/// x <c>Xft.dpi</c> / 96 (spike S2). Pure, so the maths is tested on any machine.
/// </summary>
public static class XScale
{
    /// <summary>The scale for an <c>Xft.dpi</c> value: 192 gives 2; a missing or unusable value gives 1.</summary>
    public static double FromDpi(double? dpi) => dpi is >= 24 and <= 1000 ? dpi.Value / 96.0 : 1.0;

    /// <summary><c>Xft.dpi</c> from the root window's <c>RESOURCE_MANAGER</c> text (lines <c>name:\tvalue</c>); null when absent.</summary>
    public static double? ParseXftDpi(string? resources)
    {
        if (string.IsNullOrEmpty(resources)) return null;
        foreach (var line in resources.Split('\n'))
        {
            if (!line.StartsWith("Xft.dpi:", StringComparison.Ordinal)) continue;
            if (double.TryParse(line.AsSpan(8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dpi)) return dpi;
        }
        return null;
    }

    /// <summary>A length in logical px as X px.</summary>
    public static int ToX(double logical, double scale) => (int)Math.Round(logical * scale);

    /// <summary>A length in X px as logical px.</summary>
    public static double ToLogical(double x, double scale) => x / scale;

    /// <summary>
    /// A monitor's bounds in logical px from GDK's geometry (X px / the integer GDK scale factor: back to X px by
    /// <paramref name="factor"/>, then to logical px by <paramref name="scale"/>). Works for every <paramref name="scale"/>
    /// (1.25, 1.333, 1.75 as well as 1, 1.5, 2): the two factors differ whenever the scale is not the integer one.
    /// </summary>
    public static ScreenRect MonitorBounds(double x, double y, double width, double height, int factor, double scale)
    {
        var f = Math.Max(factor, 1);
        return new ScreenRect(x * f / scale, y * f / scale, width * f / scale, height * f / scale);
    }

    /// <summary>
    /// The work area of a monitor in logical px: <paramref name="areaInX"/> (the desktop's work area in X px) clipped to
    /// <paramref name="bounds"/>; the whole monitor when there is no area or it does not overlap the monitor.
    /// </summary>
    public static ScreenRect WorkArea(ScreenRect bounds, ScreenRect? areaInX, double scale)
    {
        if (areaInX is not { } area) return bounds;
        var left = Math.Max(bounds.Left, area.Left / scale);
        var top = Math.Max(bounds.Top, area.Top / scale);
        var right = Math.Min(bounds.Right, area.Right / scale);
        var bottom = Math.Min(bounds.Bottom, area.Bottom / scale);
        return right > left && bottom > top ? new ScreenRect(left, top, right - left, bottom - top) : bounds;
    }

    /// <summary>
    /// The stable key of a monitor (connector plus model, as spike S2 recorded), saved with the button's placement.
    /// Empty when GDK gave neither, which means "do not save".
    /// </summary>
    public static string MonitorKey(string? connector, string? model)
    {
        connector = connector?.Trim() ?? "";
        model = model?.Trim() ?? "";
        return connector.Length == 0 && model.Length == 0 ? "" : $"{connector}|{model}";
    }
}
