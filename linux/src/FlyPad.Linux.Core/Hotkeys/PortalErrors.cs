namespace FlyPad.Linux.Core.Hotkeys;

/// <summary>Which portal errors mean "this desktop has no usable GlobalShortcuts portal" (the Settings fallback text applies) and which are worth another try.</summary>
public static class PortalErrors
{
    private static readonly HashSet<string> NoPortal = new(StringComparer.Ordinal)
    {
        "org.freedesktop.DBus.Error.ServiceUnknown",
        "org.freedesktop.DBus.Error.NameHasNoOwner",
        "org.freedesktop.DBus.Error.UnknownObject",
        "org.freedesktop.DBus.Error.UnknownInterface",
        "org.freedesktop.DBus.Error.UnknownMethod",
        "org.freedesktop.DBus.Error.NotSupported",
        // The portal refuses an app it cannot identify ("An app id is required").
        "org.freedesktop.portal.Error.NotAllowed",
    };

    /// <summary>True when <paramref name="dbusErrorName"/> latches the "unavailable" state; every other error (a timeout, a closed connection, a failed call) is retried.</summary>
    public static bool LatchesUnavailable(string? dbusErrorName) => dbusErrorName is not null && NoPortal.Contains(dbusErrorName);
}
