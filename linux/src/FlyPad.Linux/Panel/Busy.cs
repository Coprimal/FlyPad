using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

/// <summary>Keeps the panel from hiding (focus loss, Esc) while a popover or dialog of its own is open.</summary>
internal static class Busy
{
    /// <summary>One token while <paramref name="popover"/> is mapped; released when it unmaps, also when the panel hides under it.</summary>
    public static void Track(Gtk.Popover popover, Func<IDisposable> begin)
    {
        IDisposable? token = null;
        popover.OnMap += (_, _) => token ??= begin();
        popover.OnUnmap += (_, _) =>
        {
            token?.Dispose();
            token = null;
        };
    }

    /// <summary>Runs a signal handler body; a throw is logged, never raised into GTK.</summary>
    public static void Safe(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            Log.Event($"{what} failed", ("error", error.GetType().Name));
        }
    }
}
