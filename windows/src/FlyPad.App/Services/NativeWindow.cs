// A plain Win32 window with its own class and handler (the floating button, the hotkey's message-only window, the tray's
// hidden window), and the popup menus they show.
using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FlyPad.Services;

/// <summary>
/// One window and its class. <see cref="Handler"/> gets every message after creation; null passes it to DefWindowProc.
/// UI thread only: create, use and dispose it on the thread that pumps its messages. A handler that throws is logged
/// (type only) and the message goes to DefWindowProc: an exception must not cross the native frame.
/// </summary>
internal sealed class NativeWindow : IDisposable
{
    internal delegate LRESULT? Handler(uint message, WPARAM wParam, LPARAM lParam);

    /// <summary>Rooted: every class keeps a pointer to it.</summary>
    private static readonly WNDPROC Procedure = WindowProcedure;

    /// <summary>Live windows by handle; also keeps each one alive until disposed.</summary>
    private static readonly Dictionary<HWND, NativeWindow> Live = [];

    private readonly string _className;
    private readonly HINSTANCE _instance;
    private readonly Handler _handler;
    private bool _disposed;

    /// <param name="name">For the class name (with a unique suffix) and the window title (accessibility).</param>
    /// <param name="parent"><c>HWND_MESSAGE</c> for a message-only window; null for a top-level one.</param>
    /// <exception cref="Win32Exception">Windows refused the class or the window.</exception>
    public unsafe NativeWindow(string name, WINDOW_EX_STYLE exStyle, WINDOW_STYLE style, HWND parent, Handler handler)
    {
        _handler = handler;
        _className = $"FlyPad.{name}.{Guid.NewGuid():N}";
        _instance = PInvoke.GetModuleHandle((char*)null);
        fixed (char* className = _className)
        fixed (char* title = name)
        {
            var windowClass = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Procedure,
                hInstance = _instance,
                lpszClassName = className,
                hCursor = PInvoke.LoadCursor(default, PInvoke.IDC_ARROW),
            };
            if (PInvoke.RegisterClassEx(in windowClass) == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            Handle = PInvoke.CreateWindowEx(exStyle, className, title, style, 0, 0, 0, 0, parent, default, _instance, null);
            if (Handle.IsNull)
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError());
                PInvoke.UnregisterClass(className, _instance);
                throw error;
            }
        }
        // Messages sent while CreateWindowEx runs find no entry and go to DefWindowProc.
        Live[Handle] = this;
    }

    public HWND Handle { get; }

    public unsafe void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Live.Remove(Handle);
        PInvoke.DestroyWindow(Handle);
        fixed (char* className = _className) PInvoke.UnregisterClass(className, _instance);
    }

    private static LRESULT WindowProcedure(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam)
    {
        if (Live.TryGetValue(hwnd, out NativeWindow? window))
        {
            try
            {
                if (window._handler(message, wParam, lParam) is { } result) return result;
            }
            catch (Exception error)
            {
                AppLog.Info($"window handler failed: {error.GetType().Name}");
            }
        }
        return PInvoke.DefWindowProc(hwnd, message, wParam, lParam);
    }
}

/// <summary>An item of <see cref="NativeMenu"/>; a null <see cref="Text"/> is a separator.</summary>
internal sealed record MenuEntry(string? Text, Action? Click = null, bool Enabled = true)
{
    public static MenuEntry Separator { get; } = new((string?)null);
}

internal static class NativeMenu
{
    /// <summary>
    /// Shows <paramref name="items"/> at (<paramref name="x"/>, <paramref name="y"/>) in physical pixels, modal until it
    /// closes, and returns the picked item's click (null when none). <paramref name="owner"/>, a hidden top-level window of
    /// this process, becomes the foreground window while it is open: only then does a click elsewhere close it
    /// (KB135788). When nothing was picked, the window that was in front before gets the foreground back.
    /// </summary>
    public static unsafe Action? Track(HWND owner, IReadOnlyList<MenuEntry> items, int x, int y, bool bottomAlign)
    {
        HMENU menu = PInvoke.CreatePopupMenu();
        if (menu.IsNull) return null;
        var clicks = new List<Action?>();
        int picked;
        HWND previous = PInvoke.GetForegroundWindow();
        try
        {
            foreach (MenuEntry item in items)
            {
                if (item.Text is null)
                {
                    PInvoke.AppendMenu(menu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default(PCWSTR));
                    continue;
                }
                clicks.Add(item.Click);
                MENU_ITEM_FLAGS flags = item.Enabled ? MENU_ITEM_FLAGS.MF_STRING : MENU_ITEM_FLAGS.MF_STRING | MENU_ITEM_FLAGS.MF_GRAYED;
                // "&" marks an access key: a title's own "&" is doubled.
                fixed (char* text = item.Text.Replace("&", "&&", StringComparison.Ordinal))
                    PInvoke.AppendMenu(menu, flags, (nuint)clicks.Count, text);
            }
            PInvoke.SetForegroundWindow(owner);
            TRACK_POPUP_MENU_FLAGS track = TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY
                | TRACK_POPUP_MENU_FLAGS.TPM_RIGHTBUTTON
                | (bottomAlign ? TRACK_POPUP_MENU_FLAGS.TPM_BOTTOMALIGN : TRACK_POPUP_MENU_FLAGS.TPM_TOPALIGN);
            picked = PInvoke.TrackPopupMenuEx(menu, (uint)track, x, y, owner, null).Value;
            // The next click on the icon or the button opens the menu again (KB135788).
            PInvoke.PostMessage(owner, PInvoke.WM_NULL, default, default);
        }
        finally
        {
            PInvoke.DestroyMenu(menu);
        }
        // Ids are 1-based: 0 is no pick.
        Action? click = picked > 0 && picked <= clicks.Count ? clicks[picked - 1] : null;
        if (click is null && PInvoke.GetForegroundWindow() == owner && !previous.IsNull && PInvoke.IsWindow(previous))
            PInvoke.SetForegroundWindow(previous);
        return click;
    }
}
