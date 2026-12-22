// Shows and hides the panel at the floating button, keeps its size, moves it with the button, and closes it on a click
// outside. Mac: App/Float/PanelController.swift.
using System.Diagnostics;
using FlyPad.Core;
using FlyPad.Panel;
using FlyPad.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;
using WinRT.Interop;
using Point = System.Drawing.Point;

namespace FlyPad.Float;

/// <summary>
/// Owns the panel's place on screen. <see cref="Show"/> anchors it to the button (above a bottom button, below a top one)
/// at the saved size and gives it the keyboard; <see cref="Hide"/> gives the keyboard back to the window that had it.
/// While it is shown and unpinned, and only then, a WH_MOUSE_LL hook (on its own thread) hides it on a click outside (a press and release
/// outside the panel, the button, the tray icon and every FlyPad window, that moved under <see cref="ClickSlop"/>; while a
/// dialog of the panel is up, nothing closes it). If the hook cannot be installed, the panel closes when it is
/// deactivated instead. Esc closes it even when pinned. A drag of the tab row (the system's move loop) takes the button
/// along; a drag of the button takes an open panel along; a live resize keeps the button side anchored and saves the
/// size; a double-click on the tab row's empty space resets it. UI thread only.
/// </summary>
internal sealed class PanelController : IDisposable
{
    /// <summary>Movement under this, in DIPs, between press and release counts as a click outside.</summary>
    private const double ClickSlop = 4;

    /// <summary>A tray click this soon after an outside click hid the panel (the click on the tray icon itself) does
    /// not open it again.</summary>
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(300);

    private const nuint SubclassId = 0x464C5950;

    private readonly PanelWindow _panel;
    private readonly FloatingButtonWindow _button;
    private readonly SettingsService _settings;
    private readonly DispatcherQueue _dispatcher;
    private readonly HWND _hwnd;
    /// <summary>Rooted: Windows calls it for the subclass's life.</summary>
    private readonly SUBCLASSPROC _subclassProc;
    /// <summary>The outside-click hook, while it is installed.</summary>
    private MouseHookThread? _hook;
    /// <summary>The hook could not be installed: a deactivation closes the panel instead.</summary>
    private bool _closeOnDeactivate;
    /// <summary>Where the current outside press started, in physical pixels.</summary>
    private Point? _outsidePress;
    private long _outsideHiddenAt;
    /// <summary>The window that had the keyboard before the panel showed.</summary>
    private HWND _previousForeground;
    /// <summary>The panel's invisible resize borders (window rect minus DWM's visible frame), in pixels.</summary>
    private (int Left, int Top, int Right, int Bottom) _border;
    private bool _inSizeMove;
    private bool _moved;
    private bool _sized;
    /// <summary>The button's side of the panel while the tab row moves it.</summary>
    private ButtonEdge? _moveEdge;
    /// <summary>The button is dragged with the panel open: the panel goes along.</summary>
    private bool _dragWithPanel;
    private bool _disposed;

    public PanelController(PanelWindow panel, FloatingButtonWindow button, SettingsService settings, DispatcherQueue dispatcher)
    {
        _panel = panel;
        _button = button;
        _settings = settings;
        _dispatcher = dispatcher;
        _hwnd = (HWND)WindowNative.GetWindowHandle(panel);
        _subclassProc = Subclass;
        PInvoke.SetWindowSubclass(_hwnd, _subclassProc, SubclassId, 0);
        panel.HideRequested += Hide;
        panel.Activated += OnActivated;
        panel.SidebarChanged += SidebarChanged;
        panel.SidebarResizeEnded += SidebarResizeEnded;
        button.Clicked += Toggle;
        button.DragStarted += ButtonDragStarted;
        button.DragMoved += ButtonDragged;
        button.DragEnded += ButtonDropped;
        settings.Changed += UpdateHook;
    }

    /// <summary>Whether a point (physical pixels) is on FlyPad's tray icon: a click there is not outside.</summary>
    public Func<Point, bool>? IsOnTrayIcon { get; set; }

    public void Toggle()
    {
        if (_panel.IsShown) Hide();
        else Show();
    }

    /// <summary>The tray icon's click: the press on the icon already hid the panel as an outside click, so it stays hidden.</summary>
    public void ToggleFromTray()
    {
        if (!_panel.IsShown && Stopwatch.GetElapsedTime(_outsideHiddenAt) < ReopenGuard)
        {
            AppLog.Detail("tray click after outside click: panel stays hidden");
            return;
        }
        Toggle();
    }

    /// <summary>Opens the panel anchored to the button at the saved size, and gives it the keyboard.</summary>
    public void Show()
    {
        HWND foreground = PInvoke.GetForegroundWindow();
        if (!IsOurs(foreground)) _previousForeground = foreground;
        PlaceAnchored();
        _panel.Show();
        // Activate() alone leaves the keyboard where it was after a hotkey or a no-activate button click.
        if (PInvoke.GetForegroundWindow() != _hwnd) PInvoke.SetForegroundWindow(_hwnd);
        // The borders are known once the window is shown; anchored again when they differ from the last ones.
        if (MeasureBorder()) PlaceAnchored();
        UpdateHook();
        AppLog.Info($"panel shown {Describe(VisibleFrame())}");
    }

    /// <summary>A new untitled tab; opens the panel when it is hidden (tray).</summary>
    public void NewTab()
    {
        _panel.NewTab();
        if (!_panel.IsShown) Show();
    }

    /// <summary>The Settings tab; opens the panel when it is hidden (tray).</summary>
    public void ShowSettings()
    {
        _panel.OpenSettings();
        if (!_panel.IsShown) Show();
    }

    /// <summary>Hides the panel and drops the hook. The keyboard goes back to the window that had it, when the panel
    /// still has it (not after a click in another window).</summary>
    public void Hide()
    {
        RemoveHook();
        if (!_panel.IsShown) return;
        if (PInvoke.GetForegroundWindow() == _hwnd && !_previousForeground.IsNull && PInvoke.IsWindow(_previousForeground))
            PInvoke.SetForegroundWindow(_previousForeground);
        _previousForeground = default;
        _panel.Hide();
        AppLog.Info("panel hidden");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveHook();
        _settings.Changed -= UpdateHook;
        PInvoke.RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
    }

    // ---- Placement ----------------------------------------------------------------------------------------------

    /// <summary>The visible sidebar's width in DIPs (0 while hidden): added to the saved editor size on every placement.</summary>
    private double Sidebar => _panel.SidebarWidth;

    /// <summary>The panel's frame at the button with the saved size (the default one when none is saved) plus the
    /// visible sidebar.</summary>
    private void PlaceAnchored()
    {
        ScreenSize size = _settings.Current.PanelSize ?? EdgeSnap.DefaultPanelSize;
        SetFrame(EdgeSnap.PanelFrame(size, _button.Frame, _button.Edge, _button.Display.WorkArea, Sidebar), _button.Display);
    }

    /// <summary>Moves the panel so that its visible frame is <paramref name="frame"/> (DIPs of <paramref name="display"/>).</summary>
    private void SetFrame(ScreenRect frame, DisplayInfo display)
    {
        RECT outer = Outer(display.ToPixels(frame));
        _panel.AppWindow.MoveAndResize(new RectInt32(outer.left, outer.top, outer.right - outer.left, outer.bottom - outer.top));
    }

    private RECT Outer(RECT visible) => new()
    {
        left = visible.left - _border.Left,
        top = visible.top - _border.Top,
        right = visible.right + _border.Right,
        bottom = visible.bottom + _border.Bottom,
    };

    private RECT Visible(RECT outer) => new()
    {
        left = outer.left + _border.Left,
        top = outer.top + _border.Top,
        right = outer.right - _border.Right,
        bottom = outer.bottom - _border.Bottom,
    };

    /// <summary>The panel's visible frame in pixels.</summary>
    private RECT VisibleFrame()
    {
        PInvoke.GetWindowRect(_hwnd, out RECT rect);
        return Visible(rect);
    }

    /// <summary>Reads the invisible borders of the shown panel; true when they changed.</summary>
    private unsafe bool MeasureBorder()
    {
        if (!PInvoke.GetWindowRect(_hwnd, out RECT window)) return false;
        RECT frame;
        if (PInvoke.DwmGetWindowAttribute(_hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &frame, (uint)sizeof(RECT)).Failed)
            return false;
        var border = (Math.Max(frame.left - window.left, 0), Math.Max(frame.top - window.top, 0),
            Math.Max(window.right - frame.right, 0), Math.Max(window.bottom - frame.bottom, 0));
        if (border == _border) return false;
        _border = border;
        return true;
    }

    /// <summary>Back to the default size, anchored to the button; the saved size is dropped.</summary>
    private void ResetSize()
    {
        _settings.Update(settings => settings with { PanelSize = null });
        SetFrame(EdgeSnap.PanelFrame(EdgeSnap.DefaultPanelSize, _button.Frame, _button.Edge, _button.Display.WorkArea, Sidebar),
            _button.Display);
        AppLog.Info($"panel size reset {Describe(VisibleFrame())}");
    }

    // ---- Sidebar ------------------------------------------------------------------------------------------------

    /// <summary>The sidebar was shown or hidden: an open panel is placed again at the saved editor size plus the sidebar
    /// (a hidden one is placed by the next <see cref="Show"/>). The saved size is left alone, so toggles never add up.</summary>
    private void SidebarChanged()
    {
        if (!_panel.IsShown) return;
        PlaceAnchored();
        AppLog.Info($"panel sidebar {Describe(VisibleFrame())}");
    }

    /// <summary>The divider drag ended: the panel frame stays, the editor's part of it is saved as the panel width (the
    /// Explorer saves the sidebar width), so the next open has the same total width. The saved height stays.</summary>
    private void SidebarResizeEnded()
    {
        if (!_panel.IsShown) return;
        DisplayInfo display = _button.Display;
        double width = Math.Round(display.ToDips(VisibleFrame()).Width) - Sidebar;
        ScreenSize saved = _settings.Current.PanelSize ?? EdgeSnap.DefaultPanelSize;
        _settings.Update(settings => settings with { PanelSize = saved with { Width = width } });
        AppLog.Info($"panel sidebar resized {Describe(VisibleFrame())}");
    }

    private static string Describe(RECT rect) =>
        $"x={rect.left} y={rect.top} w={rect.right - rect.left} h={rect.bottom - rect.top}";

    // ---- Moving with the button ---------------------------------------------------------------------------------

    /// <summary>A drag on the button never opens or closes the panel: an open one goes along with the button.</summary>
    private void ButtonDragStarted()
    {
        _dragWithPanel = _panel.IsShown;
        AppLog.Info($"button drag panelVisible={_dragWithPanel}");
    }

    /// <summary>The panel opens at the button as it goes, on its side that faces the middle of the screen, as it will
    /// once the button is dropped.</summary>
    private void ButtonDragged()
    {
        if (!_dragWithPanel || !_panel.IsShown) return;
        DisplayInfo display = _button.Display;
        ScreenRect button = _button.Frame;
        ScreenSize size = _settings.Current.PanelSize ?? EdgeSnap.DefaultPanelSize;
        SetFrame(EdgeSnap.PanelFrame(size, button, EdgeSnap.EdgeForButton(button, display.WorkArea), display.WorkArea, Sidebar),
            display);
    }

    /// <summary>The button was dropped: an open panel opens at it again.</summary>
    private void ButtonDropped()
    {
        if (!_dragWithPanel) return;
        _dragWithPanel = false;
        if (!_panel.IsShown) return;
        // The borders follow the scale of the monitor it ended on.
        MeasureBorder();
        PlaceAnchored();
        AppLog.Info($"panel moved with button {Describe(VisibleFrame())}");
    }

    // ---- The panel's own move and resize (system move loop) -----------------------------------------------------

    private unsafe LRESULT Subclass(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam, nuint id, nuint data)
    {
        try
        {
            switch (message)
            {
                case PInvoke.WM_ENTERSIZEMOVE:
                    _inSizeMove = true;
                    _moved = _sized = false;
                    break;
                case PInvoke.WM_MOVING:
                    _moved = true;
                    MoveButtonAlong(*(RECT*)lParam.Value);
                    break;
                case PInvoke.WM_SIZING:
                    _sized = true;
                    AnchorResize((RECT*)lParam.Value);
                    return (LRESULT)1;
                case PInvoke.WM_EXITSIZEMOVE:
                    _inSizeMove = false;
                    EndSizeMove();
                    break;
                case PInvoke.WM_NCLBUTTONDBLCLK when wParam.Value == PInvoke.HTCAPTION:
                    // The tab row's empty space is the caption: a double-click there resets the size (never maximizes).
                    AppLog.Detail("panel caption double-click");
                    ResetSize();
                    return (LRESULT)0;
                case PInvoke.WM_DPICHANGED:
                {
                    // The framework may apply the suggested rect: the panel is anchored again at the new scale.
                    LRESULT result = PInvoke.DefSubclassProc(hwnd, message, wParam, lParam);
                    if (!_inSizeMove && !_dragWithPanel && _panel.IsShown)
                        _dispatcher.TryEnqueue(() =>
                        {
                            if (!_panel.IsShown) return;
                            MeasureBorder();
                            PlaceAnchored();
                        });
                    return result;
                }
            }
        }
        catch (Exception error)
        {
            // Never across the native frame.
            AppLog.Info($"panel subclass failed: {error.GetType().Name}");
        }
        return PInvoke.DefSubclassProc(hwnd, message, wParam, lParam);
    }

    /// <summary>
    /// The panel follows the cursor; the button goes along centred on its editor part (right of the sidebar, so the drop
    /// re-places the same frame), on the panel's side that faces the nearer screen edge, or the other side when only that one has room (<see cref="EdgeSnap.EdgeForPanel"/>).
    /// </summary>
    private void MoveButtonAlong(RECT outer)
    {
        DisplayInfo display = Displays.UnderCursor() ?? _button.Display;
        ScreenRect frame = display.ToDips(Visible(outer));
        ButtonEdge edge = EdgeSnap.EdgeForPanel(frame, FloatingButtonWindow.Size, display.WorkArea);
        _moveEdge = edge;
        double buttonY = edge == ButtonEdge.Top
            ? frame.Top - EdgeSnap.PanelGap - FloatingButtonWindow.Size
            : frame.Bottom + EdgeSnap.PanelGap;
        _button.DragTo(EdgeSnap.EditorMidX(frame, Sidebar) - FloatingButtonWindow.Size / 2, buttonY, display);
    }

    /// <summary>A live resize: the button-side edge stays anchored, the height is clamped and the width kept at least the
    /// minimum plus the visible sidebar (EdgeSnap).</summary>
    private unsafe void AnchorResize(RECT* outer)
    {
        DisplayInfo display = _button.Display;
        ScreenRect proposed = display.ToDips(Visible(*outer));
        ScreenRect frame = EdgeSnap.LiveResizedPanelFrame(proposed, _button.Frame, _button.Edge, display.WorkArea, Sidebar);
        *outer = Outer(display.ToPixels(frame));
    }

    /// <summary>After a move the button stays where it went, on the panel's side it took (both saved), and the panel
    /// opens at it again; after a resize the size is saved without the sidebar (added again on every placement).</summary>
    private void EndSizeMove()
    {
        if (_moved)
        {
            _button.Drop(_moveEdge);
            _moveEdge = null;
            MeasureBorder();
            PlaceAnchored();
            AppLog.Info($"panel moved {Describe(VisibleFrame())}");
        }
        if (_sized)
        {
            DisplayInfo display = _button.Display;
            ScreenRect frame = display.ToDips(VisibleFrame());
            var size = new ScreenSize(Math.Round(frame.Width) - Sidebar, Math.Round(frame.Height));
            _settings.Update(settings => settings with { PanelSize = size });
            AppLog.Info($"panel resized {Describe(VisibleFrame())}");
        }
        _moved = _sized = false;
    }

    // ---- Click outside ------------------------------------------------------------------------------------------

    /// <summary>The hook is installed while the panel is shown and unpinned, and removed otherwise.</summary>
    private void UpdateHook()
    {
        if (_disposed) return;
        bool wanted = _panel.IsShown && !_settings.Current.PanelPinned;
        if (!wanted)
        {
            RemoveHook();
            return;
        }
        if (_hook is not null || _closeOnDeactivate) return;
        _hook = MouseHookThread.Start((down, point) => _dispatcher.TryEnqueue(() => OutsideMouse(down, point)));
        if (_hook is null)
        {
            _closeOnDeactivate = true;
            AppLog.Info("outside-click hook failed: closing on deactivation");
            return;
        }
        AppLog.Detail("outside-click hook installed");
    }

    private void RemoveHook()
    {
        _outsidePress = null;
        if (_hook is null) return;
        _hook.Stop();
        _hook = null;
        AppLog.Detail("outside-click hook removed");
    }

    private void OutsideMouse(bool down, Point point)
    {
        // Queued before the hook was removed.
        if (_hook is null) return;
        // Hidden some other way: drop the hook.
        if (!_panel.IsShown)
        {
            RemoveHook();
            return;
        }
        if (down)
        {
            _outsidePress = point;
            return;
        }
        if (_outsidePress is not { } press) return;
        _outsidePress = null;
        double dx = point.X - press.X;
        double dy = point.Y - press.Y;
        if (Math.Sqrt(dx * dx + dy * dy) >= ClickSlop * Displays.Nearest(point).Scale) return;
        if (_settings.Current.PanelPinned || _panel.IsDialogOpen || IsOnFlyPad(point)) return;
        AppLog.Detail("panel outside click");
        _outsideHiddenAt = Stopwatch.GetTimestamp();
        Hide();
    }

    /// <summary>On the panel (its resize borders too), the button, or any other window of FlyPad (About, menus,
    /// dialogs).</summary>
    private bool IsOnFlyPad(Point point)
    {
        if (PInvoke.GetWindowRect(_hwnd, out RECT panel)
            && point.X >= panel.left && point.X < panel.right && point.Y >= panel.top && point.Y < panel.bottom)
            return true;
        if (_button.Contains(point) || IsOnTrayIcon?.Invoke(point) == true) return true;
        HWND window = PInvoke.WindowFromPoint(point);
        return !window.IsNull && IsOurs(PInvoke.GetAncestor(window, GET_ANCESTOR_FLAGS.GA_ROOT));
    }

    /// <summary>Fallback without the hook: another app took the foreground.</summary>
    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!_closeOnDeactivate || args.WindowActivationState != WindowActivationState.Deactivated) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (!_panel.IsShown || _settings.Current.PanelPinned || _panel.IsDialogOpen) return;
            if (IsOurs(PInvoke.GetForegroundWindow())) return;
            AppLog.Info("panel deactivated: hidden");
            Hide();
        });
    }

    private static bool IsOurs(HWND window)
    {
        if (window.IsNull) return false;
        PInvoke.GetWindowThreadProcessId(window, out uint process);
        return process == (uint)Environment.ProcessId;
    }

    /// <summary>
    /// The WH_MOUSE_LL hook on its own thread with its own message loop, so a busy UI thread never holds up the mouse.
    /// Its callback only hands each button press and release to <c>onButton</c>, which posts it to the UI thread.
    /// </summary>
    private sealed class MouseHookThread
    {
        private readonly Action<bool, Point> _onButton;
        /// <summary>Rooted: Windows calls it for the hook's life.</summary>
        private readonly HOOKPROC _proc;
        private HHOOK _hook;
        private uint _threadId;

        private MouseHookThread(Action<bool, Point> onButton)
        {
            _onButton = onButton;
            _proc = Callback;
        }

        /// <summary>Installs the hook on a new thread; null when Windows refused it (logged).</summary>
        public static MouseHookThread? Start(Action<bool, Point> onButton)
        {
            var hook = new MouseHookThread(onButton);
            var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() => hook.Run(started)) { IsBackground = true, Name = "FlyPad outside-click hook" }.Start();
            int error = started.Task.GetAwaiter().GetResult();
            if (error == 0) return hook;
            AppLog.Info($"outside-click hook not installed error={error}");
            return null;
        }

        /// <summary>Ends the thread's loop; the thread removes the hook and exits.</summary>
        public void Stop() => PInvoke.PostThreadMessage(_threadId, PInvoke.WM_QUIT, default, default);

        private unsafe void Run(TaskCompletionSource<int> started)
        {
            _threadId = PInvoke.GetCurrentThreadId();
            _hook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_MOUSE_LL, _proc, PInvoke.GetModuleHandle((char*)null), 0);
            if (_hook.IsNull)
            {
                started.SetResult(Math.Max(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), 1));
                return;
            }
            started.SetResult(0);
            // 0 is WM_QUIT, -1 an error: both end the loop.
            while (PInvoke.GetMessage(out MSG message, HWND.Null, 0, 0).Value > 0)
            {
                PInvoke.TranslateMessage(message);
                PInvoke.DispatchMessage(message);
            }
            PInvoke.UnhookWindowsHookEx(_hook);
        }

        private unsafe LRESULT Callback(int code, WPARAM wParam, LPARAM lParam)
        {
            if (code == PInvoke.HC_ACTION)
            {
                uint message = (uint)wParam.Value;
                if (message is PInvoke.WM_LBUTTONDOWN or PInvoke.WM_LBUTTONUP or PInvoke.WM_RBUTTONDOWN or PInvoke.WM_RBUTTONUP)
                {
                    try
                    {
                        _onButton(message is PInvoke.WM_LBUTTONDOWN or PInvoke.WM_RBUTTONDOWN, ((MSLLHOOKSTRUCT*)lParam.Value)->pt);
                    }
                    catch (Exception)
                    {
                        // Never across the native frame.
                    }
                }
            }
            return PInvoke.CallNextHookEx(_hook, code, wParam, lParam);
        }
    }
}
