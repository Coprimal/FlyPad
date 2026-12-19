using FlyPad.Linux.Core.Desktop;

namespace FlyPad.Linux.Core.Update;

/// <summary>How a found update reaches the user.</summary>
public enum UpdateRoute
{
    /// <summary>The AppImage downloads the new file and replaces its own.</summary>
    AppImage,

    /// <summary>The .deb updates through apt (its source is present and enabled).</summary>
    Apt,

    /// <summary>The user downloads the release (a .deb without its apt source, or a build run from a folder).</summary>
    Download,
}

/// <summary>The updater's pure decisions (no GTK, no I/O): when the next check runs and how an update is delivered.</summary>
public static class UpdatePolicy
{
    /// <summary>The first check after a start, or the soonest any check runs.</summary>
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    /// <summary>The wait before the next automatic check: a day after <paramref name="lastCheck"/> (none yet: the first delay),
    /// never less than the first delay and never more than a day, so a clock set back cannot postpone it.</summary>
    public static TimeSpan NextCheckDelay(DateTimeOffset now, DateTimeOffset? lastCheck)
    {
        if (lastCheck is not { } last) return FirstCheckDelay;
        var delay = last + CheckInterval - now;
        return delay < FirstCheckDelay ? FirstCheckDelay : delay > CheckInterval ? CheckInterval : delay;
    }

    /// <summary>The way an update reaches this install: an AppImage replaces itself; a .deb is left to apt while its source is
    /// on; anything else points to the releases page.</summary>
    public static UpdateRoute Route(InstallKind kind, bool aptSourceEnabled) => kind switch
    {
        InstallKind.AppImage => UpdateRoute.AppImage,
        InstallKind.Deb when aptSourceEnabled => UpdateRoute.Apt,
        _ => UpdateRoute.Download,
    };
}
