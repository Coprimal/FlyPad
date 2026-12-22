using System.Diagnostics;
using FlyPad.Core;
using FlyPad.Linux.Services;
using FlyPad.Linux.Windowing;

namespace FlyPad.Linux.Float;

/// <summary>
/// Shows and hides the panel at the floating button, keeps its size, moves it with the button and the button with it,
/// and hides it when it loses the focus. Mac: App/Float/PanelController.swift; Windows: App/Float/PanelController.cs.
/// <see cref="Show"/> anchors the panel to the button (EdgeSnap) at the saved size, gives it the focus with plain
/// <c>Present()</c> (S2) and the pager activation as the fallback, and paints a native placeholder first:
/// <see cref="Shown"/> (the editor loads) follows the first painted frame. An unpinned panel hides on focus loss, except
/// while a FlyPad dialog, popover or menu is open or a portal request is pending (<see cref="BeginBusy"/>, and any other
/// active FlyPad window). A button click within <see cref="ReopenGuard"/> of a focus-loss hide does not open it again.
/// Esc always hides, even pinned, except while the page takes it (<see cref="PageTakesEscape"/>: its find widget is open
/// on a document tab), to close the widget, and while the Explorer takes it (<see cref="ExplorerEscape"/>: its rename is
/// cancelled, else its filter cleared). The panel's width is the saved editor size plus the visible sidebar
/// (<see cref="SidebarWidth"/>) on every placement. UI thread only.
/// </summary>
internal sealed class PanelController
{
    /// <summary>A button click this soon after a focus-loss hide (the click that took the focus away) does not reopen the panel.</summary>
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(300);

    /// <summary>Waits before a focus loss counts, so a hand-over to another FlyPad window is seen first.</summary>
    private static readonly TimeSpan FocusLossDelay = TimeSpan.FromMilliseconds(80);

    /// <summary>How long Present() may take to give the panel the focus before the pager activation is sent.</summary>
    private static readonly TimeSpan FocusWait = TimeSpan.FromMilliseconds(300);

    private readonly PanelWindow _panel;
    private readonly FloatingButtonWindow _button;
    private readonly SettingsService _settings;
    private long _focusLossHideAt;
    private long _clickAt;
    private int _busy;
    private bool _dragWithPanel;
    private ButtonEdge? _moveEdge;
    private bool _moved;

    public PanelController(PanelWindow panel, FloatingButtonWindow button, SettingsService settings)
    {
        _panel = panel;
        _button = button;
        _settings = settings;
        panel.ActiveChanged += OnActiveChanged;
        panel.EscapePressed += OnEscape;
        panel.EscapePassThrough = () => _busy > 0 || PageTakesEscape?.Invoke() == true || ExplorerHasEscape?.Invoke() == true;
        panel.Resized += OnResized;
        panel.MoveStarted += () => _moved = false;
        panel.Moving += MoveButtonAlong;
        panel.MoveEnded += EndMove;
        panel.ResetSizeRequested += ResetSize;
        panel.FirstFramePainted += OnFirstFrame;
        button.Clicked += OnButtonClicked;
        button.DragStarted += () => _dragWithPanel = IsShown;
        button.DragMoved += ButtonDragged;
        button.DragEnded += ButtonDropped;
        settings.Changed += ApplySettings;
        Displays.Changed += OnDisplaysChanged;
        ApplySettings();
    }

    /// <summary>The panel is shown and its first frame (the placeholder) is painted: load the editor.</summary>
    public event Action? Shown;

    /// <summary>The panel was hidden.</summary>
    public event Action? Hidden;

    public bool IsShown => _panel.IsShown;

    /// <summary>The visible sidebar's width in px (0 while hidden): added to the saved editor size on every placement, and
    /// given to the panel's live resize.</summary>
    public Func<double> SidebarWidth
    {
        get => _sidebarWidth;
        set
        {
            _sidebarWidth = value;
            _panel.SidebarWidth = value;
        }
    }

    private Func<double> _sidebarWidth = () => 0;

    private double Sidebar => _sidebarWidth();

    /// <summary>The panel stays open when it loses the focus. Persisted.</summary>
    public bool Pinned
    {
        get => _settings.Current.PanelPinned;
        set => _settings.Update(settings => settings with { PanelPinned = value });
    }

    /// <summary>A FlyPad dialog, popover, menu or portal request is open (see <see cref="BeginBusy"/>).</summary>
    public bool IsBusy => _busy > 0;

    /// <summary>
    /// A FlyPad dialog, popover, menu or portal request is open: the panel does not hide on focus loss or Esc until the
    /// returned handle is disposed. Several may be open at once.
    /// </summary>
    public IDisposable BeginBusy()
    {
        _busy++;
        return new BusyToken(this);
    }

    public void Toggle()
    {
        if (IsShown) Hide();
        else Show();
    }

    /// <summary>Opens the panel anchored to the button at the saved size and gives it the focus.</summary>
    public void Show()
    {
        if (IsShown) return;
        Displays.Revalidate();
        PanelAnchor anchor = Anchor();
        _panel.Present(EdgeSnap.PanelFrame(SavedSize(), anchor.Button, anchor.Edge, anchor.Work, Sidebar));
        Log.Event("panel presented");
        Ui.After(FocusWait, () =>
        {
            if (!IsShown || _panel.IsActive) return;
            _panel.ActivateAsPager();
        });
    }

    public void Hide()
    {
        if (!IsShown) return;
        _panel.Hide();
        Log.Event("panel hidden");
        Hidden?.Invoke();
    }

    // ---- Events ------------------------------------------------------------------------------------------------

    private void OnFirstFrame()
    {
        if (!IsShown) return;
        var ms = _clickAt != 0 ? (long)Stopwatch.GetElapsedTime(_clickAt).TotalMilliseconds : -1;
        _clickAt = 0;
        Log.Event("panel shown", ("click_to_shown_ms", ms), ("active", _panel.IsActive));
        Shown?.Invoke();
    }

    private void OnButtonClicked()
    {
        if (!IsShown && Stopwatch.GetElapsedTime(_focusLossHideAt) < ReopenGuard && _focusLossHideAt != 0)
        {
            Log.Event("button click after focus-loss hide: panel stays hidden");
            return;
        }
        _clickAt = Stopwatch.GetTimestamp();
        Toggle();
    }

    /// <summary>Whether the page takes Esc now (its find widget is open and the page has the keyboard).</summary>
    public Func<bool>? PageTakesEscape { get; set; }

    /// <summary>Whether the Explorer takes Esc itself now: its rename or filter is open and it has the keyboard (its own key
    /// handlers act on Esc then).</summary>
    public Func<bool>? ExplorerHasEscape { get; set; }

    /// <summary>Esc that reached the panel: true when the Explorer took it (cancelled its rename, else cleared its filter),
    /// so the panel stays. Order: cancel rename, clear filter, hide panel.</summary>
    public Func<bool>? ExplorerEscape { get; set; }

    private void OnEscape()
    {
        if (_busy > 0) return;
        if (ExplorerEscape?.Invoke() == true) return;
        Hide();
    }

    private void OnActiveChanged(bool active)
    {
        if (active || !IsShown) return;
        Ui.After(FocusLossDelay, HideOnFocusLoss);
    }

    private void HideOnFocusLoss()
    {
        if (!IsShown || _panel.IsActive || Pinned || _busy > 0 || OtherFlyPadWindowActive()) return;
        _focusLossHideAt = Stopwatch.GetTimestamp();
        Log.Event("panel lost focus");
        Hide();
    }

    /// <summary>A window of FlyPad other than the panel and the button has the focus (a dialog window, a menu's window).</summary>
    private bool OtherFlyPadWindowActive()
    {
        try
        {
            var windows = Gtk.Window.GetToplevels();
            for (uint i = 0; i < windows.GetNItems(); i++)
            {
                if (windows.GetObject(i) is Gtk.Window { IsActive: true, Visible: true } window && window.Handle != _panel.Window.Handle)
                    return true;
            }
        }
        catch (Exception error)
        {
            Log.Event("toplevels unreadable", ("error", error.GetType().Name));
        }
        return false;
    }

    private void ApplySettings() => _button.IsHidden = !_settings.Current.ShowFloatingButton;

    private void OnDisplaysChanged()
    {
        _button.Refresh();
        if (IsShown && !_dragWithPanel && !_moved) PlaceAnchored();
    }

    // ---- Placement ---------------------------------------------------------------------------------------------

    private PanelAnchor Anchor() => new(_button.Frame, _button.Edge, _button.Display.WorkArea);

    private ScreenSize SavedSize() => _settings.Current.PanelSize ?? EdgeSnap.DefaultPanelSize;

    private void PlaceAnchored()
    {
        var anchor = Anchor();
        _panel.SetFrame(EdgeSnap.PanelFrame(SavedSize(), anchor.Button, anchor.Edge, anchor.Work, Sidebar));
    }

    /// <summary>A live resize ended: the editor's part of the frame is saved (the sidebar is added again on every placement).</summary>
    private void OnResized(ScreenSize size)
    {
        var editor = size with { Width = size.Width - Sidebar };
        _settings.Update(settings => settings with { PanelSize = editor });
        Log.Event("panel resized", ("w", editor.Width), ("h", editor.Height), ("sidebar", Sidebar));
    }

    // ---- Sidebar ------------------------------------------------------------------------------------------------

    /// <summary>The sidebar was shown or hidden (toggle, Open Folder, Close Folder): an open panel is placed again at the
    /// saved editor size plus the sidebar (a hidden one is placed by the next <see cref="Show"/>). The saved size is left
    /// alone, so toggles never add up.</summary>
    public void SidebarChanged()
    {
        if (!IsShown || _dragWithPanel || _moved) return;
        PlaceAnchored();
        Log.Event("panel sidebar", ("sidebar", Sidebar));
    }

    /// <summary>A divider drag ended: the panel frame stays and its editor part is saved as the panel width (the Explorer
    /// saves the sidebar width), so the next open has the same total width. The saved height stays. Never re-places.</summary>
    public void SidebarResizeEnded()
    {
        if (!IsShown || _panel.Frame is not { } frame) return;
        var saved = SavedSize();
        var width = Math.Round(frame.Width) - Sidebar;
        _settings.Update(settings => settings with { PanelSize = saved with { Width = width } });
        Log.Event("panel sidebar resized", ("w", width), ("sidebar", Sidebar));
    }

    /// <summary>Back to the default size, anchored to the button; the saved size is dropped.</summary>
    private void ResetSize()
    {
        _settings.Update(settings => settings with { PanelSize = null });
        PlaceAnchored();
        Log.Event("panel size reset");
    }

    // ---- Moving with the button --------------------------------------------------------------------------------

    /// <summary>The panel opens at the button as it goes, on its side that faces the middle of the screen, as it will once the button is dropped.</summary>
    private void ButtonDragged()
    {
        if (!_dragWithPanel || !IsShown) return;
        var display = _button.Display;
        var button = _button.Frame;
        _panel.SetFrame(EdgeSnap.PanelFrame(SavedSize(), button, EdgeSnap.EdgeForButton(button, display.WorkArea), display.WorkArea, Sidebar));
    }

    /// <summary>The button was dropped: an open panel opens at it again.</summary>
    private void ButtonDropped()
    {
        if (!_dragWithPanel) return;
        _dragWithPanel = false;
        if (IsShown) PlaceAnchored();
    }

    /// <summary>
    /// The tab row moves the panel; the button goes along centred on its editor part (right of the sidebar, so the drop
    /// never shifts the panel), on the panel's side that faces the nearer screen
    /// edge, or the other side when only that one has room (<see cref="EdgeSnap.EdgeForPanel"/>).
    /// </summary>
    private void MoveButtonAlong(ScreenRect frame)
    {
        _moved = true;
        var display = Displays.UnderPointer();
        var edge = EdgeSnap.EdgeForPanel(frame, FloatingButtonWindow.Size, display.WorkArea);
        _moveEdge = edge;
        var buttonY = edge == ButtonEdge.Top
            ? frame.Top - EdgeSnap.PanelGap - FloatingButtonWindow.Size
            : frame.Bottom + EdgeSnap.PanelGap;
        _button.DragTo(EdgeSnap.EditorMidX(frame, Sidebar) - FloatingButtonWindow.Size / 2, buttonY, display);
    }

    /// <summary>After a move the button stays where it went, on the panel's side it took (both saved), and the panel opens at it again.</summary>
    private void EndMove()
    {
        if (!_moved) return;
        _moved = false;
        _button.Drop(_moveEdge);
        _moveEdge = null;
        PlaceAnchored();
        Log.Event("panel moved");
    }

    private sealed class BusyToken(PanelController owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._busy--;
        }
    }
}
