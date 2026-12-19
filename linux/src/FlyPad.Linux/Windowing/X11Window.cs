using FlyPad.Core;
using FlyPad.Linux.Core.Windowing;
using FlyPad.Linux.Interop;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Windowing;

/// <summary>
/// EchoDiar's X11 window hints on a GTK window (decisions.md, spike S2): utility type, above, sticky, skip taskbar and
/// pager, no decorations, <c>WM_CLASS FlyPad</c>. XIDs come from GDK (<see cref="GdkX11"/>); the hints go through the
/// private Xlib connection (<see cref="X11"/>). A window with <c>noInput</c> never takes the keyboard focus on a click
/// (<c>WM_HINTS input=False</c>, re-set after the map because GDK rewrites it then, and no <c>WM_TAKE_FOCUS</c>).
/// Positions and sizes are logical px (X px / <see cref="Displays.Scale"/>). UI thread only.
/// </summary>
internal sealed class X11Window
{
    private static bool _stylesLoaded;

    private readonly bool _noInput;

    public X11Window(Gtk.Window window, bool noInput)
    {
        Window = window;
        _noInput = noInput;
        LoadStyles();
        // GDK creates the X window when GTK realizes the window, before it maps it: the hints go in here.
        window.OnRealize += (_, _) => OnRealized();
        window.OnMap += (_, _) => OnMapped();
    }

    public Gtk.Window Window { get; }

    /// <summary>The X window; 0 until the GTK window is realized.</summary>
    public nint Xid { get; private set; }

    /// <summary>Creates the X window (unmapped), so it can be placed before it is shown.</summary>
    public void EnsureRealized()
    {
        if (Xid == 0) Window.Realize();
    }

    /// <summary>The window as an X-level rect in logical px; null while it has no X window.</summary>
    public ScreenRect? Frame()
    {
        if (Xid == 0) return null;
        var scale = Displays.Scale();
        return X11.Run<ScreenRect?>(d =>
        {
            X11.XGetGeometry(d, Xid, out _, out _, out _, out var width, out var height, out _, out _);
            X11.XTranslateCoordinates(d, Xid, X11.Root(d), 0, 0, out var x, out var y, out _);
            return new ScreenRect(x / scale, y / scale, width / scale, height / scale);
        }, null);
    }

    public void MoveTo(double x, double y, double scale)
    {
        if (Xid == 0) return;
        X11.TryRun(d => X11.XMoveWindow(d, Xid, Round(x, scale), Round(y, scale)), out _, out _);
    }

    public void MoveResize(ScreenRect frame, double scale)
    {
        if (Xid == 0) return;
        X11.TryRun(d => X11.XMoveResizeWindow(d, Xid, Round(frame.X, scale), Round(frame.Y, scale),
            (uint)Math.Max(1, Round(frame.Width, scale)), (uint)Math.Max(1, Round(frame.Height, scale))), out _, out _);
    }

    /// <summary>The pointer in X px on the root window.</summary>
    public static (int X, int Y) PointerInX() => X11.Run(d =>
    {
        X11.XQueryPointer(d, X11.Root(d), out _, out _, out var x, out var y, out _, out _, out _);
        return (x, y);
    }, (0, 0));

    /// <summary>EWMH activation as a pager (source 2) with a server timestamp: the fallback when Present() was not given the focus.</summary>
    public void ActivateAsPager()
    {
        if (Xid == 0) return;
        X11.TryRun(d =>
        {
            X11.SendToRoot(d, Xid, X11.Atom(d, "_NET_ACTIVE_WINDOW"), 2, X11.ServerTime(d), 0);
            return 0;
        }, out _, out var error);
        Log.Event("panel activated as pager", ("x_error", error));
    }

    private static int Round(double logical, double scale) => XScale.ToX(logical, scale);

    private void OnRealized()
    {
        Xid = GdkX11.Xid(Window);
        X11.TryRun(d =>
        {
            SetLongs(d, "_NET_WM_WINDOW_TYPE", X11.XaAtom, X11.Atom(d, "_NET_WM_WINDOW_TYPE_UTILITY"));
            SetLongs(d, "_NET_WM_STATE", X11.XaAtom, X11.Atom(d, "_NET_WM_STATE_ABOVE"), X11.Atom(d, "_NET_WM_STATE_STICKY"),
                X11.Atom(d, "_NET_WM_STATE_SKIP_TASKBAR"), X11.Atom(d, "_NET_WM_STATE_SKIP_PAGER"));
            // MWM_HINTS_DECORATIONS (2) with no decorations.
            SetLongs(d, "_MOTIF_WM_HINTS", X11.Atom(d, "_MOTIF_WM_HINTS"), 2, 0, 0, 0, 0);
            if (_noInput) NoInput(d);
            return 0;
        }, out _, out var error);
        Log.Event("window realized", ("x_error", error));
    }

    /// <summary>
    /// Mapped: say again what GDK's map may have undone (<c>WM_HINTS</c> input), and the state the window manager may have
    /// dropped. Once more shortly after, in case GDK's rewrite comes after its map signal.
    /// </summary>
    private void OnMapped()
    {
        AfterMap();
        Ui.After(TimeSpan.FromMilliseconds(120), AfterMap);
    }

    private void AfterMap()
    {
        if (Xid == 0) return;
        X11.TryRun(d =>
        {
            X11.SendToRoot(d, Xid, X11.Atom(d, "_NET_WM_STATE"), 1, X11.Atom(d, "_NET_WM_STATE_ABOVE"), X11.Atom(d, "_NET_WM_STATE_STICKY"));
            X11.SendToRoot(d, Xid, X11.Atom(d, "_NET_WM_STATE"), 1, X11.Atom(d, "_NET_WM_STATE_SKIP_TASKBAR"), X11.Atom(d, "_NET_WM_STATE_SKIP_PAGER"));
            if (_noInput) NoInput(d);
            return 0;
        }, out _, out _);
    }

    /// <summary>
    /// <c>WM_HINTS</c> with InputHint (1) and input = False, and <c>WM_TAKE_FOCUS</c> out of <c>WM_PROTOCOLS</c>: with
    /// input = False and the protocol the window would still be "globally active" and take the focus on a click (ICCCM).
    /// </summary>
    private void NoInput(nint d)
    {
        SetLongs(d, "WM_HINTS", X11.XaWmHints, 1, 0, 0, 0, 0, 0, 0, 0, 0);
        var protocols = X11.GetLongs(d, Xid, X11.Atom(d, "WM_PROTOCOLS"), X11.XaAtom) ?? [];
        var take = X11.Atom(d, "WM_TAKE_FOCUS");
        if (protocols.Contains(take))
            X11.SetLongs(d, Xid, X11.Atom(d, "WM_PROTOCOLS"), X11.XaAtom, protocols.Where(a => a != take).ToArray());
    }

    private void SetLongs(nint display, string property, nint type, params nint[] items) =>
        X11.SetLongs(display, Xid, X11.Atom(display, property), type, items);

    /// <summary>Loads <c>flypad.css</c> for the display, once.</summary>
    private static void LoadStyles()
    {
        if (_stylesLoaded) return;
        _stylesLoaded = true;
        try
        {
            var provider = Gtk.CssProvider.New();
            provider.LoadFromString(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "flypad.css")));
            Gtk.StyleContext.AddProviderForDisplay(Gdk.Display.GetDefault()!, provider, 600);
        }
        catch (Exception error)
        {
            Log.Event("styles not loaded", ("error", error.GetType().Name));
        }
    }
}
