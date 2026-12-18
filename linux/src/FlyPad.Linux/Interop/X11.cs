#if DEBUG
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

// Xlib on a private connection, for the X11 window hints of the floating button and the panel (XWayland under GNOME).
// Trimmed from EchoDiar (linux/src/EchoDiar.Platform.Linux/Interop/X11.cs). The window ids come from GDK (GdkX11.cs).
namespace FlyPad.Linux.Interop;

/// <summary>
/// One private connection to the X server, opened on first use and kept, never GDK's <c>Display*</c> (GDK uses its
/// connection on its own thread). Every call goes through <see cref="TryRun{T}"/>: under one lock, with Xlib's error
/// handler swapped for a no-op one and an <c>XSync</c> at the end, so the sequence's errors (a window that is gone gives
/// BadWindow) reach that handler, never Xlib's default one, which calls <c>exit()</c>. <c>XSetErrorHandler</c> is
/// process-global: during a sequence an error on another connection is ignored too (Uno's handler would only log it);
/// 
/// </summary>
internal static unsafe class X11
{
    private const string Lib = "libX11.so.6";

    public const byte BadWindow = 3;

    // Predefined atoms (Xatom.h).
    public const nint XaAtom = 4;
    public const nint XaCardinal = 6;
    public const nint XaString = 31;
    public const nint XaWindow = 33;
    public const nint XaWmHints = 35;

    public const int PropModeReplace = 0;

    private const int IsUnmapped = 0;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, nint> Atoms = [];
    private static nint _display;
    private static byte _error;

    /// <summary><see cref="ServerTime"/>'s helper window on the private connection; 0 until its first call.</summary>
    private static nint _timeWindow;

    /// <summary>The first X error code of the running sequence; 0 while none. Read only inside a <see cref="TryRun{T}"/> body.</summary>
    public static byte Error => _error;

    /// <summary>
    /// Runs <paramref name="body"/> on the private connection (see the class remarks). False, with no call made, when
    /// the X server or libX11 can't be reached; also false when <paramref name="body"/> threw (a missing libX11 symbol). Never throws.
    /// <paramref name="error"/> is the first X error code of the sequence, the final <c>XSync</c> included; 0 when none.
    /// </summary>
    public static bool TryRun<T>(Func<nint, T> body, out T result, out byte error)
    {
        result = default!;
        error = 0;
        lock (Gate)
        {
            try
            {
                if (_display == 0) _display = XOpenDisplay(0);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return false; // No libX11 (a build VM without a desktop).
            }
            if (_display == 0) return false;
            _error = 0;
            var previous = XSetErrorHandler((nint)(delegate* unmanaged[Cdecl]<nint, XErrorEvent*, int>)&IgnoreErrors);
            try
            {
                result = body(_display);
                return true;
            }
            catch (Exception e)
            {
                // A missing X symbol or a reply out of range: never thrown to the App.
                System.Diagnostics.Debug.WriteLine($"FlyPad: X11: {e.Message}");
                return false;
            }
            finally
            {
                // Waits for the server: the errors of the requests above, if any, reach the handler now.
                XSync(_display, 0);
                error = _error;
                XSetErrorHandler(previous);
            }
        }
    }

    /// <summary><see cref="TryRun{T}"/>'s result; <paramref name="fallback"/> when it could not run or the server sent an error.</summary>
    public static T Run<T>(Func<nint, T> body, T fallback) =>
        TryRun(body, out var result, out var error) && error == 0 ? result : fallback;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IgnoreErrors(nint display, XErrorEvent* error)
    {
        if (display == _display && _error == 0) _error = error->ErrorCode;
        return 0;
    }

    // Helpers for TryRun bodies (the display is the private connection, under the lock).

    public static nint Atom(nint display, string name)
    {
        if (Atoms.TryGetValue(name, out var atom)) return atom;
        atom = XInternAtom(display, name, 0);
        if (atom != 0) Atoms[name] = atom;
        return atom;
    }

    public static nint Root(nint display) => XDefaultRootWindow(display);

    /// <summary>The window exists (also while unmapped); <paramref name="mapped"/> when it is mapped.</summary>
    public static bool Exists(nint display, nint window, out bool mapped)
    {
        XWindowAttributes attributes;
        var ok = XGetWindowAttributes(display, window, &attributes) != 0;
        mapped = ok && attributes.MapState != IsUnmapped;
        return ok;
    }

    /// <summary>A 32-bit-format property's items (C longs on the wire of Xlib, whatever the type); null when unset.</summary>
    public static nint[]? GetLongs(nint display, nint window, nint property, nint type)
    {
        if (XGetWindowProperty(display, window, property, 0, 4096, 0, type,
                out _, out var format, out var count, out _, out var data) != 0)
        {
            return null;
        }
        try
        {
            if (data == 0 || format != 32) return null;
            return new ReadOnlySpan<nint>((void*)data, checked((int)count)).ToArray();
        }
        finally
        {
            if (data != 0) XFree(data);
        }
    }

    /// <summary>An 8-bit-format property as UTF-8 text; null when unset.</summary>
    public static string? GetText(nint display, nint window, nint property, nint type)
    {
        if (XGetWindowProperty(display, window, property, 0, 1 << 16, 0, type,
                out _, out var format, out var count, out _, out var data) != 0)
        {
            return null;
        }
        try
        {
            if (data == 0 || format != 8) return null;
            return Encoding.UTF8.GetString((byte*)data, checked((int)count));
        }
        finally
        {
            if (data != 0) XFree(data);
        }
    }

    /// <summary>Replaces a 32-bit-format property with <paramref name="items"/>.</summary>
    public static void SetLongs(nint display, nint window, nint property, nint type, ReadOnlySpan<nint> items)
    {
        fixed (nint* data = items)
        {
            XChangeProperty(display, window, property, type, 32, PropModeReplace, (byte*)data, items.Length);
        }
    }

    /// <summary>An EWMH client message to the root window (<c>_NET_WM_STATE</c>, <c>_NET_ACTIVE_WINDOW</c>).</summary>
    public static void SendToRoot(nint display, nint window, nint type, nint l0, nint l1 = 0, nint l2 = 0, nint l3 = 0)
    {
        var message = new XClientMessageEvent
        {
            Type = 33, // ClientMessage
            SendEvent = 1,
            Display = display,
            Window = window,
            MessageType = type,
            Format = 32,
            L0 = l0,
            L1 = l1,
            L2 = l2,
            L3 = l3,
        };
        const nint substructureRedirectAndNotify = (1 << 20) | (1 << 19);
        XSendEvent(display, Root(display), 0, substructureRedirectAndNotify, &message);
    }

    /// <summary>
    /// The X server's time now (ICCCM 2.1: a zero-length append to a property of a window of this connection, whose
    /// <c>PropertyNotify</c> carries the server time), for EWMH requests that need a real timestamp. The helper window
    /// (an unmapped InputOnly window) is made on the first call and kept. 0 when the server did not answer.
    /// </summary>
    public static nint ServerTime(nint display)
    {
        const uint inputOnly = 2;
        const nint propertyChangeMask = 1 << 22;
        const int propertyNotify = 28;
        const int propModeAppend = 2;
        if (_timeWindow == 0)
        {
            _timeWindow = XCreateWindow(display, Root(display), -1, -1, 1, 1, 0, 0, inputOnly, 0, 0, 0);
            if (_timeWindow == 0) return 0;
            XSelectInput(display, _timeWindow, propertyChangeMask);
        }
        byte none = 0;
        XChangeProperty(display, _timeWindow, Atom(display, "_FLYPAD_TIMESTAMP"), XaString, 8, propModeAppend, &none, 0);
        XSync(display, 0);
        nint time = 0;
        XPropertyEvent notify;
        while (XCheckTypedWindowEvent(display, _timeWindow, propertyNotify, &notify) != 0) time = notify.Time;
        return time;
    }

    /// <summary>The atom's name; null when it has none.</summary>
    public static string? AtomName(nint display, nint atom)
    {
        var name = XGetAtomName(display, atom);
        if (name == 0) return null;
        try
        {
            return Marshal.PtrToStringUTF8(name);
        }
        finally
        {
            XFree(name);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XErrorEvent
    {
        public int Type;
        public nint Display;
        public nint ResourceId;
        public nuint Serial;
        public byte ErrorCode;
        public byte RequestCode;
        public byte MinorCode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowAttributes
    {
        public int X, Y, Width, Height, BorderWidth, Depth;
        public nint Visual, Root;
        public int Class, BitGravity, WinGravity, BackingStore;
        public nuint BackingPlanes, BackingPixel;
        public int SaveUnder;
        public nint Colormap;
        public int MapInstalled, MapState;
        public nint AllEventMasks, YourEventMask, DoNotPropagateMask;
        public int OverrideRedirect;
        public nint Screen;
    }

    /// <summary>An XClientMessageEvent padded to the size of an XEvent (24 longs).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct XClientMessageEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display;
        public nint Window;
        public nint MessageType;
        public int Format;
        public nint L0, L1, L2, L3, L4;
    }

    /// <summary>An XPropertyEvent padded to the size of an XEvent (24 longs).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct XPropertyEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display;
        public nint Window;
        public nint Atom;
        public nint Time;
        public int State;
    }

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint XOpenDisplay(nint name);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint XSetErrorHandler(nint handler);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int XSync(nint display, int discard);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XFree(nint data);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint XDefaultRootWindow(nint display);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XDefaultScreen(nint display);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint XGetAtomName(nint display, nint atom);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int XGetWindowAttributes(nint display, nint window, XWindowAttributes* attributes);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int XGetWindowProperty(nint display, nint window, nint property, nint offset, nint length,
        int delete, nint type, out nint actualType, out int actualFormat, out nuint count, out nuint bytesAfter, out nint data);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int XChangeProperty(nint display, nint window, nint property, nint type, int format, int mode,
        byte* data, int count);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int XSendEvent(nint display, nint window, int propagate, nint eventMask, XClientMessageEvent* e);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint XCreateWindow(nint display, nint parent, int x, int y, uint width, uint height,
        uint borderWidth, int depth, uint windowClass, nint visual, nuint valueMask, nint attributes);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int XSelectInput(nint display, nint window, nint eventMask);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int XCheckTypedWindowEvent(nint display, nint window, int eventType, XPropertyEvent* e);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XGetGeometry(nint display, nint drawable, out nint root, out int x, out int y,
        out uint width, out uint height, out uint border, out uint depth);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XTranslateCoordinates(nint display, nint source, nint destination, int x, int y,
        out int destinationX, out int destinationY, out nint child);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XGetTransientForHint(nint display, nint window, out nint owner);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XQueryPointer(nint display, nint window, out nint root, out nint child, out int rootX,
        out int rootY, out int windowX, out int windowY, out uint mask);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XMapWindow(nint display, nint window);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XWithdrawWindow(nint display, nint window, int screen);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XResizeWindow(nint display, nint window, uint width, uint height);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XMoveWindow(nint display, nint window, int x, int y);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XMoveResizeWindow(nint display, nint window, int x, int y, uint width, uint height);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern nint XResourceManagerString(nint display);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XDisplayWidth(nint display, int screen);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int XDisplayHeight(nint display, int screen);
}
#endif
