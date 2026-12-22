using FlyPad.Core;
using FlyPad.Linux.Services;
using FlyPad.Linux.Windowing;

namespace FlyPad.Linux.Float;

/// <summary>The button's frame and side and the work area of its monitor, in logical px: what the panel anchors to.</summary>
internal readonly record struct PanelAnchor(ScreenRect Button, ButtonEdge Edge, ScreenRect Work);

/// <summary>
/// The panel: an undecorated, rounded ARGB window holding a card (a tab row on top, then the body). It resizes by
/// its own edge and corner handles (thin transparent widgets over the card, so the WebView cannot take their pointer
/// events): the button-side edge stays at its anchor and the size is clamped (EdgeSnap.LiveResizedPanelFrame). A drag on
/// the tab row's empty space moves it (<see cref="Moving"/>: the controller takes the button along). A double-click on a
/// resize border does nothing (the macOS bug in docs/later/ is not reproduced). Mac: App/Float/EditorPanel.swift;
/// Windows: the PanelController's size and move loop. UI thread only.
/// </summary>
internal sealed class PanelWindow
{
    /// <summary>Width of an edge handle, in logical px.</summary>
    private const int Edge = 6;

    /// <summary>Side of a corner handle, in logical px.</summary>
    private const int Corner = 14;

    private readonly Func<PanelAnchor> _anchor;
    private readonly X11Window _x11;
    private readonly Gtk.Box _body = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private bool _firstFrameQueued;

    public PanelWindow(Func<PanelAnchor> anchor, bool noInput)
    {
        _anchor = anchor;
        // A plain Gtk.Window, as the button and the S2 spike: an Adw.Window is client-decorated and GTK starts its own
        // compositor-driven resize from its outer rim, before FlyPad's handles (no anchor, no saved size).
        Window = Gtk.Window.New();
        Window.SetTitle("FlyPad");
        Window.SetDecorated(false);
        Window.SetResizable(true);
        Window.SetDefaultSize((int)EdgeSnap.DefaultPanelSize.Width, (int)EdgeSnap.DefaultPanelSize.Height);
        Window.AddCssClass("fp-panel");
        _x11 = new X11Window(Window, noInput);

        var card = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        card.AddCssClass("fp-card");
        // GTK CSS has no "overflow" property: clip the WebView to the card's rounded corners here.
        card.SetOverflow(Gtk.Overflow.Hidden);
        TabRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        TabRow.AddCssClass("fp-tabrow");
        var spacer = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        spacer.SetHexpand(true);
        TabRow.Append(spacer);
        MoveByDrag(spacer);
        card.Append(TabRow);
        _body.SetVexpand(true);
        card.Append(_body);

        var overlay = Gtk.Overlay.New();
        overlay.SetChild(card);
        AddHandles(overlay);
        Window.SetChild(overlay);

        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (_, args) =>
        {
            if (args.Keyval != 0xff1b) return false; // GDK_KEY_Escape
            // A popover, menu, dialog or rename field is open: it takes the Escape (the panel stays).
            if (EscapePassThrough?.Invoke() == true) return false;
            EscapePressed?.Invoke();
            return true;
        };
        Window.AddController(keys);
        Window.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "is-active") ActiveChanged?.Invoke(Window.IsActive);
        };
    }

    public Gtk.Window Window { get; }

    /// <summary>The row above the body; its last child is an empty space that moves the panel (the tabs go before it).</summary>
    public Gtk.Box TabRow { get; }

    public bool IsShown => Window.GetVisible();

    public bool IsActive => Window.IsActive;

    /// <summary>The panel's frame in logical px; null before its first show.</summary>
    public ScreenRect? Frame => _x11.Frame();

    public void SetBody(Gtk.Widget body) => _body.Append(body);

    /// <summary>The width last asked for the panel, in logical px (the default one before the first show). Known before the
    /// window manager applies it, unlike <see cref="Frame"/>.</summary>
    public double Width { get; private set; } = EdgeSnap.DefaultPanelSize.Width;

    /// <summary>The panel is about to take a new <see cref="Width"/> (show, placement, live resize): the body lays out for it
    /// first, so its minimum never holds the window wider.</summary>
    public event Action? WidthChanging;

    /// <summary>The window became (in)active.</summary>
    public event Action<bool>? ActiveChanged;

    /// <summary>Escape was pressed in the panel.</summary>
    public event Action? EscapePressed;

    /// <summary>True while Escape belongs to something open inside the panel (a popover, a dialog, the rename field).</summary>
    public Func<bool>? EscapePassThrough { get; set; }

    /// <summary>A resize ended; the size in logical px, rounded.</summary>
    public event Action<ScreenSize>? Resized;

    /// <summary>A tab-row move started.</summary>
    public event Action? MoveStarted;

    /// <summary>The tab row moves the panel: its frame now, in logical px.</summary>
    public event Action<ScreenRect>? Moving;

    /// <summary>The tab-row move ended.</summary>
    public event Action? MoveEnded;

    /// <summary>A double-click on the tab row's empty space (the size goes back to the default).</summary>
    public event Action? ResetSizeRequested;

    /// <summary>The first frame of the shown panel was painted: the placeholder is on screen, the editor may load now.</summary>
    public event Action? FirstFramePainted;

    /// <summary>
    /// Places the panel at <paramref name="frame"/> (logical px) and shows it. The X window is created and placed before the
    /// map, and again right after it (a window manager may place a window at its map). The frame of the card is the
    /// native placeholder; <see cref="FirstFramePainted"/> follows once it is painted.
    /// </summary>
    public void Present(ScreenRect frame)
    {
        var scale = Displays.Scale();
        SetWidth(frame.Width);
        Window.SetDefaultSize((int)Math.Round(frame.Width), (int)Math.Round(frame.Height));
        _x11.EnsureRealized();
        _x11.MoveResize(frame, scale);
        Window.Present();
        _x11.MoveResize(frame, scale);
        WaitForFirstFrame();
    }

    public void SetFrame(ScreenRect frame)
    {
        SetWidth(frame.Width);
        _x11.MoveResize(frame, Displays.Scale());
    }

    private void SetWidth(double width)
    {
        if (width == Width) return;
        Width = width;
        WidthChanging?.Invoke();
    }

    public void Hide() => Window.SetVisible(false);

    public void ActivateAsPager() => _x11.ActivateAsPager();

    // ---- First frame -------------------------------------------------------------------------------------------

    private void WaitForFirstFrame()
    {
        if (_firstFrameQueued) return;
        _firstFrameQueued = true;
        var raised = false;
        void Raise()
        {
            if (raised) return;
            raised = true;
            _firstFrameQueued = false;
            FirstFramePainted?.Invoke();
        }
        var clock = Window.GetFrameClock();
        GObject.SignalHandler<Gdk.FrameClock>? handler = null;
        if (clock is not null)
        {
            handler = (_, _) =>
            {
                clock.OnAfterPaint -= handler;
                Raise();
            };
            clock.OnAfterPaint += handler;
        }
        // A frame clock that never paints (the map was refused) must not hold the editor back for ever.
        Ui.After(TimeSpan.FromMilliseconds(250), Raise);
    }

    // ---- Move by the tab row ----------------------------------------------------------------------------------

    private void MoveByDrag(Gtk.Widget handle)
    {
        var drag = Gtk.GestureDrag.New();
        drag.SetButton(1);
        (int X, int Y) pointerStart = default;
        ScreenRect start = default;
        var scale = 1.0;
        var active = false;
        drag.OnDragBegin += (_, _) =>
        {
            if (_x11.Frame() is not { } frame) return;
            scale = Displays.Scale();
            pointerStart = X11Window.PointerInX();
            start = frame;
            active = true;
            MoveStarted?.Invoke();
        };
        drag.OnDragUpdate += (_, _) =>
        {
            if (!active) return;
            var (x, y) = X11Window.PointerInX();
            var moved = new ScreenRect(start.X + (x - pointerStart.X) / scale, start.Y + (y - pointerStart.Y) / scale, start.Width, start.Height);
            _x11.MoveTo(moved.X, moved.Y, scale);
            Moving?.Invoke(moved);
        };
        drag.OnDragEnd += (_, _) =>
        {
            if (!active) return;
            active = false;
            MoveEnded?.Invoke();
        };
        handle.AddController(drag);

        var click = Gtk.GestureClick.New();
        click.SetButton(1);
        click.OnPressed += (_, args) =>
        {
            if (args.NPress == 2) ResetSizeRequested?.Invoke();
        };
        handle.AddController(click);
    }

    // ---- Resize by the edges and corners ------------------------------------------------------------------------

    [Flags]
    private enum Side { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }

    private void AddHandles(Gtk.Overlay overlay)
    {
        // Edges first, corners after: a corner wins where they overlap.
        (Side Side, Gtk.Align H, Gtk.Align V, int W, int Ht, string Cursor)[] handles =
        [
            (Side.Left, Gtk.Align.Start, Gtk.Align.Fill, Edge, -1, "w-resize"),
            (Side.Right, Gtk.Align.End, Gtk.Align.Fill, Edge, -1, "e-resize"),
            (Side.Top, Gtk.Align.Fill, Gtk.Align.Start, -1, Edge, "n-resize"),
            (Side.Bottom, Gtk.Align.Fill, Gtk.Align.End, -1, Edge, "s-resize"),
            (Side.Left | Side.Top, Gtk.Align.Start, Gtk.Align.Start, Corner, Corner, "nw-resize"),
            (Side.Right | Side.Top, Gtk.Align.End, Gtk.Align.Start, Corner, Corner, "ne-resize"),
            (Side.Left | Side.Bottom, Gtk.Align.Start, Gtk.Align.End, Corner, Corner, "sw-resize"),
            (Side.Right | Side.Bottom, Gtk.Align.End, Gtk.Align.End, Corner, Corner, "se-resize"),
        ];
        foreach (var (side, h, v, w, height, cursor) in handles)
        {
            var handle = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
            handle.SetHalign(h);
            handle.SetValign(v);
            handle.SetSizeRequest(w, height);
            handle.SetCursorFromName(cursor);
            ResizeByDrag(handle, side);
            overlay.AddOverlay(handle);
        }
    }

    private void ResizeByDrag(Gtk.Widget handle, Side side)
    {
        var drag = Gtk.GestureDrag.New();
        drag.SetButton(1);
        (int X, int Y) pointerStart = default;
        ScreenRect start = default;
        var scale = 1.0;
        var active = false;
        ScreenRect? last = null;
        drag.OnDragBegin += (_, _) =>
        {
            if (_x11.Frame() is not { } frame) return;
            scale = Displays.Scale();
            pointerStart = X11Window.PointerInX();
            start = frame;
            active = true;
            last = null;
        };
        drag.OnDragUpdate += (_, _) =>
        {
            if (!active) return;
            var (x, y) = X11Window.PointerInX();
            var dx = (x - pointerStart.X) / scale;
            var dy = (y - pointerStart.Y) / scale;
            var left = start.Left + (side.HasFlag(Side.Left) ? dx : 0);
            var right = start.Right + (side.HasFlag(Side.Right) ? dx : 0);
            var top = start.Top + (side.HasFlag(Side.Top) ? dy : 0);
            var bottom = start.Bottom + (side.HasFlag(Side.Bottom) ? dy : 0);
            var proposed = new ScreenRect(left, top, right - left, bottom - top);
            var anchor = _anchor();
            var frame = EdgeSnap.LiveResizedPanelFrame(proposed, anchor.Button, anchor.Edge, anchor.Work);
            SetWidth(frame.Width);
            _x11.MoveResize(frame, scale);
            last = frame;
        };
        void Finish(string how)
        {
            if (!active) return;
            active = false;
            Log.Event("resize drag ended", ("how", how), ("moved", last is not null));
            if (last is { } frame) Resized?.Invoke(new ScreenSize(Math.Round(frame.Width), Math.Round(frame.Height)));
        }
        drag.OnDragEnd += (_, _) => Finish("end");
        // A gesture cancelled while the window changes size under the pointer must still save the size.
        drag.OnCancel += (_, _) => Finish("cancel");
        handle.AddController(drag);
    }
}
