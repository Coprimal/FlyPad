using FlyPad.Linux.Core.Hotkeys;

namespace FlyPad.Linux.Tests.Hotkeys;

// One action per press of the global shortcut, whether the repeats of a held key come as Activated only or as release and
// press pairs, and whether Deactivated comes at all.
public sealed class ShortcutPressFilterTests
{
    /// <summary>A 2.5 s hold with GNOME's repeat (500 ms delay, 30 ms interval): the repeat times after the first press.</summary>
    private static IEnumerable<long> Repeats(long start) { for (var t = start + 500; t <= start + 2500; t += 30) yield return t; }

    private static readonly long GnomeWait = KeyRepeat.ReleaseWait(true, 500, 30);

    [Fact]
    public void AHeldShortcutIsOnePress()
    {
        var filter = new ShortcutPressFilter { HeldWait = GnomeWait };
        Assert.True(filter.Activated(0));
        Assert.All(Repeats(0), t => Assert.False(filter.Activated(t)));
        filter.Deactivated(2510);
        Assert.True(filter.Activated(3000));
    }

    [Fact]
    public void RepeatsSentAsReleaseAndPressAreNoPresses()
    {
        var filter = new ShortcutPressFilter { HeldWait = GnomeWait };
        Assert.True(filter.Activated(0));
        foreach (var t in Repeats(0))
        {
            filter.Deactivated(t);
            Assert.False(filter.Activated(t + 1));
        }
    }

    [Fact]
    public void WithoutDeactivatedTheKeysCountAsReleasedAfterTheWait()
    {
        var filter = new ShortcutPressFilter { HeldWait = GnomeWait };
        Assert.True(filter.Activated(0));
        Assert.All(Repeats(0), t => Assert.False(filter.Activated(t)));
        var last = Repeats(0).Last();
        Assert.False(filter.Activated(last + GnomeWait - 1));
        Assert.True(filter.Activated(last + 3 * GnomeWait));
    }

    [Fact]
    public void ATapThatIsReleasedCanBePressedAgainAfterTheMinimumGap()
    {
        var filter = new ShortcutPressFilter { HeldWait = GnomeWait };
        Assert.True(filter.Activated(0));
        filter.Deactivated(60);
        Assert.False(filter.Activated(100)); // too soon after the release: a repeat pair
        filter.Deactivated(110);
        Assert.True(filter.Activated(ShortcutPressFilter.MinPressGap + 200));
    }

    [Theory]
    [InlineData(true, 500u, 30u, 750)]
    [InlineData(true, 2000u, 30u, 2250)]
    [InlineData(true, 200u, 1000u, 1250)]
    [InlineData(false, 500u, 30u, KeyRepeat.NoRepeatWait)]
    [InlineData(null, null, null, KeyRepeat.UnknownWait)]
    [InlineData(true, null, 30u, KeyRepeat.UnknownWait)]
    [InlineData(true, 99999u, 30u, KeyRepeat.UnknownWait)]
    public void TheWaitFollowsTheKeyboardSettings(bool? repeat, uint? delay, uint? interval, long expected) =>
        Assert.Equal(expected, KeyRepeat.ReleaseWait(repeat, delay, interval));
}
