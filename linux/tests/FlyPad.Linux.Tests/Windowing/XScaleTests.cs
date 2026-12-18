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
}
