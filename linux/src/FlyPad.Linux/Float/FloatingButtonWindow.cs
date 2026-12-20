using FlyPad.Core;
using FlyPad.Linux.Panel;
using FlyPad.Linux.Services;
using FlyPad.Linux.Windowing;

namespace FlyPad.Linux.Float;

/// <summary>
/// The button: a 44x44 round ARGB window with the logo (a static image) that never takes the keyboard focus. A press
/// that moves less than <see cref="ClickSlop"/> logical px is a click (<see cref="Clicked"/>); a longer one drags it, and
/// on release it stays where it was dropped, kept <see cref="EdgeSnap.ScreenInset"/> inside the monitor under the
/// pointer, panel's strip included (EdgeSnap), and saves the placement for that monitor's key. It sits on the monitor it was last dropped on, else
/// the first one (bottom-right by default), and is placed again when the monitors change. Mac: App/Float/FloatingButton.swift;
/// Windows: App/Float/FloatingButtonWindow.cs. UI thread only.
/// </summary>
internal sealed class FloatingButtonWindow
{
    /// <summary>The button's side, in logical px.</summary>
    public const double Size = 44;

    /// <summary>Movement under this, in logical px, between press and release is a click.</summary>
    public const double ClickSlop = 3;

    private readonly SettingsService _settings;
    private readonly Gtk.Window _window;
    private readonly X11Window _x11;
    private readonly Gtk.Widget _disc;
    private DisplayInfo _display;
    private bool _hidden;
    private bool _shown;
    private bool _pressed;
    private bool _dragging;
    /// <summary>Moved by a drag (the button's or the panel's) and not dropped yet: a monitor change does not re-place it.</summary>
    private bool _moving;
    /// <summary>The pointer and the window's top-left at the press, in X px.</summary>
    private (int X, int Y) _pointerStart;
    private (double X, double Y) _originStart;
    private double _scale = 1;

    public FloatingButtonWindow(SettingsService settings)
    {
        _settings = settings;
        _window = Gtk.Window.New();
        _window.SetTitle("FlyPad");
        _window.SetDecorated(false);
        _window.SetResizable(false);
        _window.SetDefaultSize((int)Size, (int)Size);
        _window.AddCssClass("fp-button");
        _x11 = new X11Window(_window, noInput: true);

        var disc = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        disc.AddCssClass("fp-disc");
        disc.SetOverflow(Gtk.Overflow.Hidden);
        var logo = Gtk.Picture.NewForFilename(Path.Combine(AppContext.BaseDirectory, "logo_256.png"));
        logo.SetCanShrink(true);
        logo.SetContentFit(Gtk.ContentFit.Contain);
        logo.SetMarginTop(2);
        logo.SetMarginBottom(2);
        logo.SetMarginStart(2);
        logo.SetMarginEnd(2);
        logo.SetHexpand(true);
        logo.SetVexpand(true);
        disc.Append(logo);
        _disc = disc;
        _window.SetChild(disc);

        var drag = Gtk.GestureDrag.New();
        drag.SetButton(1);
        drag.OnDragBegin += (_, _) => Press();
        drag.OnDragUpdate += (_, _) => MoveWhilePressed();
        drag.OnDragEnd += (_, _) => Release();
        _window.AddController(drag);
        // Files dropped on the button (spike S2): the panel opens them.
        FileDrops.Attach(_window, (paths, _, _) => FilesDropped?.Invoke(paths));
        _display = Displays.Primary();
    }

    /// <summary>Files from the file manager were dropped on the button (local paths).</summary>
    public event Action<IReadOnlyList<string>>? FilesDropped;

    /// <summary>A click (posted: it runs after the gesture's handler returned).</summary>
    public event Action? Clicked;

    /// <summary>A drag started. An open panel goes along.</summary>
    public event Action? DragStarted;

    /// <summary>The dragged button followed the pointer (not raised while the panel's tab row moves it).</summary>
    public event Action? DragMoved;

    /// <summary>The dragged button was dropped.</summary>
    public event Action? DragEnded;

    /// <summary>The button's side of the panel, as last placed or dropped.</summary>
    public ButtonEdge Edge { get; private set; } = ButtonPlacement.Default.Edge;

    /// <summary>The monitor the button is on (while dragged: the one under the pointer).</summary>
    public DisplayInfo Display => _display;

    /// <summary>
    /// The button's frame in logical px: where it was last placed or dragged to. Not read back from X: right after the
    /// launch the window is not mapped yet and XTranslateCoordinates answers (0, 0), which put an early panel (hotkey,
    /// <c>--toggle</c> or <c>--open-panel</c> at start) in the screen's corner.
    /// </summary>
    public ScreenRect Frame => _last;

    private ScreenRect _last = new(0, 0, Size, Size);

    /// <summary>The "Show the floating button" setting, turned off. A hidden button is still placed, so the panel opens where it would be.</summary>
    public bool IsHidden
    {
        get => _hidden;
        set
        {
            if (_hidden == value) return;
            _hidden = value;
            if (_shown) ApplyVisibility();
        }
    }

    /// <summary>Places the button on its monitor and shows it unless <see cref="IsHidden"/>.</summary>
    public void Show()
    {
        _shown = true;
        Place();
        ApplyVisibility();
    }

    /// <summary>The saved placement on the monitor it was last dropped on while that one is connected, else on the first
    /// monitor; the default placement where none is saved.</summary>
    public void Place()
    {
        var settings = _settings.Current;
        var display = Displays.Find(settings.ButtonDisplay) ?? Displays.Primary();
        var placement = (display.Key.Length > 0 ? settings.ButtonPlacementFor(display.Key) : null) ?? ButtonPlacement.Default;
        Apply(placement, display);
    }

    /// <summary>A monitor change: placed again, unless a drag holds it.</summary>
    public void Refresh()
    {
        if (_pressed || _moving) return;
        Place();
    }

    private void Apply(ButtonPlacement placement, DisplayInfo display)
    {
        var frame = EdgeSnap.ButtonFrame(placement, new ScreenSize(Size, Size), display.WorkArea, display.ButtonLimit);
        Edge = placement.Edge;
        _display = display;
        _last = frame;
        _x11.EnsureRealized();
        // Size too: after a live scale change the X window keeps its old size in X px.
        _x11.MoveResize(frame, display.Scale);
        Log.Event("button placed", ("edge", placement.Edge.ToString().ToLowerInvariant()), ("x", Math.Round(frame.X)),
            ("y", Math.Round(frame.Y)), ("scale", display.Scale));
    }

    private void ApplyVisibility()
    {
        if (_hidden)
        {
            _window.SetVisible(false);
            Log.Event("button hidden");
            return;
        }
        _x11.EnsureRealized();
        _window.Present();
        // GDK may place a window at its map: say where it goes again.
        _x11.MoveResize(_last, _display.Scale);
        Log.Event("button shown");
    }

    /// <summary>
    /// Follows the pointer, kept inside <paramref name="display"/> (the taskbar's strip included, below the top bar). Also used while the panel's tab row
    /// moves the panel (<see cref="PanelController"/>); <paramref name="x"/> and <paramref name="y"/> are logical px.
    /// </summary>
    public void DragTo(double x, double y, DisplayInfo display)
    {
        var kept = EdgeSnap.Clamp(new ScreenRect(x, y, Size, Size), display.ButtonLimit);
        (x, y) = (kept.X, kept.Y);
        _display = display;
        _moving = true;
        _last = new ScreenRect(x, y, Size, Size);
        _x11.MoveTo(x, y, display.Scale);
    }

    /// <summary>
    /// Stays where it is, kept <see cref="EdgeSnap.ScreenInset"/> inside the monitor under the pointer, on
    /// <paramref name="edge"/> of the panel (null: the side facing the screen's middle), and saves the placement for that monitor.
    /// </summary>
    public void Drop(ButtonEdge? edge = null)
    {
        _moving = false;
        var display = Displays.UnderPointer();
        var frame = Frame;
        var placement = EdgeSnap.Placement(frame, display.WorkArea, edge, display.ButtonLimit);
        if (display.Key.Length > 0) _settings.Update(settings => settings.WithButtonPlacement(placement, display.Key));
        Apply(placement, display);
    }

    // ---- Pointer -----------------------------------------------------------------------------------------------

    private void Press()
    {
        Displays.Revalidate();
        _scale = Displays.Scale();
        _pointerStart = X11Window.PointerInX();
        var frame = _x11.Frame() ?? _last;
        _originStart = (frame.X, frame.Y);
        _pressed = true;
        _dragging = false;
        _disc.AddCssClass("pressed");
    }

    private void MoveWhilePressed()
    {
        if (!_pressed) return;
        var (px, py) = X11Window.PointerInX();
        var dx = (px - _pointerStart.X) / _scale;
        var dy = (py - _pointerStart.Y) / _scale;
        if (!_dragging)
        {
            if (Math.Sqrt(dx * dx + dy * dy) < ClickSlop) return;
            _dragging = true;
            _disc.RemoveCssClass("pressed");
            Log.Event("button drag started");
            DragStarted?.Invoke();
        }
        var (lx, ly) = (px / _scale, py / _scale);
        DragTo(_originStart.X + dx, _originStart.Y + dy, Displays.Nearest(lx, ly));
        DragMoved?.Invoke();
    }

    private void Release()
    {
        if (!_pressed) return;
        // A quick flick can bring the release with no move before it: the release point counts as a move.
        MoveWhilePressed();
        var dragging = _dragging;
        _pressed = false;
        _dragging = false;
        _disc.RemoveCssClass("pressed");
        if (dragging)
        {
            Drop();
            DragEnded?.Invoke();
            return;
        }
        Log.Event("button clicked");
        Ui.Post(() => Clicked?.Invoke());
    }
}
