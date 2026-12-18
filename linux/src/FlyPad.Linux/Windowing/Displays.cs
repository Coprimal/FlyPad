using FlyPad.Core;
using FlyPad.Linux.Core.Windowing;
using FlyPad.Linux.Interop;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Windowing;

/// <summary>
/// One monitor in logical px (EdgeSnap's unit): <see cref="Bounds"/> and <see cref="WorkArea"/> (without the top bar),
/// both in the one logical space all monitors share (X px / <see cref="Scale"/>). <see cref="Key"/> is empty when GDK
/// gave no connector and model: such a monitor's placement is never saved.
/// </summary>
internal readonly record struct DisplayInfo(string Key, ScreenRect Bounds, ScreenRect WorkArea, double Scale);

/// <summary>
/// The monitors, from GDK's list (geometry x scale factor = X px) and the root window's <c>_NET_WORKAREA</c>, and the
/// scale from <c>Xft.dpi</c> (spike S2: read fresh from <c>RESOURCE_MANAGER</c>, never from the connection's cached copy).
/// UI thread only.
/// </summary>
internal static class Displays
{
    private static bool _watching;
    private static bool _changeQueued;

    /// <summary>The monitors or their scale changed (coalesced, raised on the main loop).</summary>
    public static event Action? Changed;

    /// <summary>X px per logical px, from <c>Xft.dpi</c>; 1 when it is unset.</summary>
    public static double Scale() => XScale.FromDpi(X11.Run(d =>
        XScale.ParseXftDpi(X11.GetText(d, X11.Root(d), X11.Atom(d, "RESOURCE_MANAGER"), X11.XaString)), null));

    /// <summary>Every monitor, the first one GDK lists first.</summary>
    public static List<DisplayInfo> All()
    {
        var scale = Scale();
        var work = WorkAreaInX();
        var displays = new List<DisplayInfo>();
        try
        {
            if (Gdk.Display.GetDefault()?.GetMonitors() is { } monitors)
            {
                for (uint i = 0; i < monitors.GetNItems(); i++)
                {
                    if (monitors.GetObject(i) is Gdk.Monitor monitor) displays.Add(Describe(monitor, scale, work));
                }
            }
        }
        catch (Exception error)
        {
            Log.Event("monitors unreadable", ("error", error.GetType().Name));
        }
        if (displays.Count == 0) displays.Add(Fallback(scale));
        return displays;
    }

    /// <summary>The connected monitor with <paramref name="key"/>, or null.</summary>
    public static DisplayInfo? Find(string? key) =>
        string.IsNullOrEmpty(key) ? null : All().Cast<DisplayInfo?>().FirstOrDefault(display => display!.Value.Key == key);

    public static DisplayInfo Primary() => All()[0];

    /// <summary>The monitor holding the logical point, else the nearest one.</summary>
    public static DisplayInfo Nearest(double x, double y)
    {
        var all = All();
        DisplayInfo best = all[0];
        var bestDistance = double.MaxValue;
        foreach (var display in all)
        {
            var b = display.Bounds;
            var dx = Math.Max(Math.Max(b.Left - x, x - b.Right), 0);
            var dy = Math.Max(Math.Max(b.Top - y, y - b.Bottom), 0);
            var distance = dx * dx + dy * dy;
            if (distance >= bestDistance) continue;
            best = display;
            bestDistance = distance;
        }
        return best;
    }

    /// <summary>The pointer in logical px (the root window's, all monitors).</summary>
    public static (double X, double Y) Pointer()
    {
        var scale = Scale();
        var (x, y) = X11Window.PointerInX();
        return (x / scale, y / scale);
    }

    /// <summary>The monitor under the pointer.</summary>
    public static DisplayInfo UnderPointer()
    {
        var (x, y) = Pointer();
        return Nearest(x, y);
    }

    /// <summary>Starts raising <see cref="Changed"/> when GDK's monitor list or a monitor's geometry changes.</summary>
    public static void Watch()
    {
        if (_watching) return;
        _watching = true;
        try
        {
            var monitors = Gdk.Display.GetDefault()?.GetMonitors();
            if (monitors is null) return;
            monitors.OnItemsChanged += (_, _) =>
            {
                Hook(monitors);
                Raise();
            };
            Hook(monitors);
        }
        catch (Exception error)
        {
            Log.Event("monitor watch failed", ("error", error.GetType().Name));
        }
    }

    private static readonly HashSet<nint> Hooked = [];

    private static void Hook(Gio.ListModel monitors)
    {
        for (uint i = 0; i < monitors.GetNItems(); i++)
        {
            if (monitors.GetObject(i) is not Gdk.Monitor monitor || !Hooked.Add(monitor.Handle.DangerousGetHandle())) continue;
            monitor.OnInvalidate += (_, _) => Raise();
        }
    }

    private static void Raise()
    {
        if (_changeQueued) return;
        _changeQueued = true;
        Ui.Post(() =>
        {
            _changeQueued = false;
            Changed?.Invoke();
        });
    }

    private static DisplayInfo Describe(Gdk.Monitor monitor, double scale, ScreenRect? workInX)
    {
        monitor.GetGeometry(out var geometry);
        var factor = Math.Max(monitor.GetScaleFactor(), 1);
        // GDK's X11 geometry is in X px / the integer scale factor: back to X px, then to logical px.
        var bounds = new ScreenRect(geometry.X * factor / scale, geometry.Y * factor / scale,
            geometry.Width * factor / scale, geometry.Height * factor / scale);
        var work = bounds;
        if (workInX is { } area)
        {
            var left = Math.Max(bounds.Left, area.Left / scale);
            var top = Math.Max(bounds.Top, area.Top / scale);
            var right = Math.Min(bounds.Right, area.Right / scale);
            var bottom = Math.Min(bounds.Bottom, area.Bottom / scale);
            // An unusable work area (no overlap) leaves the whole monitor.
            if (right > left && bottom > top) work = new ScreenRect(left, top, right - left, bottom - top);
        }
        return new DisplayInfo(XScale.MonitorKey(monitor.GetConnector(), monitor.GetModel()), bounds, work, scale);
    }

    /// <summary>The current desktop's work area in X px (<c>_NET_WORKAREA</c>), the union over monitors; null when unset.</summary>
    private static ScreenRect? WorkAreaInX() => X11.Run<ScreenRect?>(d =>
    {
        var areas = X11.GetLongs(d, X11.Root(d), X11.Atom(d, "_NET_WORKAREA"), X11.XaCardinal);
        if (areas is null || areas.Length < 4) return null;
        var desktop = X11.GetLongs(d, X11.Root(d), X11.Atom(d, "_NET_CURRENT_DESKTOP"), X11.XaCardinal) is [var current, ..]
            ? (int)current
            : 0;
        var at = desktop >= 0 && (desktop + 1) * 4 <= areas.Length ? desktop * 4 : 0;
        return new ScreenRect(areas[at], areas[at + 1], areas[at + 2], areas[at + 3]);
    }, null);

    /// <summary>The whole X screen as one monitor, when GDK lists none.</summary>
    private static DisplayInfo Fallback(double scale)
    {
        var (width, height) = X11.Run(d => (X11.XDisplayWidth(d, X11.XDefaultScreen(d)), X11.XDisplayHeight(d, X11.XDefaultScreen(d))),
            (1280, 720));
        var bounds = new ScreenRect(0, 0, width / scale, height / scale);
        return new DisplayInfo("", bounds, bounds, scale);
    }
}
