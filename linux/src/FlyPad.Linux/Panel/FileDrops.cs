// Files dropped from the file manager (spike S2: both the panel and the button receive a Gdk.FileList). On the tab row they
// open at the drop index with a line showing where; on the editor area, and on the button, they open at the end.
// Mac: PanelRootView.open / tabDrop; Windows: PanelWindow.OnDrop.
using System.Runtime.InteropServices;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

internal static class FileDrops
{
    [DllImport("libgtk-4.so.1")]
    private static extern nint gdk_file_list_get_files(nint list);

    [DllImport("libgobject-2.0.so.0")]
    private static extern nint g_value_get_boxed(nint value);

    [DllImport("libgio-2.0.so.0")]
    private static extern nint g_file_get_path(nint file);

    [DllImport("libglib-2.0.so.0")]
    private static extern void g_free(nint memory);

    [DllImport("libglib-2.0.so.0")]
    private static extern void g_slist_free(nint list);

    /// <summary>
    /// A file drop target on <paramref name="widget"/>, in the capture phase (the WebView must not take the drop).
    /// <paramref name="motion"/> (x, y in the widget) is called while files hover, <paramref name="leave"/> when they leave or drop;
    /// <paramref name="dropped"/> gets the local paths and the position of the drop.
    /// </summary>
    public static void Attach(Gtk.Widget widget, Action<IReadOnlyList<string>, double, double> dropped,
        Action<double, double>? motion = null, Action? leave = null)
    {
        var target = Gtk.DropTarget.New(Gdk.FileList.GetGType(), Gdk.DragAction.Copy);
        target.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        target.OnMotion += (_, args) =>
        {
            Busy.Safe("drop motion", () => motion?.Invoke(args.X, args.Y));
            return Gdk.DragAction.Copy;
        };
        target.OnLeave += (_, _) => Busy.Safe("drop leave", () => leave?.Invoke());
        target.OnDrop += (_, args) =>
        {
            Busy.Safe("drop leave", () => leave?.Invoke());
            var paths = Paths(args.Value);
            if (paths.Count == 0) return false;
            Log.Event("files dropped", ("count", paths.Count));
            Busy.Safe("drop", () => dropped(paths, args.X, args.Y));
            return true;
        };
        widget.AddController(target);
    }

    private static List<string> Paths(GObject.Value value)
    {
        List<string> paths = [];
        nint list = 0;
        try
        {
            list = gdk_file_list_get_files(g_value_get_boxed(value.Handle.DangerousGetHandle()));
            for (var node = list; node != 0; node = Marshal.ReadIntPtr(node, IntPtr.Size))
            {
                var text = g_file_get_path(Marshal.ReadIntPtr(node));
                if (text == 0) continue; // not a local file
                try
                {
                    if (Marshal.PtrToStringUTF8(text) is { Length: > 0 } path) paths.Add(path);
                }
                finally
                {
                    g_free(text);
                }
            }
        }
        catch (Exception error)
        {
            Log.Event("drop unreadable", ("error", error.GetType().Name));
        }
        finally
        {
            if (list != 0) g_slist_free(list);
        }
        return paths;
    }
}
