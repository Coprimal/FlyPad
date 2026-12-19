// One press of the global shortcut is one toggle. Ported from EchoDiar's ShortcutPressFilter / KeyRepeat (QA 18.2 there: holding a
// portal shortcut started 13 recordings, as GNOME sends Activated again for each key repeat).
namespace FlyPad.Linux.Core.Hotkeys;

/// <summary>
/// How long the GlobalShortcuts portal can stay silent while a shortcut is still held, from the user's keyboard settings
/// (<c>org.gnome.desktop.peripherals.keyboard</c>). GNOME sends <c>Activated</c> at the press, again after <c>delay</c>, then
/// every <c>repeat-interval</c>. Milliseconds.
/// </summary>
public static class KeyRepeat
{
    /// <summary>The longest repeat delay GNOME's settings offer.</summary>
    public const long MaxDelay = 2000;

    /// <summary>For a repeat that comes late.</summary>
    public const long Margin = 250;

    /// <summary>With key repeat off nothing tells a held key from a released one: a short time, for the keys to go up.</summary>
    public const long NoRepeatWait = 400;

    /// <summary>When the settings can't be read: longer than any delay GNOME offers.</summary>
    public const long UnknownWait = MaxDelay + Margin;

    /// <summary>
    /// The silence after a shortcut's last <c>Activated</c> that means its keys are up. Null or out-of-range values (more than
    /// a minute) give <see cref="UnknownWait"/>.
    /// </summary>
    public static long ReleaseWait(bool? repeat, uint? delay, uint? interval)
    {
        if (repeat == false) return NoRepeatWait;
        if (repeat != true || delay is not <= 60_000 || interval is not <= 60_000) return UnknownWait;
        return Math.Max(delay.Value, interval.Value) + Margin;
    }
}

/// <summary>
/// An <c>Activated</c> counts as a press only when the shortcut is not held (no <c>Deactivated</c> since its last
/// <c>Activated</c>, and the last <c>Activated</c> is older than <see cref="HeldWait"/>), it does not follow a
/// <c>Deactivated</c> at once (a repeat sent as a release and a press), and the last counted press is <see cref="MinPressGap"/>
/// old. A shortcut whose <c>Deactivated</c> never comes (GNOME sends none when a modifier goes up before the key) counts as
/// released <see cref="HeldWait"/> after its last <c>Activated</c>. Times in milliseconds of one monotonic clock. Not thread-safe.
/// </summary>
public sealed class ShortcutPressFilter
{
    /// <summary>A <c>Deactivated</c> this close before an <c>Activated</c> is a key repeat, not a release.</summary>
    public const long RepeatPairGap = 40;

    /// <summary>The shortest time between two counted presses of one shortcut.</summary>
    public const long MinPressGap = 400;

    private const long Never = long.MinValue / 2;

    private bool _held;
    private long _lastActivated = Never;
    private long _lastDeactivated = Never;
    private long _lastPress = Never;

    /// <summary>No <c>Activated</c> for this long: a held shortcut was released (<see cref="KeyRepeat.ReleaseWait"/>).</summary>
    public long HeldWait { get; set; } = KeyRepeat.UnknownWait;

    /// <summary>The portal's <c>Activated</c> at <paramref name="now"/>: whether it is a press.</summary>
    public bool Activated(long now)
    {
        var press = !(_held && now - _lastActivated < HeldWait)
            && !(!_held && now - _lastDeactivated < RepeatPairGap)
            && now - _lastPress >= MinPressGap;
        _held = true;
        _lastActivated = now;
        if (press) _lastPress = now;
        return press;
    }

    /// <summary>The portal's <c>Deactivated</c> at <paramref name="now"/>: the keys were released.</summary>
    public void Deactivated(long now)
    {
        _held = false;
        _lastDeactivated = now;
    }
}
