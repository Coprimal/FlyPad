using System.Runtime.InteropServices;

namespace FlyPad.Linux.Interop;

/// <summary>GDK's X11 backend: the XID of a GTK window's surface. GirCore has no GdkX11 package, so this is a P/Invoke.</summary>
internal static class GdkX11
{
    // GDK 4 is part of libgtk-4 (there is no libgdk-4.so.1).
    [DllImport("libgtk-4.so.1")]
    private static extern nuint gdk_x11_surface_get_xid(nint surface);

    /// <summary>The X window of a realized window's surface; 0 when it has none.</summary>
    public static nint Xid(Gtk.Window window)
    {
        if (window.GetSurface() is not { } surface) return 0;
        try
        {
            return (nint)gdk_x11_surface_get_xid(surface.Handle.DangerousGetHandle());
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0;
        }
    }
}
