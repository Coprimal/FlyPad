using System.Globalization;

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
