// The floating button: a small always-on-top window anywhere on the screen that opens the panel. Mac:
// App/Float/FloatingButton.swift.
using FlyPad.Core;
using FlyPad.Core.Settings;
using FlyPad.Services;
using Microsoft.UI.Dispatching;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;
using Point = System.Drawing.Point;

namespace FlyPad.Float;

/// <summary>
/// The button: a borderless layered popup (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST, MA_NOACTIVATE) showing the
/// logo on a light disc, 44x44 DIPs at its monitor's scale. A press never takes the foreground. A press that moves less
/// than <see cref="ClickSlop"/> is a click (<see cref="Clicked"/>); a longer one drags it freely, and on release it stays
/// where it was dropped, kept inside the monitor under the cursor, taskbar's strip included (EdgeSnap), and saves the placement for that display
/// key. It sits on the display it was last dropped on, else the primary one (bottom-right by default), and is placed
/// again when the monitors, their scale or the work area change. A tool window shows on every virtual desktop. A right
/// click opens a menu with About FlyPad and Quit FlyPad. UI thread only.
/// </summary>
internal sealed class FloatingButtonWindow : IDisposable
{
    /// <summary>The button's side, in DIPs.</summary>
    public const double Size = 44;

    /// <summary>Movement under this, in DIPs, between press and release is a click.</summary>
    public const double ClickSlop = 3;

    /// <summary>The picture's opacity while pressed (macOS dims it under Reduce Motion).</summary>
    private const byte PressedAlpha = 179;

    private readonly SettingsService _settings;
    private readonly DispatcherQueue _dispatcher;
    private readonly NativeWindow _window;
    /// <summary>The hidden window that owns the right-click menu (the button itself never becomes the foreground).</summary>
    private readonly NativeWindow _menuOwner;
    private DisplayInfo _display;
    /// <summary>The cursor at the press and the window's top-left then, in physical pixels; null without a press.</summary>
    private Point? _press;
    private Point _pressOrigin;
    private bool _dragging;
    /// <summary>Moved by a drag (the button's or the panel's) and not dropped yet: a display change does not re-place it.</summary>
    private bool _moving;
    private bool _hidden;
    private bool _shown;
    private bool _refreshQueued;
    private bool _disposed;
    /// <summary>The side in pixels of the picture on screen, and of the one being rendered (0: none).</summary>
    private int _pictureSize;
    private int _pendingSize;
#if DEBUG
    private HWND _foregroundAtPress;
#endif

    /// <exception cref="System.ComponentModel.Win32Exception">Windows refused the window.</exception>
    public FloatingButtonWindow(SettingsService settings, DispatcherQueue dispatcher)
    {
        _settings = settings;
        _dispatcher = dispatcher;
        _window = new NativeWindow("FlyPad",
            WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_TOPMOST | WINDOW_EX_STYLE.WS_EX_LAYERED,
            WINDOW_STYLE.WS_POPUP, HWND.Null, OnMessage);
        _menuOwner = new NativeWindow("FlyPadButtonMenu", WINDOW_EX_STYLE.WS_EX_TOOLWINDOW, WINDOW_STYLE.WS_POPUP, HWND.Null, (_, _, _) => null);
        _display = Displays.Primary();
    }

    /// <summary>A click (posted: it runs after the window procedure returned).</summary>
    public event Action? Clicked;

    /// <summary>A drag started (the press moved <see cref="ClickSlop"/> or more). An open panel goes along.</summary>
    public event Action? DragStarted;

    /// <summary>The dragged button followed the cursor (not raised while the panel's tab row moves it).</summary>
    public event Action? DragMoved;

    /// <summary>The dragged button was dropped.</summary>
    public event Action? DragEnded;

    /// <summary>The menu's About FlyPad (posted).</summary>
    public event Action? AboutRequested;

    /// <summary>The menu's Quit FlyPad (posted).</summary>
    public event Action? QuitRequested;

    /// <summary>The button's side of the panel, as last placed or dropped.</summary>
    public ButtonEdge Edge { get; private set; } = ButtonPlacement.Default.Edge;

    /// <summary>The monitor the button is on (while dragged: the one under the cursor).</summary>
    public DisplayInfo Display => _display;

    /// <summary>The button's frame in DIPs of <see cref="Display"/>.</summary>
    public ScreenRect Frame
    {
        get
        {
            PInvoke.GetWindowRect(_window.Handle, out RECT rect);
            return new ScreenRect(rect.left / _display.Scale, rect.top / _display.Scale, Size, Size);
        }
    }

    /// <summary>
    /// The "Show floating button" setting, turned off. A hidden button is still placed and follows display changes, so
    /// the panel (hotkey, tray) opens where the button would be.
    /// </summary>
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

    /// <summary>Whether <paramref name="point"/> (physical pixels) is on the shown button.</summary>
    public bool Contains(Point point)
    {
        if (_hidden || !PInvoke.GetWindowRect(_window.Handle, out RECT rect)) return false;
        return point.X >= rect.left && point.X < rect.right && point.Y >= rect.top && point.Y < rect.bottom;
    }

    /// <summary>Places the button on its display and shows it unless <see cref="IsHidden"/>.</summary>
    public void Show()
    {
        _shown = true;
        Place();
        ApplyVisibility();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _press = null;
        _menuOwner.Dispose();
        _window.Dispose();
    }

    // ---- Placement ----------------------------------------------------------------------------------------------

    /// <summary>The saved placement on the display it was last dropped on while that one is connected, else on the
    /// primary display; the default placement where none is saved.</summary>
    private void Place()
    {
        AppSettings settings = _settings.Current;
        DisplayInfo display = Displays.Find(settings.ButtonDisplay) ?? Displays.Primary();
        ButtonPlacement placement = (display.Key.Length > 0 ? settings.ButtonPlacementFor(display.Key) : null) ?? ButtonPlacement.Default;
        Apply(placement, display);
    }

    private void Apply(ButtonPlacement placement, DisplayInfo display)
    {
        ScreenRect frame = EdgeSnap.ButtonFrame(placement, new ScreenSize(Size, Size), display.WorkArea, display.ButtonLimit);
        RECT pixels = display.ToPixels(frame);
        Edge = placement.Edge;
        _display = display;
        PInvoke.SetWindowPos(_window.Handle, HWND.HWND_TOPMOST, pixels.left, pixels.top, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        EnsurePicture(display.Scale);
        AppLog.Info($"button placed edge={placement.Edge.ToString().ToLowerInvariant()} x={frame.X:0} y={frame.Y:0} scale={display.Scale:0.##}");
    }

    private void ApplyVisibility()
    {
        if (_hidden)
        {
            PInvoke.ShowWindow(_window.Handle, SHOW_WINDOW_CMD.SW_HIDE);
            AppLog.Info("button hidden");
        }
        else
        {
            PInvoke.SetWindowPos(_window.Handle, HWND.HWND_TOPMOST, 0, 0, 0, 0,
                SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE
                | SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
            AppLog.Info("button shown");
        }
    }

    /// <summary>A display change, coalesced: placed again, unless a drag holds it (then only its size follows the scale).</summary>
    private void ScheduleRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        _dispatcher.TryEnqueue(() =>
        {
            _refreshQueued = false;
            if (_disposed) return;
            if (_press is not null || _moving)
            {
                PInvoke.GetWindowRect(_window.Handle, out RECT rect);
                EnsurePicture(Displays.Nearest(new Point((rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2)).Scale);
                return;
            }
            Place();
        });
    }

    /// <summary>
    /// Follows the cursor, kept inside <paramref name="display"/> (the taskbar's strip included). Also used while the panel's tab row
    /// moves the panel (<see cref="PanelController"/>); <paramref name="x"/> and <paramref name="y"/> are in its DIPs.
    /// </summary>
    public void DragTo(double x, double y, DisplayInfo display) => MoveClamped(display.Pixels(x), display.Pixels(y), display);

    private void MoveClamped(int x, int y, DisplayInfo display)
    {
        int size = display.Pixels(Size);
        RECT limit = display.ToPixels(display.ButtonLimit);
        x = Math.Clamp(x, limit.left, Math.Max(limit.left, limit.right - size));
        y = Math.Clamp(y, limit.top, Math.Max(limit.top, limit.bottom - size));
        _display = display;
        _moving = true;
        PInvoke.SetWindowPos(_window.Handle, HWND.HWND_TOPMOST, x, y, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Stays where it is, kept <see cref="EdgeSnap.ScreenInset"/> inside the monitor under the cursor, on
    /// <paramref name="edge"/> of the panel (null: the side facing the screen's middle), and saves the placement for that
    /// display.
    /// </summary>
    public void Drop(ButtonEdge? edge = null)
    {
        _moving = false;
        PInvoke.GetWindowRect(_window.Handle, out RECT rect);
        DisplayInfo display = Displays.UnderCursor()
            ?? Displays.Nearest(new Point((rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2));
        var frame = new ScreenRect(rect.left / display.Scale, rect.top / display.Scale, Size, Size);
        ButtonPlacement placement = EdgeSnap.Placement(frame, display.WorkArea, edge, display.ButtonLimit);
        if (display.Key.Length > 0) _settings.Update(settings => settings.WithButtonPlacement(placement, display.Key));
        Apply(placement, display);
    }

    // ---- Messages -----------------------------------------------------------------------------------------------

    private LRESULT? OnMessage(uint message, WPARAM wParam, LPARAM lParam)
    {
        if (Displays.IsChangeMessage(message, wParam))
        {
            ScheduleRefresh();
            return null;
        }
        switch (message)
        {
            case PInvoke.WM_MOUSEACTIVATE:
                return (LRESULT)(nint)PInvoke.MA_NOACTIVATE;
            case PInvoke.WM_LBUTTONDOWN:
                Press();
                return (LRESULT)0;
            case PInvoke.WM_MOUSEMOVE:
                MoveWhilePressed();
                return (LRESULT)0;
            case PInvoke.WM_LBUTTONUP:
                // A quick flick can bring the release with no move before it: the release point counts as a move.
                MoveWhilePressed();
                Release(click: true);
                return (LRESULT)0;
            case PInvoke.WM_CAPTURECHANGED:
                // Capture taken away mid-press: a drag ends where it is, a press is no click.
                if (_press is not null) Release(click: false);
                return (LRESULT)0;
            case PInvoke.WM_RBUTTONUP:
                ShowMenu();
                return (LRESULT)0;
            default:
                return null;
        }
    }

    private void Press()
    {
        if (!PInvoke.GetCursorPos(out Point cursor)) return;
        PInvoke.GetWindowRect(_window.Handle, out RECT rect);
        _press = cursor;
        _pressOrigin = new Point(rect.left, rect.top);
        _dragging = false;
#if DEBUG
        _foregroundAtPress = PInvoke.GetForegroundWindow();
#endif
        PInvoke.SetCapture(_window.Handle);
        SetPressed(true);
    }

    private void MoveWhilePressed()
    {
        if (_press is not { } press || !PInvoke.GetCursorPos(out Point cursor)) return;
        int dx = cursor.X - press.X;
        int dy = cursor.Y - press.Y;
        if (!_dragging)
        {
            if (Math.Sqrt((double)dx * dx + (double)dy * dy) < ClickSlop * _display.Scale) return;
            _dragging = true;
            SetPressed(false);
            AppLog.Info("button drag started");
            DragStarted?.Invoke();
        }
        MoveClamped(_pressOrigin.X + dx, _pressOrigin.Y + dy, Displays.Nearest(cursor));
        DragMoved?.Invoke();
    }

    private void Release(bool click)
    {
        if (_press is null) return;
        bool dragging = _dragging;
        // Before ReleaseCapture, whose WM_CAPTURECHANGED comes back here.
        _press = null;
        _dragging = false;
        if (PInvoke.GetCapture() == _window.Handle) PInvoke.ReleaseCapture();
        if (dragging)
        {
            Drop();
            DragEnded?.Invoke();
            return;
        }
        SetPressed(false);
        if (!click) return;
#if DEBUG
        HWND foreground = PInvoke.GetForegroundWindow();
        AppLog.Detail($"button click foreground before=0x{(nint)_foregroundAtPress:X} now=0x{(nint)foreground:X} unchanged={foreground == _foregroundAtPress}");
#endif
        AppLog.Info("button clicked");
        _dispatcher.TryEnqueue(() => Clicked?.Invoke());
    }

    private void ShowMenu()
    {
        if (!PInvoke.GetCursorPos(out Point cursor)) return;
        Action? click = NativeMenu.Track(_menuOwner.Handle,
        [
            new MenuEntry("About FlyPad", () => AboutRequested?.Invoke()),
            MenuEntry.Separator,
            new MenuEntry("Quit FlyPad", () => QuitRequested?.Invoke()),
        ], cursor.X, cursor.Y, bottomAlign: false);
        if (click is not null) _dispatcher.TryEnqueue(() => click());
    }

    // ---- Picture ------------------------------------------------------------------------------------------------

    /// <summary>The picture at <paramref name="scale"/>, rendered off the UI thread once per size.</summary>
    private async void EnsurePicture(double scale)
    {
        int size = (int)Math.Round(Size * scale);
        if (size == _pictureSize || size == _pendingSize) return;
        _pendingSize = size;
        try
        {
            byte[] pixels = await Task.Run(() => RenderAsync(size, scale));
            if (_disposed || _pendingSize != size) return;
            _pendingSize = 0;
            Upload(pixels, size);
        }
        catch (Exception error)
        {
            if (_pendingSize == size) _pendingSize = 0;
            AppLog.Info($"button picture failed: {error.GetType().Name}");
        }
    }

    /// <summary>Shows <paramref name="pixels"/> (premultiplied BGRA, <paramref name="size"/> square) at the window's place.</summary>
    private unsafe void Upload(byte[] pixels, int size)
    {
        HDC screen = PInvoke.GetDC(HWND.Null);
        if (screen.IsNull) return;
        HDC memory = default;
        HBITMAP bitmap = default;
        HGDIOBJ previous = default;
        try
        {
            memory = PInvoke.CreateCompatibleDC(screen);
            if (memory.IsNull) return;
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)sizeof(BITMAPINFOHEADER),
                    biWidth = size,
                    biHeight = -size, // top-down rows
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                },
            };
            void* bits;
            bitmap = PInvoke.CreateDIBSection(screen, &info, DIB_USAGE.DIB_RGB_COLORS, &bits, default, 0);
            if (bitmap.IsNull) return;
            pixels.AsSpan().CopyTo(new Span<byte>(bits, size * size * 4));
            previous = PInvoke.SelectObject(memory, bitmap);
            PInvoke.GetWindowRect(_window.Handle, out RECT rect);
            var position = new Point(rect.left, rect.top);
            var dimensions = new SIZE { cx = size, cy = size };
            var source = new Point(0, 0);
            BLENDFUNCTION blend = Blend(pressed: _press is not null && !_dragging);
            if (PInvoke.UpdateLayeredWindow(_window.Handle, screen, position, dimensions, memory, source, default, blend,
                UPDATE_LAYERED_WINDOW_FLAGS.ULW_ALPHA))
                _pictureSize = size;
            else
                AppLog.Info("button picture not shown");
        }
        finally
        {
            if (!previous.IsNull) PInvoke.SelectObject(memory, previous);
            if (!bitmap.IsNull) PInvoke.DeleteObject(bitmap);
            if (!memory.IsNull) PInvoke.DeleteDC(memory);
            PInvoke.ReleaseDC(HWND.Null, screen);
        }
    }

    /// <summary>Dims the picture while pressed; only the window's opacity changes, not its pixels.</summary>
    private void SetPressed(bool pressed)
    {
        if (_pictureSize == 0) return;
        PInvoke.UpdateLayeredWindow(_window.Handle, default, null, null, default, null, default, Blend(pressed),
            UPDATE_LAYERED_WINDOW_FLAGS.ULW_ALPHA);
    }

    private static BLENDFUNCTION Blend(bool pressed) => new()
    {
        BlendOp = 0, // AC_SRC_OVER
        SourceConstantAlpha = pressed ? PressedAlpha : (byte)255,
        AlphaFormat = 1, // AC_SRC_ALPHA
    };

    /// <summary>
    /// The logo on a light disc with a soft shadow, as macOS draws it: a white disc (95 %) 4 DIPs inside the window, a
    /// shadow 1 DIP below it (35 % black, about 3 DIPs of blur), a 0.5 DIP hairline (10 % black), and the logo 2 DIPs
    /// inside the disc. The disc gives the whole circle a hit area (transparent pixels let clicks through).
    /// Premultiplied BGRA.
    /// </summary>
    private static async Task<byte[]> RenderAsync(int size, double scale)
    {
        double inset = 4 * scale;
        double radius = (size - 2 * inset) / 2;
        double center = size / 2.0;
        int logoSize = Math.Max(1, (int)Math.Round(2 * radius - 4 * scale));
        int logoLeft = (int)Math.Round(center - logoSize / 2.0);
        byte[]? logo = await DecodeLogoAsync(logoSize);

        double sigma = 1.5 * scale;
        double hairline = 0.5 * scale;
        double hairlineRadius = radius - 0.25 * scale;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double px = x + 0.5 - center;
                double py = y + 0.5 - center;
                double distance = Math.Sqrt(px * px + py * py);
                double shadowDistance = Math.Sqrt(px * px + (py - scale) * (py - scale)) - radius;
                // Premultiplied: alpha and the gray level (every channel alike until the logo).
                double alpha = 0.35 / (1 + Math.Exp(1.6 * shadowDistance / sigma));
                double gray = 0;
                double disc = 0.95 * Math.Clamp(radius - distance + 0.5, 0, 1);
                gray = disc + gray * (1 - disc);
                alpha = disc + alpha * (1 - disc);
                double line = 0.1 * Math.Clamp(hairline / 2 + 0.5 - Math.Abs(distance - hairlineRadius), 0, Math.Min(hairline, 1));
                gray *= 1 - line;
                alpha = line + alpha * (1 - line);
                double blue = gray, green = gray, red = gray;
                int lx = x - logoLeft;
                int ly = y - logoLeft;
                if (logo is not null && lx >= 0 && ly >= 0 && lx < logoSize && ly < logoSize)
                {
                    int at = (ly * logoSize + lx) * 4;
                    double logoAlpha = logo[at + 3] / 255.0;
                    blue = logo[at] / 255.0 + blue * (1 - logoAlpha);
                    green = logo[at + 1] / 255.0 + green * (1 - logoAlpha);
                    red = logo[at + 2] / 255.0 + red * (1 - logoAlpha);
                    alpha = logoAlpha + alpha * (1 - logoAlpha);
                }
                int i = (y * size + x) * 4;
                pixels[i] = (byte)Math.Round(Math.Clamp(blue, 0, 1) * 255);
                pixels[i + 1] = (byte)Math.Round(Math.Clamp(green, 0, 1) * 255);
                pixels[i + 2] = (byte)Math.Round(Math.Clamp(red, 0, 1) * 255);
                pixels[i + 3] = (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
            }
        }
        return pixels;
    }

    /// <summary>The bundled logo (Assets\logo.png), decoded straight to <paramref name="size"/> square, premultiplied
    /// BGRA; null when it cannot be read (the disc shows alone).</summary>
    private static async Task<byte[]?> DecodeLogoAsync(int size)
    {
        try
        {
            using FileStream file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png"));
            using IRandomAccessStream stream = file.AsRandomAccessStream();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)size,
                ScaledHeight = (uint)size,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            PixelDataProvider data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return data.DetachPixelData();
        }
        catch (Exception error)
        {
            AppLog.Info($"button logo not loaded: {error.GetType().Name}");
            return null;
        }
    }
}
