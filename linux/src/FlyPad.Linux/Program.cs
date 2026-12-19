using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("linux")]

namespace FlyPad.Linux;

internal static class Program
{
    private static readonly string[] Libraries = ["libgtk-4.so.1", "libadwaita-1.so.0", "libwebkitgtk-6.0.so.4"];

    public static int Main(string[] args)
    {
        // First thing: glibc gives each thread that allocates its own malloc arena, and every arena of this process (GTK,
        // Mesa, the .NET pool) kept about 2 MB resident, 55 MB in all (spike S5 follow-up, task 12.3). The runtime's own
        // threads already exist, so only arenas created after this call are capped; the idle and soak numbers of 12.3 were
        // measured with it. Two arenas are enough here: the allocations that matter happen on the main loop (no separate
        // speed measurement). A system without glibc's mallopt simply keeps the default: this must never stop the start.
        try
        {
            mallopt(MArenaMax, 2);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        // Both run before any GTK init: they must work on a machine without a display.
        if (args.Contains("--version"))
        {
            Console.WriteLine(Version());
            return 0;
        }
        if (args.Contains("--self-check")) return SelfCheck();

        return App.Run(args);
    }

    /// <summary>Before GTK init: the editor and the floating button need X11 (XWayland on Wayland sessions).</summary>
    internal static void AllowX11Only() => gdk_set_allowed_backends("x11");

    internal static string Version() =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "unknown";

    private static int SelfCheck()
    {
        var editor = File.Exists(Path.Combine(AppContext.BaseDirectory, "EditorWeb", "editor.html")) ? "ok" : "missing";
        var ok = editor == "ok";
        foreach (var library in Libraries)
        {
            var loaded = NativeLibrary.TryLoad(library, out var handle);
            if (loaded) NativeLibrary.Free(handle);
            Console.WriteLine($"{library}: {(loaded ? "ok" : "missing")}");
            ok &= loaded;
        }
        if (!ok)
        {
            Console.WriteLine($"self-check FAILED version={Version()} editor={editor}");
            return 1;
        }
        Console.WriteLine($"self-check OK version={Version()} editor={editor}");
        return 0;
    }

    private const int MArenaMax = -8;

    [DllImport("libc")]
    private static extern int mallopt(int parameter, int value);

    // GDK 4 is part of libgtk-4 (there is no libgdk-4.so.1).
    [DllImport("libgtk-4.so.1")]
    private static extern void gdk_set_allowed_backends([MarshalAs(UnmanagedType.LPUTF8Str)] string backends);
}
