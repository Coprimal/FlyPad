// The monitors: work areas in physical pixels and in DIPs (EdgeSnap's unit), per-monitor DPI, the stable display key
// (spike item 12) and the messages that say they changed.
using FlyPad.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;
using Point = System.Drawing.Point;

namespace FlyPad.Float;

/// <summary>
/// One monitor. <see cref="WorkPixels"/> is its work area (without the taskbar) in physical screen pixels; DIP rects are
/// those pixels divided by this monitor's <see cref="Scale"/>, so EdgeSnap's math stays inside one monitor's space.
/// </summary>
internal readonly record struct DisplayInfo(HMONITOR Handle, string Key, RECT WorkPixels, double Scale, RECT MonitorPixels)
{
    /// <summary>Where the button may go, in DIPs: the whole monitor below the work area's top, the taskbar's strip included.</summary>
    public ScreenRect ButtonLimit => EdgeSnap.ButtonArea(ToDips(MonitorPixels), WorkArea);

    /// <summary>The work area in DIPs.</summary>
    public ScreenRect WorkArea => ToDips(WorkPixels);

    public ScreenRect ToDips(RECT rect) =>
        new(rect.left / Scale, rect.top / Scale, (rect.right - rect.left) / Scale, (rect.bottom - rect.top) / Scale);

    public RECT ToPixels(ScreenRect rect)
    {
        int left = (int)Math.Round(rect.X * Scale);
        int top = (int)Math.Round(rect.Y * Scale);
        return new RECT
        {
            left = left,
            top = top,
            right = left + (int)Math.Round(rect.Width * Scale),
            bottom = top + (int)Math.Round(rect.Height * Scale),
        };
    }

    /// <summary>A length in DIPs, in this monitor's pixels.</summary>
    public int Pixels(double dips) => (int)Math.Round(dips * Scale);
}

internal static class Displays
{
    /// <summary>WM_SETTINGCHANGE's wParam when the work area changed (the taskbar moved, resized or auto-hides).</summary>
    private const uint SpiSetWorkArea = 0x002F;

    /// <summary>MONITORINFOF_PRIMARY.</summary>
    private const uint PrimaryFlag = 1;

    /// <summary>Every connected monitor, the primary one first.</summary>
    public static unsafe List<DisplayInfo> All()
    {
        var monitors = new List<HMONITOR>();
        MONITORENUMPROC collect = (monitor, _, _, _) =>
        {
            monitors.Add(monitor);
            return true;
        };
        PInvoke.EnumDisplayMonitors(default, (RECT*)null, collect, default);
        GC.KeepAlive(collect);
        var displays = new List<DisplayInfo>();
        foreach (HMONITOR monitor in monitors)
        {
            if (Describe(monitor, out bool primary) is not { } display) continue;
            if (primary) displays.Insert(0, display);
            else displays.Add(display);
        }
        return displays;
    }

    /// <summary>The connected monitor with <paramref name="key"/>, or null.</summary>
    public static DisplayInfo? Find(string? key) =>
        key is null ? null : All().FirstOrDefault(display => display.Key == key) is { Key.Length: > 0 } found ? found : null;

    public static DisplayInfo Primary() =>
        At(new Point(0, 0), MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY) ?? Fallback;

    /// <summary>The monitor holding <paramref name="point"/> (physical pixels), else the nearest one.</summary>
    public static DisplayInfo Nearest(Point point) =>
        At(point, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST) ?? Fallback;

    /// <summary>The monitor under the cursor; null while the cursor is off every monitor.</summary>
    public static DisplayInfo? UnderCursor() =>
        PInvoke.GetCursorPos(out Point cursor) ? At(cursor, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONULL) : null;

    /// <summary>
    /// The monitors or their work areas changed: WM_DISPLAYCHANGE (resolution, monitors added or removed),
    /// WM_DPICHANGED (scale) and WM_SETTINGCHANGE with SPI_SETWORKAREA (taskbar). The first and last are broadcast to
    /// every top-level window, hidden ones too; WM_DPICHANGED comes to a window whose monitor's scale changed.
    /// </summary>
    public static bool IsChangeMessage(uint message, WPARAM wParam) => message switch
    {
        PInvoke.WM_DISPLAYCHANGE or PInvoke.WM_DPICHANGED => true,
        PInvoke.WM_SETTINGCHANGE => (uint)wParam.Value == SpiSetWorkArea,
        _ => false,
    };

    /// <summary>800x600 at 100 %, when Windows reports no monitor at all.</summary>
    private static DisplayInfo Fallback => new(default, "", new RECT { right = 800, bottom = 600 }, 1, new RECT { right = 800, bottom = 600 });

    private static DisplayInfo? At(Point point, MONITOR_FROM_FLAGS flags)
    {
        HMONITOR monitor = PInvoke.MonitorFromPoint(point, flags);
        return monitor.IsNull ? null : Describe(monitor, out _);
    }

    private static unsafe DisplayInfo? Describe(HMONITOR monitor, out bool primary)
    {
        primary = false;
        var info = new MONITORINFOEXW();
        info.monitorInfo.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (!PInvoke.GetMonitorInfo(monitor, (MONITORINFO*)&info)) return null;
        primary = (info.monitorInfo.dwFlags & PrimaryFlag) != 0;
        uint dpi = PInvoke.GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dpiX, out _).Succeeded && dpiX > 0
            ? dpiX
            : 96;
        return new DisplayInfo(monitor, Key(info.szDevice.ToString()), info.monitorInfo.rcWork, dpi / 96.0, info.monitorInfo.rcMonitor);
    }

    /// <summary>
    /// The monitor's device interface path (EnumDisplayDevices with EDD_GET_DEVICE_INTERFACE_NAME), stable across
    /// launches and reconnections; its GDI device name (<c>\\.\DISPLAY1</c>) when it has none. Never logged.
    /// </summary>
    private static unsafe string Key(string device)
    {
        var display = new DISPLAY_DEVICEW { cb = (uint)sizeof(DISPLAY_DEVICEW) };
        if (PInvoke.EnumDisplayDevices(device, 0, ref display, PInvoke.EDD_GET_DEVICE_INTERFACE_NAME))
        {
            string path = display.DeviceID.ToString();
            if (path.Length > 0) return path;
        }
        return device;
    }
}
