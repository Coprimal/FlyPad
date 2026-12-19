using FlyPad.Linux.Core.Desktop;
using FlyPad.Linux.Core.Update;

namespace FlyPad.Linux.Tests.Update;

public sealed class UpdatePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NoCheckYetWaitsTheFirstDelay() =>
        Assert.Equal(UpdatePolicy.FirstCheckDelay, UpdatePolicy.NextCheckDelay(Now, null));

    [Fact]
    public void ACheckAnHourAgoWaitsTheRestOfTheDay() =>
        Assert.Equal(TimeSpan.FromHours(23), UpdatePolicy.NextCheckDelay(Now, Now.AddHours(-1)));

    [Fact]
    public void AnOverdueCheckRunsAfterTheFirstDelay() =>
        Assert.Equal(UpdatePolicy.FirstCheckDelay, UpdatePolicy.NextCheckDelay(Now, Now.AddDays(-5)));

    [Fact]
    public void AClockSetBackWaitsAtMostADay() =>
        Assert.Equal(UpdatePolicy.CheckInterval, UpdatePolicy.NextCheckDelay(Now, Now.AddDays(30)));

    [Theory]
    [InlineData(InstallKind.AppImage, false, UpdateRoute.AppImage)]
    [InlineData(InstallKind.AppImage, true, UpdateRoute.AppImage)]
    [InlineData(InstallKind.Deb, true, UpdateRoute.Apt)]
    [InlineData(InstallKind.Deb, false, UpdateRoute.Download)]
    [InlineData(InstallKind.Loose, true, UpdateRoute.Download)]
    public void RouteFollowsTheInstall(InstallKind kind, bool apt, UpdateRoute expected) =>
        Assert.Equal(expected, UpdatePolicy.Route(kind, apt));
}
