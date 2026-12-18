// The notification area (tray) icon and its menu. Mac: App/StatusItemController.swift. Shell_NotifyIcon is declared by
// hand, as PopGuy's NotifyIcon does.
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FlyPad.Services;

/// <summary>
/// The tray icon (the app's .ico) on a hidden top-level window. A left click (or Enter on the focused icon) raises
/// <see cref="Clicked"/>; a right click opens the menu, in macOS's order: Show/Hide Panel, New Tab, Settings…, About
/// FlyPad, Check for Updates… ("Update to FlyPad X…" once one is downloaded), Quit FlyPad. The icon comes back when Explorer restarts
/// ("TaskbarCreated"). Every action is posted to the UI thread, so none runs inside the window procedure. UI thread only.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    /// <summary>The icon's callback message (NOTIFYICON_VERSION_4: the event in LOWORD(lParam), the anchor in wParam).</summary>
    private const uint CallbackMessage = PInvoke.WM_APP + 16;

    /// <summary>NIN_KEYSELECT: Enter or Space on the focused icon.</summary>
    private const uint KeySelect = PInvoke.NIN_SELECT | PInvoke.NINF_KEY;

    private const uint IconId = 1;

    private readonly NativeWindow _window;
    private readonly DispatcherQueue _dispatcher;
    private readonly uint _taskbarCreated;
    private HICON _icon;
    private bool _added;
    private bool _disposed;

    /// <exception cref="System.ComponentModel.Win32Exception">Windows refused the icon's window.</exception>
    public TrayIcon(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _window = new NativeWindow("FlyPadTray", WINDOW_EX_STYLE.WS_EX_TOOLWINDOW, WINDOW_STYLE.WS_POPUP, HWND.Null, OnMessage);
        _taskbarCreated = PInvoke.RegisterWindowMessage("TaskbarCreated");
        _icon = LoadIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "FlyPad.ico"));
        Add();
    }

    public event Action? Clicked;

    public event Action? ToggleRequested;

    public event Action? NewTabRequested;

    public event Action? SettingsRequested;

    public event Action? AboutRequested;

    public event Action? QuitRequested;

    /// <summary>Whether "Check for Updates…" is enabled.</summary>
    public Func<bool> CanCheckForUpdates { get; set; } = () => false;

    /// <summary>The version of a downloaded update (the entry then reads "Update to FlyPad X…"), or null.</summary>
    public Func<string?> PendingUpdate { get; set; } = () => null;

    public event Action? CheckForUpdatesRequested;

    /// <summary>"Update to FlyPad X…" was chosen.</summary>
    public event Action? UpdateRequested;

    /// <summary>Whether <paramref name="point"/> (physical pixels) is on the icon (in the taskbar or its overflow, when shown).</summary>
    public unsafe bool Contains(System.Drawing.Point point)
    {
        if (!_added) return false;
        var identifier = new NotifyIconIdentifier { cbSize = (uint)sizeof(NotifyIconIdentifier), hWnd = _window.Handle, uID = IconId };
        RECT rect;
        return Shell_NotifyIconGetRect(&identifier, &rect) == 0
            && point.X >= rect.left && point.X < rect.right && point.Y >= rect.top && point.Y < rect.bottom;
    }

    /// <summary>Removes the icon. Never from inside one of its own handlers (the actions are posted).</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_added) Notify(NOTIFY_ICON_MESSAGE.NIM_DELETE);
        _added = false;
        if (!_icon.IsNull) PInvoke.DestroyIcon(_icon);
        _icon = default;
        _window.Dispose();
    }

    private IReadOnlyList<MenuEntry> MenuItems()
    {
        string? pending = PendingUpdate();
        MenuEntry update = pending is null
            ? new("Check for Updates…", () => CheckForUpdatesRequested?.Invoke(), Enabled: CanCheckForUpdates())
            : new($"Update to FlyPad {pending}…", () => UpdateRequested?.Invoke());
        return
        [
            new("Show/Hide Panel", () => ToggleRequested?.Invoke()),
            new("New Tab", () => NewTabRequested?.Invoke()),
            new("Settings…", () => SettingsRequested?.Invoke()),
            MenuEntry.Separator,
            new("About FlyPad", () => AboutRequested?.Invoke()),
            update,
            MenuEntry.Separator,
            new("Quit FlyPad", () => QuitRequested?.Invoke()),
        ];
    }

    private LRESULT? OnMessage(uint message, WPARAM wParam, LPARAM lParam)
    {
        if (_disposed) return null;
        if (message == CallbackMessage)
        {
            uint notification = (uint)(lParam.Value & 0xFFFF);
            if (notification is PInvoke.NIN_SELECT or KeySelect)
            {
                // Now, while the click's foreground right lasts: the panel shown next can come in front.
                PInvoke.SetForegroundWindow(_window.Handle);
                _dispatcher.TryEnqueue(() => Clicked?.Invoke());
            }
            else if (notification == PInvoke.WM_CONTEXTMENU)
            {
                // The anchor in screen coordinates: GET_X_LPARAM / GET_Y_LPARAM of wParam.
                nint anchor = (nint)wParam.Value;
                Action? click = NativeMenu.Track(_window.Handle, MenuItems(), (short)(anchor & 0xFFFF), (short)((anchor >> 16) & 0xFFFF),
                    bottomAlign: true);
                if (click is not null) _dispatcher.TryEnqueue(() => click());
            }
            return (LRESULT)0;
        }
        if (_taskbarCreated != 0 && message == _taskbarCreated) Add();
        return null;
    }

    private void Add()
    {
        // An icon still there (TaskbarCreated also comes when only the taskbar changed) refuses NIM_ADD: updated instead.
        _added = Notify(NOTIFY_ICON_MESSAGE.NIM_ADD) || Notify(NOTIFY_ICON_MESSAGE.NIM_MODIFY);
        if (!_added)
        {
            AppLog.Info("tray icon not added");
            return;
        }
        Notify(NOTIFY_ICON_MESSAGE.NIM_SETVERSION);
    }

    private unsafe bool Notify(NOTIFY_ICON_MESSAGE message)
    {
        var data = new NotifyIconData
        {
            cbSize = (uint)sizeof(NotifyIconData),
            hWnd = _window.Handle,
            uID = IconId,
            // NIF_SHOWTIP: version 4 shows the standard tooltip only with it.
            uFlags = (uint)(NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE | NOTIFY_ICON_DATA_FLAGS.NIF_ICON | NOTIFY_ICON_DATA_FLAGS.NIF_TIP
                | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP),
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
            uVersion = message == NOTIFY_ICON_MESSAGE.NIM_SETVERSION ? PInvoke.NOTIFYICON_VERSION_4 : 0,
        };
        "FlyPad".AsSpan().CopyTo(new Span<char>(data.szTip, 128));
        return Shell_NotifyIconW((uint)message, &data) != 0;
    }

    /// <summary>The .ico's frame for the small icon size (the notification area's).</summary>
    private static unsafe HICON LoadIcon(string path)
    {
        int size = Math.Max(16, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSMICON));
        HANDLE handle;
        fixed (char* name = path)
            handle = PInvoke.LoadImage(HINSTANCE.Null, name, GDI_IMAGE_TYPE.IMAGE_ICON, size, size, IMAGE_FLAGS.LR_LOADFROMFILE);
        if (handle.IsNull) AppLog.Info($"tray icon not loaded error={Marshal.GetLastPInvokeError()}");
        return new HICON(handle.Value);
    }

    /// <summary>NOTIFYICONDATAW, 64-bit layout (FlyPad ships x64 and ARM64 only).</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NotifyIconData
    {
        public uint cbSize;
        public HWND hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public HICON hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uVersion; // union with uTimeout
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    /// <summary>NOTIFYICONIDENTIFIER.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint cbSize;
        public HWND hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern unsafe int Shell_NotifyIconW(uint message, NotifyIconData* data);

    /// <summary>Returns an HRESULT (S_OK: 0).</summary>
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern unsafe int Shell_NotifyIconGetRect(NotifyIconIdentifier* identifier, RECT* rect);
}
