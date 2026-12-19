using System.Runtime.InteropServices;

namespace FlyPad.Linux.Editor;

/// <summary>
/// WebKit's async JavaScript call. GirCore 0.8.1 binds only its <c>_finish</c> half, so the start is a P/Invoke (spike S1).
/// The function body and its one JSON string argument come from WebKitCall; nothing here builds script text.
/// </summary>
internal static unsafe class WebKitNative
{
    private const string Webkit = "libwebkitgtk-6.0.so.4";
    private const string Jsc = "libjavascriptcoregtk-6.0.so.1";
    private const string GLibName = "libglib-2.0.so.0";
    private const string GObjectName = "libgobject-2.0.so.0";

    /// <summary>Runs <paramref name="body"/> in the page with <c>{argumentName: argumentJson}</c>. <paramref name="done"/>
    /// gets (result string, null) or (null, error message), on the GLib main loop.</summary>
    public static void CallAsyncJavaScript(nint view, string body, string argumentName, string argumentJson, Action<string?, string?> done)
    {
        // The arguments: a{sv} { argumentName: <argumentJson as a string> }.
        var entry = g_variant_new_dict_entry(g_variant_new_string(argumentName), g_variant_new_variant(g_variant_new_string(argumentJson)));
        var entryType = g_variant_type_new("{sv}");
        var array = g_variant_new_array(entryType, &entry, 1);
        g_variant_type_free(entryType);
        // Our own reference, so WebKit taking the floating one (or not) never frees it under us.
        g_variant_ref_sink(array);
        var handle = GCHandle.Alloc(done);
        try
        {
            webkit_web_view_call_async_javascript_function(view, body, -1, array, null, null, 0,
                (nint)(delegate* unmanaged<nint, nint, nint, void>)&Done, GCHandle.ToIntPtr(handle));
        }
        catch
        {
            handle.Free();
            throw;
        }
        finally
        {
            g_variant_unref(array);
        }
    }

    [UnmanagedCallersOnly]
    private static void Done(nint source, nint result, nint userData)
    {
        // An exception must never leave an unmanaged callback.
        try
        {
            var handle = GCHandle.FromIntPtr(userData);
            var done = (Action<string?, string?>)handle.Target!;
            handle.Free();
            nint error = 0;
            var value = webkit_web_view_call_async_javascript_function_finish(source, result, &error);
            if (value == 0)
            {
                // GError { guint32 domain; gint code; gchar *message; }
                var message = error == 0 ? null : Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8));
                if (error != 0) g_error_free(error);
                done(null, message ?? "unknown error");
                return;
            }
            var text = jsc_value_to_string(value);
            var json = Marshal.PtrToStringUTF8(text) ?? "";
            g_free(text);
            g_object_unref(value);
            done(json, null);
        }
        catch (Exception exception)
        {
            Log.Event("web call callback failed", ("error", exception.GetType().Name));
        }
    }

    [DllImport(Webkit)]
    private static extern void webkit_web_view_call_async_javascript_function(nint view, [MarshalAs(UnmanagedType.LPUTF8Str)] string body, nint length,
        nint arguments, [MarshalAs(UnmanagedType.LPUTF8Str)] string? world, [MarshalAs(UnmanagedType.LPUTF8Str)] string? sourceUri, nint cancellable,
        nint callback, nint userData);

    [DllImport(Webkit)]
    private static extern nint webkit_web_view_call_async_javascript_function_finish(nint view, nint result, nint* error);

    [DllImport(Jsc)]
    private static extern nint jsc_value_to_string(nint value);

    [DllImport(GLibName)]
    private static extern nint g_variant_new_string([MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(GLibName)]
    private static extern nint g_variant_new_variant(nint value);

    [DllImport(GLibName)]
    private static extern nint g_variant_new_dict_entry(nint key, nint value);

    [DllImport(GLibName)]
    private static extern nint g_variant_type_new([MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [DllImport(GLibName)]
    private static extern void g_variant_type_free(nint type);

    [DllImport(GLibName)]
    private static extern nint g_variant_new_array(nint childType, nint* children, nuint count);

    [DllImport(GLibName)]
    private static extern nint g_variant_ref_sink(nint value);

    [DllImport(GLibName)]
    private static extern void g_variant_unref(nint value);

    [DllImport(GLibName)]
    private static extern void g_free(nint memory);

    [DllImport(GLibName)]
    private static extern void g_error_free(nint error);

    [DllImport(GObjectName)]
    private static extern void g_object_unref(nint obj);
}
