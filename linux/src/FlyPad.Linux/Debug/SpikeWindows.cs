#if DEBUG
using System.Text;
using FlyPad.Linux.Interop;

namespace FlyPad.Linux.Spikes;

/// <summary>
/// A GTK window on the X11 backend with EchoDiar's window hints: utility type, above, sticky, skip taskbar and pager,
/// no decorations, ARGB. XIDs come from GDK; the hints go through a private Xlib connection (Interop/X11.cs).
/// </summary>
internal sealed class FloatWindow
{
    private readonly bool _noInput;
    private readonly int _width;
    private readonly int _height;

    public FloatWindow(string name, int width, int height, bool noInput, Func<Gtk.Window, Gtk.Widget> content)
    {
        Name = name;
        _width = width;
        _height = height;
        _noInput = noInput;
        Win = Gtk.Window.New();
        Win.SetTitle("FlyPad " + name);
        Win.SetDecorated(false);
        Win.SetResizable(name != "button");
        Win.SetDefaultSize(width, height);
        Win.AddCssClass(name == "button" ? "fp-button" : "fp-panel");
        Win.SetChild(content(Win));
        // GDK creates the X window when GTK realizes the window (inside Present), before it maps it: the hints go in here.
        Win.OnRealize += (_, _) => ApplyHints();
        Win.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "is-active") Log.Line($"{Name} is-active={Win.IsActive} t={Log.Ms}");
        };
    }

    public string Name { get; }

    public Gtk.Window Win { get; }

    public nint Xid { get; private set; }

    /// <summary>The window was just realized (the X window exists, unmapped): read its XID and set the hints, before the first map.</summary>
    private void ApplyHints()
    {
        Xid = GdkX11.Xid(Win);
        Log.Line($"{Name} realized xid=0x{Xid:x}");
        X11.TryRun(d =>
        {
            SetLongs(d, "_NET_WM_WINDOW_TYPE", X11.XaAtom, X11.Atom(d, "_NET_WM_WINDOW_TYPE_UTILITY"));
            SetLongs(d, "_NET_WM_STATE", X11.XaAtom, X11.Atom(d, "_NET_WM_STATE_ABOVE"), X11.Atom(d, "_NET_WM_STATE_STICKY"),
                X11.Atom(d, "_NET_WM_STATE_SKIP_TASKBAR"), X11.Atom(d, "_NET_WM_STATE_SKIP_PAGER"));
            // MWM_HINTS_DECORATIONS (2) with no decorations.
            SetLongs(d, "_MOTIF_WM_HINTS", X11.Atom(d, "_MOTIF_WM_HINTS"), 2, 0, 0, 0, 0);
            // WM_HINTS: InputHint (1) with input = False: the window never takes the input focus on a click.
            if (_noInput) SetLongs(d, "WM_HINTS", X11.XaWmHints, 1, 0, 0, 0, 0, 0, 0, 0, 0);
            return 0;
        }, out _, out var error);
        Log.Line($"{Name} hints set x_error={error}");
    }

    private void SetLongs(nint display, string property, nint type, params nint[] items) =>
        X11.SetLongs(display, Xid, X11.Atom(display, property), type, items);

    /// <summary>Maps the window; the first call may place it at logical <c>x y</c>.</summary>
    public void Present(string[] position)
    {
        Win.Present();
        UI.After(250, () =>
        {
            // The window manager has mapped it: say again what the property alone may not have achieved.
            X11.TryRun(d =>
            {
                X11.SendToRoot(d, Xid, X11.Atom(d, "_NET_WM_STATE"), 1, X11.Atom(d, "_NET_WM_STATE_ABOVE"), X11.Atom(d, "_NET_WM_STATE_STICKY"));
                X11.SendToRoot(d, Xid, X11.Atom(d, "_NET_WM_STATE"), 1, X11.Atom(d, "_NET_WM_STATE_SKIP_TASKBAR"), X11.Atom(d, "_NET_WM_STATE_SKIP_PAGER"));
                return 0;
            }, out _, out _);
            // GDK rewrites WM_HINTS when it maps the window (input = True): say input = False again, after the map.
            if (_noInput)
            {
                X11.TryRun(d =>
                {
                    SetLongs(d, "WM_HINTS", X11.XaWmHints, 1, 0, 0, 0, 0, 0, 0, 0, 0);
                    return 0;
                }, out _, out _);
                // With input = False, WM_TAKE_FOCUS would still let the window take the focus on a click (ICCCM "globally active").
                RemoveTakeFocus();
            }
            if (position.Length >= 2 && int.TryParse(position[0], out var x) && int.TryParse(position[1], out var y)) MoveTest(x, y);
            else UI.After(200, Dump);
        });
    }

    /// <summary>Moves to logical (x, y) (X px = logical × Xft.dpi / 96) and reports where the window really is.</summary>
    public void MoveTest(int logicalX, int logicalY)
    {
        var k = Xft.Dpi() / 96.0;
        var x = (int)Math.Round(logicalX * k);
        var y = (int)Math.Round(logicalY * k);
        X11.TryRun(d => X11.XMoveWindow(d, Xid, x, y), out _, out var error);
        UI.After(250, () =>
        {
            var (ax, ay) = RootPosition();
            var errX = Math.Abs(ax - x) / k;
            var errY = Math.Abs(ay - y) / k;
            Log.Line($"pos {Name} target_logical=({logicalX},{logicalY}) k={k:0.###} target_x=({x},{y}) actual_x=({ax},{ay}) err_logical=({errX:0.##},{errY:0.##}) x_error={error}");
            Dump();
        });
    }

    public (int X, int Y) RootPosition() => X11.Run(d =>
    {
        X11.XTranslateCoordinates(d, Xid, X11.Root(d), 0, 0, out var rx, out var ry, out _);
        return (rx, ry);
    }, (-1, -1));

    /// <summary>EWMH activation as a pager (source 2), with a real server timestamp: the fallback when Present() was refused.</summary>
    public void ActivateAsPager()
    {
        X11.TryRun(d =>
        {
            var time = X11.ServerTime(d);
            X11.SendToRoot(d, Xid, X11.Atom(d, "_NET_ACTIVE_WINDOW"), 2, time, 0);
            return 0;
        }, out _, out var error);
        Log.Line($"{Name} _NET_ACTIVE_WINDOW source=pager sent x_error={error}");
    }

    /// <summary>Removes WM_TAKE_FOCUS from WM_PROTOCOLS: with input=False that makes the window "no input" (ICCCM), not "globally active".</summary>
    public void RemoveTakeFocus()
    {
        X11.TryRun(d =>
        {
            var protocols = X11.GetLongs(d, Xid, X11.Atom(d, "WM_PROTOCOLS"), X11.XaAtom) ?? [];
            var take = X11.Atom(d, "WM_TAKE_FOCUS");
            X11.SetLongs(d, Xid, X11.Atom(d, "WM_PROTOCOLS"), X11.XaAtom, protocols.Where(a => a != take).ToArray());
            return 0;
        }, out _, out var error);
        Log.Line($"{Name} WM_TAKE_FOCUS removed x_error={error}");
    }

    public void Dump()
    {
        if (Xid == 0)
        {
            Log.Line($"dump {Name} not realized yet");
            return;
        }
        var text = X11.Run(d =>
        {
            string Atoms(string property, nint type)
            {
                var items = X11.GetLongs(d, Xid, X11.Atom(d, property), type);
                return items is null ? "(unset)" : "[" + string.Join(",", items.Select(a => X11.AtomName(d, a) ?? a.ToString())) + "]";
            }
            string Numbers(string property, nint type)
            {
                var items = X11.GetLongs(d, Xid, X11.Atom(d, property), type);
                return items is null ? "(unset)" : "[" + string.Join(",", items) + "]";
            }
            var sb = new StringBuilder();
            sb.Append($"xid=0x{Xid:x} mapped={(X11.Exists(d, Xid, out var mapped) && mapped)}");
            sb.Append(" type=" + Atoms("_NET_WM_WINDOW_TYPE", X11.XaAtom));
            sb.Append(" state=" + Atoms("_NET_WM_STATE", X11.XaAtom));
            sb.Append(" motif=" + Numbers("_MOTIF_WM_HINTS", X11.Atom(d, "_MOTIF_WM_HINTS")));
            sb.Append(" wm_hints=" + Numbers("WM_HINTS", X11.XaWmHints));
            sb.Append(" protocols=" + Atoms("WM_PROTOCOLS", X11.XaAtom));
            sb.Append(" frame_extents=" + Numbers("_NET_FRAME_EXTENTS", X11.XaCardinal));
            X11.XGetGeometry(d, Xid, out _, out var gx, out var gy, out var gw, out var gh, out _, out var depth);
            X11.XTranslateCoordinates(d, Xid, X11.Root(d), 0, 0, out var rx, out var ry, out _);
            sb.Append($" geometry={gw}x{gh} root_pos=({rx},{ry}) depth={depth}");
            sb.Append($" wm_class={X11.GetText(d, Xid, X11.Atom(d, "WM_CLASS"), X11.XaString)?.Replace('\0', '/')}");
            return sb.ToString();
        }, "x11 unavailable");
        Log.Line($"dump {Name} {text}");
    }
}

/// <summary>The panel: a card with a drag header, a chrome text entry, a body (placeholder or the WebView) and a resize grip.</summary>
internal sealed class PanelWindow
{
    private readonly Func<WebHost?> _web;
    private Gtk.Box _body = null!;
    private Gtk.Label _placeholder = null!;

    public PanelWindow(Func<WebHost?> web)
    {
        _web = web;
        Window = new FloatWindow("panel", 520, 420, noInput: false, Build);
    }

    public FloatWindow Window { get; }

    public bool Visible { get; private set; }

    private Gtk.Widget Build(Gtk.Window win)
    {
        var card = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        card.AddCssClass("fp-card");

        var header = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        header.AddCssClass("fp-header");
        var title = Gtk.Label.New("FlyPad spike panel (drag here)");
        title.SetHexpand(true);
        title.SetXalign(0);
        header.Append(title);
        var entry = Gtk.Entry.New();
        entry.SetPlaceholderText("chrome entry");
        entry.OnChanged += (_, _) => Log.Line($"chrome entry changed chars={entry.GetText().Length}");
        header.Append(entry);
        header.Append(Gtk.Button.NewWithLabel("Pin"));
        card.Append(header);
        MoveByDrag(header);

        _body = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        _body.SetVexpand(true);
        _placeholder = Gtk.Label.New("(no WebView)");
        _placeholder.SetVexpand(true);
        _body.Append(_placeholder);
        card.Append(_body);

        var footer = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        var space = Gtk.Label.New("Settings  Quit  (More menu stand-in)");
        space.SetHexpand(true);
        space.SetXalign(0);
        footer.Append(space);
        var grip = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        grip.AddCssClass("fp-grip");
        grip.SetSizeRequest(18, 18);
        footer.Append(grip);
        card.Append(footer);
        ResizeByDrag(grip);

        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (_, args) =>
        {
            Log.Line($"panel key keyval=0x{args.Keyval:x} t={Log.Ms}");
            return false;
        };
        win.AddController(keys);
        DropFiles.Attach(win, "panel");
        return card;
    }

    public void AttachWeb(WebHost web)
    {
        if (web.View is null) web.Create();
        if (web.View!.GetParent() is not null) return;
        _body.Remove(_placeholder);
        _body.Append(web.View);
    }

    public void DetachWeb(WebHost web)
    {
        if (web.View?.GetParent() is not null) _body.Remove(web.View);
        _body.Append(_placeholder);
    }

    public void Show(string via)
    {
        if (_web() is { } web) AttachWeb(web);
        var first = !Visible;
        Window.Present([]);
        Visible = true;
        var t0 = Log.Ms;
        UI.After(300, () =>
        {
            var active = Window.Win.IsActive;
            Log.Line($"panel shown via={via} is-active={active} first={first} t={Log.Ms}");
            if (active) return;
            Window.ActivateAsPager();
            UI.After(300, () => Log.Line($"panel shown via={via} after-pager is-active={Window.Win.IsActive} t={Log.Ms}"));
        });
        _ = t0;
    }

    public void Hide()
    {
        Window.Win.SetVisible(false);
        Visible = false;
        Log.Line("panel hidden");
    }

    private void MoveByDrag(Gtk.Widget header)
    {
        var drag = Gtk.GestureDrag.New();
        (int X, int Y) pointerStart = default, windowStart = default;
        var times = new List<long>();
        drag.OnDragBegin += (_, _) =>
        {
            pointerStart = Pointer();
            windowStart = Window.RootPosition();
            times.Clear();
            times.Add(Log.Ms);
        };
        drag.OnDragUpdate += (_, _) =>
        {
            var pointer = Pointer();
            X11.TryRun(d => X11.XMoveWindow(d, Window.Xid, windowStart.X + pointer.X - pointerStart.X, windowStart.Y + pointer.Y - pointerStart.Y), out _, out _);
            times.Add(Log.Ms);
        };
        drag.OnDragEnd += (_, _) =>
        {
            LogDrag("drag-move", times, windowStart);
            var end = Window.RootPosition();
            Log.Line($"drag-move window_delta=({end.X - windowStart.X},{end.Y - windowStart.Y}) pointer_delta=({Pointer().X - pointerStart.X},{Pointer().Y - pointerStart.Y})");
        };
        header.AddController(drag);
    }

    private void ResizeByDrag(Gtk.Widget grip)
    {
        var drag = Gtk.GestureDrag.New();
        (int X, int Y) pointerStart = default;
        (uint W, uint H) sizeStart = default;
        var times = new List<long>();
        drag.OnDragBegin += (_, _) =>
        {
            pointerStart = Pointer();
            sizeStart = X11.Run(d =>
            {
                X11.XGetGeometry(d, Window.Xid, out _, out _, out _, out var w, out var h, out _, out _);
                return (w, h);
            }, (0u, 0u));
            times.Clear();
            times.Add(Log.Ms);
        };
        drag.OnDragUpdate += (_, _) =>
        {
            var pointer = Pointer();
            var k = Xft.Dpi() / 96.0;
            var w = (uint)Math.Max(360 * k, sizeStart.W + pointer.X - pointerStart.X);
            var h = (uint)Math.Max(240 * k, sizeStart.H + pointer.Y - pointerStart.Y);
            X11.TryRun(d => X11.XResizeWindow(d, Window.Xid, w, h), out _, out _);
            times.Add(Log.Ms);
        };
        drag.OnDragEnd += (_, _) =>
        {
            LogDrag("edge-resize", times, default);
            var size = X11.Run(d =>
            {
                X11.XGetGeometry(d, Window.Xid, out _, out _, out _, out var w, out var h, out _, out _);
                return (w, h);
            }, (0u, 0u));
            Log.Line($"edge-resize size_start={sizeStart.W}x{sizeStart.H} size_end={size.Item1}x{size.Item2}");
        };
        grip.AddController(drag);
    }

    private static (int X, int Y) Pointer() => X11.Run(d =>
    {
        X11.XQueryPointer(d, X11.Root(d), out _, out _, out var rx, out var ry, out _, out _, out _);
        return (rx, ry);
    }, (0, 0));

    private static void LogDrag(string what, List<long> times, (int, int) _)
    {
        if (times.Count < 2)
        {
            Log.Line($"{what} updates=0");
            return;
        }
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToList();
        Log.Line($"{what} updates={times.Count - 1} duration_ms={times[^1] - times[0]} avg_gap_ms={gaps.Average():0.#} max_gap_ms={gaps.Max()}");
    }
}
#endif
