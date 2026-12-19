using FlyPad.Linux.Core.Tray;

namespace FlyPad.Linux.Tests.Tray;

public sealed class TrayPixmapTests
{
    private static byte[] Solid(int size, byte r, byte g, byte b, byte a)
    {
        var data = new byte[size * size * 4];
        for (var i = 0; i < data.Length; i += 4) (data[i], data[i + 1], data[i + 2], data[i + 3]) = (r, g, b, a);
        return data;
    }

    [Fact]
    public void RgbaBecomesArgbInNetworkByteOrder()
    {
        var argb = TrayPixmap.ToArgb(Solid(22, 10, 20, 30, 200), 22, badge: false);
        Assert.Equal(new byte[] { 200, 10, 20, 30 }, argb[..4]);
        Assert.Equal(22 * 22 * 4, argb.Length);
    }

    [Theory]
    [InlineData(22)]
    [InlineData(32)]
    [InlineData(48)]
    public void TheBadgeOnlyTouchesTheBottomRightCorner(int size)
    {
        var plain = TrayPixmap.ToArgb(Solid(size, 0, 0, 255, 255), size, badge: false);
        var badged = TrayPixmap.ToArgb(Solid(size, 0, 0, 255, 255), size, badge: true);
        var changed = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var i = (y * size + x) * 4;
                if (plain.AsSpan(i, 4).SequenceEqual(badged.AsSpan(i, 4))) continue;
                changed++;
                Assert.True(x >= size * 0.4 && y >= size * 0.4, "badge pixel outside the bottom-right corner");
            }
        }
        Assert.True(changed > size);
    }

    [Fact]
    public void ThePixelsMustMatchTheSize() => Assert.Throws<ArgumentException>(() => TrayPixmap.ToArgb(new byte[10], 22, false));
}
