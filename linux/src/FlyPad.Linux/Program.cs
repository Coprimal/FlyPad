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
        // Both run before any GTK init: they must work on a machine without a display.
        if (args.Contains("--version"))
        {
            Console.WriteLine(Version());
            return 0;
        }
        if (args.Contains("--self-check")) return SelfCheck();

#if DEBUG
        // Phase 3 spikes: `--spike <name>` (or FLYPAD_SPIKE; `--cmd` goes to a running spike). Task 12.5 deletes this block and
        // the spike files of Debug/.
        if (SpikeName(args) is not null || args.Contains("--cmd")) return Spikes.SpikeApp.Run(SpikeName(args), args);
#endif
        return App.Run(args);
    }

#if DEBUG
    private static string? SpikeName(string[] args)
    {
        var at = Array.IndexOf(args, "--spike");
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : Environment.GetEnvironmentVariable("FLYPAD_SPIKE");
    }
#endif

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

    // GDK 4 is part of libgtk-4 (there is no libgdk-4.so.1).
    [DllImport("libgtk-4.so.1")]
    private static extern void gdk_set_allowed_backends([MarshalAs(UnmanagedType.LPUTF8Str)] string backends);
}
