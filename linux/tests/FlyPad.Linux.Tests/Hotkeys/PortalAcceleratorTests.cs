using FlyPad.Core.Settings;
using FlyPad.Linux.Core.Hotkeys;

namespace FlyPad.Linux.Tests.Hotkeys;

// The contract with the GlobalShortcuts portal: the settings' hotkey as a preferred_trigger (XDG shortcuts spec) and back,
// and the shortcut id that carries it.
public sealed class PortalAcceleratorTests
{
    [Theory]
    [InlineData(true, true, false, false, "Space", "CTRL+SHIFT+space")] // the default
    [InlineData(true, false, true, false, "R", "CTRL+ALT+r")]
    [InlineData(false, false, true, true, "F9", "ALT+LOGO+F9")]
    [InlineData(true, true, true, true, "5", "CTRL+ALT+SHIFT+LOGO+5")]
    [InlineData(false, false, false, false, "F24", "F24")]
    public void RoundTripsThroughThePortalTrigger(bool ctrl, bool shift, bool alt, bool win, string key, string trigger)
    {
        var hotkey = new Hotkey(ctrl, shift, alt, win, key);
        Assert.Equal(trigger, PortalAccelerator.ToTrigger(hotkey));
        Assert.True(PortalAccelerator.TryParse(trigger, out var parsed));
        Assert.Equal(hotkey, parsed);
    }

    [Theory]
    [InlineData("Comma")]
    [InlineData(";")]
    [InlineData("F25")]
    [InlineData("F0")]
    [InlineData("F01")]
    [InlineData("Enter")]
    [InlineData("")]
    public void AnUnsupportedKeyIsReportedAsUnsupported(string key)
    {
        var hotkey = new Hotkey(true, true, false, false, key);
        Assert.Null(PortalAccelerator.ToTrigger(hotkey));
        Assert.Null(PortalAccelerator.ShortcutId(hotkey));
    }

    [Theory]
    [InlineData("")]
    [InlineData("space")] // a bare key is a valid trigger; the rest are not ours
    [InlineData("CTRL+CTRL+space")]
    [InlineData("NUM+space")]
    [InlineData("CTRL+Space")]
    [InlineData("CTRL+a+b")]
    [InlineData("ctrl+space")]
    public void OnlyATriggerThisClassWritesIsAccepted(string trigger)
    {
        var parsed = PortalAccelerator.TryParse(trigger, out var hotkey);
        Assert.Equal(trigger == "space", parsed);
        if (parsed) Assert.Equal(new Hotkey(false, false, false, false, "Space"), hotkey);
    }

    [Fact]
    public void TheShortcutIdCarriesTheTriggerAndReadsBack()
    {
        var id = PortalAccelerator.ShortcutId(Hotkey.Default);
        Assert.Equal("toggle-CTRL-SHIFT-space", id);
        Assert.True(PortalAccelerator.TryParseShortcutId(id, out var hotkey));
        Assert.Equal(Hotkey.Default, hotkey);
    }

    [Fact]
    public void AChangedHotkeyIsANewShortcutId() =>
        Assert.NotEqual(PortalAccelerator.ShortcutId(Hotkey.Default), PortalAccelerator.ShortcutId(Hotkey.Default with { Key = "F5" }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1-CTRL-ALT-r")]
    [InlineData("toggle-")]
    [InlineData("toggle-NUM-space")]
    public void AForeignShortcutIdIsRejected(string? id) => Assert.False(PortalAccelerator.TryParseShortcutId(id, out _));

    [Fact]
    public void DescribeShowsTheKeysForSettings() =>
        Assert.Equal("Ctrl+Alt+Shift+Super+A", PortalAccelerator.Describe(new Hotkey(true, true, true, true, "a")));

    [Theory]
    [InlineData("Press <Shift><Control>space", "Ctrl+Shift+Space")] // GNOME's text
    [InlineData("<Control><Alt>m", "Ctrl+Alt+M")]
    [InlineData("<Super>F9", "Super+F9")]
    [InlineData("Ctrl+Shift+Space", "Ctrl+Shift+Space")] // another desktop's text stays
    [InlineData("Press a key", "Press a key")]
    [InlineData("<Hyper>x", "<Hyper>x")]
    [InlineData("<Control>", "<Control>")]
    public void PrettyTriggerReadsGnomesText(string text, string expected) => Assert.Equal(expected, PortalAccelerator.PrettyTrigger(text));
}

public sealed class PortalErrorsTests
{
    [Theory]
    [InlineData("org.freedesktop.DBus.Error.ServiceUnknown")]
    [InlineData("org.freedesktop.DBus.Error.UnknownMethod")]
    [InlineData("org.freedesktop.portal.Error.NotAllowed")]
    public void ANoPortalErrorLatchesUnavailable(string name) => Assert.True(PortalErrors.LatchesUnavailable(name));

    [Theory]
    [InlineData(null)]
    [InlineData("org.freedesktop.DBus.Error.NoReply")]
    [InlineData("org.freedesktop.DBus.Error.Timeout")]
    [InlineData("org.freedesktop.DBus.Error.Disconnected")]
    [InlineData("org.freedesktop.portal.Error.Failed")]
    public void AnyOtherErrorIsRetried(string? name) => Assert.False(PortalErrors.LatchesUnavailable(name));
}
