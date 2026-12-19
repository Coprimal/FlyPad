namespace FlyPad.Linux.Core.Tray;

/// <summary>The tray icon's pixels (no GTK): the app logo as a StatusNotifierItem pixmap, with a download badge while an update waits.</summary>
public static class TrayPixmap
{
    /// <summary>The sizes the item offers; the host picks the nearest.</summary>
    public static readonly int[] Sizes = [22, 32, 48];

    /// <summary>
    /// <paramref name="rgba"/> (straight alpha, <paramref name="size"/> by <paramref name="size"/>) as the item's <c>a(iiay)</c>
    /// bytes: ARGB32 in network byte order, so A, R, G, B per pixel. With <paramref name="badge"/>, a white disc holding a green
    /// disc with a white down arrow covers the bottom-right corner (macOS draws the same).
    /// </summary>
    public static byte[] ToArgb(byte[] rgba, int size, bool badge)
    {
        if (rgba.Length != size * size * 4) throw new ArgumentException("The pixels do not match the size.", nameof(rgba));
        var data = new byte[rgba.Length];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            data[i] = rgba[i + 3];
            data[i + 1] = rgba[i];
            data[i + 2] = rgba[i + 1];
            data[i + 3] = rgba[i + 2];
        }
        if (badge) DrawBadge(data, size);
        return data;
    }

    private static void DrawBadge(byte[] data, int size)
    {
        var radius = size * 0.28;
        var cx = size - radius - 0.5;
        var cy = size - radius - 0.5;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x + 0.5 - cx;
                var dy = y + 0.5 - cy;
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance > radius) continue;
                // White rim, green disc, white arrow.
                var (r, g, b) = distance > radius - Math.Max(1, size / 22.0) ? ((byte)255, (byte)255, (byte)255)
                    : IsArrow(dx / radius, dy / radius) ? ((byte)255, (byte)255, (byte)255)
                    : ((byte)26, (byte)127, (byte)55);
                var i = (y * size + x) * 4;
                (data[i], data[i + 1], data[i + 2], data[i + 3]) = (255, r, g, b);
            }
        }
    }

    /// <summary>A down arrow in the badge's unit square (-1..1): a shaft and a head.</summary>
    private static bool IsArrow(double x, double y) =>
        (Math.Abs(x) <= 0.17 && y is >= -0.55 and <= 0.1) || (y is > 0.1 and <= 0.55 && Math.Abs(x) <= 0.55 - (y - 0.1) * 1.2 + 0.0);
}
