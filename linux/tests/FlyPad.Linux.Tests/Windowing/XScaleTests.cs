using FlyPad.Core;
using FlyPad.Linux.Core.Windowing;

namespace FlyPad.Linux.Tests.Windowing;

public class XScaleTests
{
    [Theory]
    [InlineData(1e-300)]
    [InlineData(5)]
    [InlineData(20000)]
    [InlineData(-96)]
    public void AbsurdDpiFallsBackToScale1(double dpi) => Assert.Equal(1.0, XScale.FromDpi(dpi));

    [Fact]
    public void Dpi192IsScale2() => Assert.Equal(2.0, XScale.FromDpi(XScale.ParseXftDpi("Xft.antialias:\t1\nXft.dpi:\t192\nXft.hinting:\t1\n")));

    [Fact]
    public void MissingDpiIsScale1()
    {
        Assert.Equal(1.0, XScale.FromDpi(XScale.ParseXftDpi(null)));
        Assert.Equal(1.0, XScale.FromDpi(XScale.ParseXftDpi("Xft.antialias:\t1\n")));
        Assert.Equal(1.0, XScale.FromDpi(XScale.ParseXftDpi("Xft.dpi:\tnot a number\n")));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1.5)]
    [InlineData(17, 25.5)]
    [InlineData(1919, 2878.5)]
    public void LogicalToXAndBackStaysWithinOnePixelAt150Percent(double logical, double expectedX)
    {
        var x = XScale.ToX(logical, 1.5);
        Assert.InRange(x, Math.Floor(expectedX), Math.Ceiling(expectedX));
        Assert.InRange(Math.Abs(XScale.ToLogical(x, 1.5) - logical), 0, 1);
    }

    [Fact]
    public void MonitorKeyIsConnectorPlusModel()
    {
        Assert.Equal("Virtual-1|QEMU Monitor", XScale.MonitorKey("Virtual-1", "QEMU Monitor"));
        Assert.Equal("", XScale.MonitorKey(null, " "));
    }

    // Mutter at 1.25, 1.333, 1.75 (X px = logical x 2 under XWayland) and at the integer scales: GDK's geometry is
    // X px / its integer factor, the logical bounds are X px / the scale.
    [Theory]
    [InlineData(1.0, 1, 3024, 1792, 3024, 1792)]
    [InlineData(1.25, 2, 1512, 896, 2419.2, 1433.6)]
    [InlineData(1.5, 2, 1512, 896, 2016, 1194.667)]
    [InlineData(2.0, 2, 1512, 896, 1512, 896)]
    public void MonitorBoundsAreXPxOverScale(double scale, int factor, double gdkW, double gdkH, double logicalW, double logicalH)
    {
        var bounds = XScale.MonitorBounds(0, 0, gdkW, gdkH, factor, scale);
        Assert.Equal(logicalW, bounds.Width, 2);
        Assert.Equal(logicalH, bounds.Height, 2);
        Assert.Equal(3024.0, gdkW * factor, 1);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.3333333)]
    [InlineData(1.75)]
    public void FractionalScaleBoundsRoundTripWithinOnePixel(double scale)
    {
        // XWayland rounds the X root up from logical x scale; GDK reports it divided by its integer factor (2).
        const double logicalW = 1512, logicalH = 896;
        var rootW = Math.Ceiling(logicalW * scale);
        var rootH = Math.Ceiling(logicalH * scale);
        var bounds = XScale.MonitorBounds(0, 0, rootW / 2, rootH / 2, 2, scale);
        Assert.InRange(Math.Abs(bounds.Width - logicalW), 0, 1);
        Assert.InRange(Math.Abs(bounds.Height - logicalH), 0, 1);
    }

    [Fact]
    public void WorkAreaIsClippedToTheMonitorInLogicalPx()
    {
        var bounds = new ScreenRect(0, 0, 1512, 896);
        var work = XScale.WorkArea(bounds, new ScreenRect(134, 64, 2890, 1728), 2.0);
        Assert.Equal(new ScreenRect(67, 32, 1445, 864), work);
    }

    [Fact]
    public void WorkAreaWithoutOverlapOrAreaIsTheWholeMonitor()
    {
        var bounds = new ScreenRect(0, 0, 1000, 600);
        Assert.Equal(bounds, XScale.WorkArea(bounds, null, 2.0));
        Assert.Equal(bounds, XScale.WorkArea(bounds, new ScreenRect(5000, 5000, 100, 100), 2.0));
    }
}
