#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using FlyPad.Linux.Interop;

// The Phase 3 spikes (GATE): one process that hosts the pieces the platform risks sit in, reached with
// `FlyPad --spike <s1..s5>` (or FLYPAD_SPIKE=<name>, which vm-deploy.sh --env can set). Everything it does is logged
// as one line per event on stdout (the journal of the flypad-<name> unit). Further commands go to the running primary
// through the GApplication remote command line: `FlyPad --cmd "panel show"`. Task 12.5 deletes this folder.
namespace FlyPad.Linux.Spikes;

internal static class Log
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly object Gate = new();

    /// <summary>Milliseconds since the process started.</summary>
    public static long Ms => Clock.ElapsedMilliseconds;

    public static void Line(string text)
    {
        lock (Gate)
        {
            Console.Out.WriteLine(text);
            Console.Out.Flush();
        }
    }
}

/// <summary>Posts work to the GLib main loop (thread-safe).</summary>
internal static class UI
{
    public static void Post(Action action) =>
        GLib.Functions.IdleAdd(200, () =>
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Log.Line($"ui action failed: {e}");
            }
            return false;
        });

    public static void After(uint ms, Action action) =>
        GLib.Functions.TimeoutAdd(0, ms, () =>
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Log.Line($"timer action failed: {e}");
            }
            return false;
        });
}

internal static class SpikeApp
{
    private static Adw.Application _app = null!;
    private static string? _name;
    private static bool _started;
    private static FloatWindow? _button;
    private static PanelWindow? _panel;
    private static WebHost? _web;

    public static Adw.Application App => _app;

    public static int Run(string? name, string[] args)
    {
        _name = name;
        if (!X11Check.Ok()) return 1;
        Program.AllowX11Only();
        _app = Adw.Application.New("com.math2it.flypad", Gio.ApplicationFlags.HandlesCommandLine);
        _app.OnCommandLine += (_, a) => OnCommandLine(a.CommandLine);
        return _app.RunWithSynchronizationContext([Environment.ProcessPath ?? "FlyPad", .. args]);
    }

    private static int OnCommandLine(Gio.ApplicationCommandLine commandLine)
    {
        var argv = commandLine.GetArguments(out _);
        try
        {
            Log.Line($"command-line remote={commandLine.IsRemote} args=[{string.Join(" | ", argv.Skip(1))}]");
            if (!_started)
            {
                _started = true;
                _app.Hold();
                Start();
            }
            for (var i = 1; i < argv.Length; i++)
            {
                var a = argv[i];
                if (a == "--spike") i++;
                else if (a == "--cmd" && i + 1 < argv.Length) Dispatch(argv[++i]);
                else if (a == "--toggle") Dispatch("toggle remote");
                else if (a.StartsWith("--", StringComparison.Ordinal)) Log.Line($"command-line ignored option {a}");
                else Dispatch("open " + a);
            }
        }
        catch (Exception e)
        {
            Log.Line($"command-line failed: {e}");
            return 1;
        }
        finally
        {
            // GirCore's wrapper keeps a reference on the GApplicationCommandLine until it is collected, and the remote process
            // waits for the last reference: drop it now, or `flypad --toggle` would not exit until the next GC.
            commandLine.Dispose();
            UI.Post(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Log.Line("command-line: gc after handler");
            });
        }
        return 0;
    }

    private static void Start()
    {
        Log.Line($"spike={_name ?? "(none)"} started pid={Environment.ProcessId} t={Log.Ms}");
        Dispatch("env");
        Css.Install();
        switch (_name)
        {
            case "s3":
                _ = SpikePortal.RunAsync();
                break;
            case "s4":
                SpikeTray.Start();
                break;
            case "s5":
                // The skeleton: the floating button only. No panel, no WebView, until a command asks.
                Dispatch("btn show 200 200");
                break;
        }
    }

    private static PanelWindow Panel() => _panel ??= new PanelWindow(() => _web);

    private static FloatWindow Button() => _button ??= new FloatWindow("button", 44, 44, noInput: true, ButtonContent);

    private static Gtk.Widget ButtonContent(Gtk.Window window)
    {
        var dot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        dot.AddCssClass("fp-dot");
        dot.SetSizeRequest(44, 44);
        var label = Gtk.Label.New("F");
        label.AddCssClass("fp-dot-label");
        label.SetHexpand(true);
        label.SetVexpand(true);
        dot.Append(label);
        var click = Gtk.GestureClick.New();
        click.OnPressed += (_, _) =>
        {
            Log.Line($"button click panel_active={_panel?.Window.Win.IsActive ?? false}");
            Toggle("button");
        };
        dot.AddController(click);
        DropFiles.Attach(window, "button");
        return dot;
    }

    public static void Toggle(string from)
    {
        Log.Line($"toggle from={from}");
        var panel = Panel();
        if (panel.Visible && panel.Window.Win.IsActive) panel.Hide();
        else panel.Show(from);
    }

    private static void Dispatch(string line)
    {
        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return;
        string Arg(int i) => i < parts.Length ? parts[i] : "";
        Log.Line($"command {line}");
        switch (parts[0])
        {
            case "toggle":
                Toggle(parts.Length > 1 ? parts[1] : "remote");
                break;
            case "open":
                Log.Line($"open path={(parts.Length > 1 ? line[5..].Trim() : "")}");
                break;
            case "quit":
                Log.Line("quit");
                _app.Release();
                _app.Quit();
                break;
            case "env":
                Env.Dump();
                break;
            case "gc":
                Memory.FullGc();
                break;
            case "scale":
                Env.LogScale(_button?.Win, _panel?.Window.Win);
                break;
            case "btn":
                ButtonCommand(parts);
                break;
            case "panel":
                PanelCommand(parts);
                break;
            case "pos":
            {
                var q = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                PositionTest(q.Length > 1 ? q[1] : "", q.Length > 2 ? q[2] : "", q.Length > 3 ? q[3] : "");
            }
                break;
            case "web":
                WebCommand(parts);
                break;
            case "ed":
                EditorCommand(line);
                break;
            case "portal":
                _ = SpikePortal.RunAsync();
                break;
            case "tray":
                SpikeTray.Command(Arg(1));
                break;
            default:
                Log.Line($"unknown command {parts[0]}");
                break;
        }
    }

    private static void ButtonCommand(string[] p)
    {
        var verb = p.Length > 1 ? p[1] : "show";
        var button = Button();
        switch (verb)
        {
            case "show":
                button.Present(p.Length > 2 ? p[2].Split(' ') : []);
                break;
            case "hide":
                button.Win.SetVisible(false);
                break;
            case "dump":
                button.Dump();
                break;
            case "notake":
                button.RemoveTakeFocus();
                break;
            default:
                Log.Line($"unknown btn verb {verb}");
                break;
        }
    }

    private static void PanelCommand(string[] p)
    {
        var verb = p.Length > 1 ? p[1] : "show";
        var panel = Panel();
        switch (verb)
        {
            case "show":
                panel.Show("cmd");
                break;
            case "hide":
                panel.Hide();
                break;
            case "toggle":
                Toggle("cmd");
                break;
            case "dump":
                panel.Window.Dump();
                break;
            case "pager":
                panel.Window.ActivateAsPager();
                break;
            default:
                Log.Line($"unknown panel verb {verb}");
                break;
        }
    }

    private static void PositionTest(string which, string x, string y)
    {
        var window = which == "panel" ? Panel().Window : Button();
        if (!int.TryParse(x, out var lx) || !int.TryParse(y, out var ly))
        {
            Log.Line("pos needs: pos <btn|panel> <logicalX> <logicalY>");
            return;
        }
        window.MoveTest(lx, ly);
    }

    private static void WebCommand(string[] p)
    {
        switch (p.Length > 1 ? p[1] : "")
        {
            case "create":
                var panel = Panel();
                _web ??= new WebHost();
                panel.AttachWeb(_web);
                panel.Show("web-create");
                break;
            case "destroy":
                if (_web is null)
                {
                    Log.Line("web destroy: none");
                    return;
                }
                _panel?.DetachWeb(_web);
                _web.Destroy();
                _web = null;
                if (!(p.Length > 2 && p[2] == "nogc")) Memory.FullGc();
                Log.Line($"web destroyed t={Log.Ms}");
                break;
            case "probe-nav":
                // A fixed navigation away from editor.html: decide-policy must refuse it.
                _web?.View?.LoadUri("https://example.com/");
                break;
            case "probe-open":
                // A fixed window.open: decide-policy (new window action) must refuse it.
                if (_web?.View is { } view) _ = view.EvaluateJavascriptAsync("window.open('https://example.com/', '_blank'); 1");
                break;
            default:
                Log.Line("web needs: create | destroy [nogc] | probe-nav | probe-open");
                break;
        }
    }

    private static void EditorCommand(string line)
    {
        if (_web is null)
        {
            Log.Line("ed: no WebView (web create first)");
            return;
        }
        var parts = line.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var verb = parts.Length > 1 ? parts[1] : "";
        var tab = parts.Length > 2 ? parts[2] : "t1";
        switch (verb)
        {
            case "open":
                _ = _web.OpenAsync(tab, parts.Length > 3 ? parts[3] : null);
                break;
            case "flush":
                _ = _web.FlushAsync();
                break;
            case "insert":
                _ = _web.InsertAsync(tab, parts.Length > 3 ? parts[3] : "x");
                break;
            case "focus":
                _ = _web.FocusAsync();
                break;
            case "close":
                _ = _web.CloseTabAsync(tab);
                break;
            default:
                Log.Line("ed needs: open <id> [text] | flush | insert <id> <text> | focus | close <id>");
                break;
        }
    }
}

internal static class Memory
{
    /// <summary>A forced, compacting collection (the budget's "release" step), logged with the managed heap size.</summary>
    public static void FullGc()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        Log.Line($"gc done heap_bytes={GC.GetTotalMemory(false)} t={Log.Ms}");
    }
}

internal static class Env
{
    public static void Dump()
    {
        string E(string n) => Environment.GetEnvironmentVariable(n) ?? "(unset)";
        Spikes.Log.Line("env DISPLAY=" + E("DISPLAY") + " WAYLAND_DISPLAY=" + E("WAYLAND_DISPLAY") + " XDG_SESSION_TYPE=" + E("XDG_SESSION_TYPE")
            + " GDK_BACKEND=" + E("GDK_BACKEND") + " GTK_IM_MODULE=" + E("GTK_IM_MODULE") + " XMODIFIERS=" + E("XMODIFIERS")
            + " QT_IM_MODULE=" + E("QT_IM_MODULE") + " WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS=" + E("WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS")
            + " WEBKIT_FORCE_SANDBOX=" + E("WEBKIT_FORCE_SANDBOX") + " GDK_SCALE=" + E("GDK_SCALE") + " GDK_DPI_SCALE=" + E("GDK_DPI_SCALE")
            + " XDG_CURRENT_DESKTOP=" + E("XDG_CURRENT_DESKTOP"));
        Spikes.Log.Line($"env xft_dpi={Xft.Dpi()} display_width={X11.Run(d => X11.XDisplayWidth(d, X11.XDefaultScreen(d)), -1)} display_height={X11.Run(d => X11.XDisplayHeight(d, X11.XDefaultScreen(d)), -1)}");
    }

    public static void LogScale(Gtk.Window? button, Gtk.Window? panel)
    {
        foreach (var (name, window) in new[] { ("button", button), ("panel", panel) })
        {
            if (window?.GetSurface() is not { } surface) continue;
            Spikes.Log.Line($"scale {name} surface_scale={surface.GetScale()} scale_factor={surface.GetScaleFactor()} size={surface.GetWidth()}x{surface.GetHeight()} xft_dpi={Xft.Dpi()}");
        }
    }
}

internal static class Xft
{
    /// <summary>Xft.dpi from the X server's RESOURCE_MANAGER; 96 when unset.</summary>
    public static double Dpi() => X11.Run(d =>
    {
        // Read the property each time: XResourceManagerString returns the copy made when the connection opened, which is
        // stale when the session sets Xft.dpi after FlyPad connected, or when the display scale changes.
        var text = X11.GetText(d, X11.Root(d), X11.Atom(d, "RESOURCE_MANAGER"), X11.XaString);
        if (text is null) return 96.0;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("Xft.dpi:", StringComparison.Ordinal) && double.TryParse(line[8..].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var dpi))
                return dpi;
        }
        return 96.0;
    }, 96.0);
}

/// <summary>No XWayland: a readable error naming XWayland, exit non-zero (spike S2 check).</summary>
internal static class X11Check
{
    public static bool Ok()
    {
        var display = Environment.GetEnvironmentVariable("DISPLAY");
        if (string.IsNullOrEmpty(display))
        {
            Console.Error.WriteLine("FlyPad needs an X11 display (XWayland on a Wayland session), and DISPLAY is not set. Install and enable XWayland (Ubuntu: the xwayland package), then start FlyPad again.");
            return false;
        }
        if (!X11.TryRun(d => 0, out _, out _))
        {
            Console.Error.WriteLine($"FlyPad could not connect to the X11 display \"{display}\" (XWayland on a Wayland session). Install and enable XWayland (Ubuntu: the xwayland package), then start FlyPad again.");
            return false;
        }
        return true;
    }
}

internal static class Css
{
    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        var provider = Gtk.CssProvider.New();
        provider.LoadFromString("""
            window.fp-button { background: transparent; }
            .fp-dot { background: #3478f6; border-radius: 22px; }
            .fp-dot-label { color: white; font-weight: bold; font-size: 18px; }
            window.fp-panel { background: transparent; }
            .fp-card { background: @window_bg_color; border-radius: 12px; border: 1px solid alpha(black, 0.25); }
            .fp-header { padding: 6px 10px; background: alpha(@accent_bg_color, 0.18); border-radius: 12px 12px 0 0; }
            .fp-grip { background: alpha(@accent_bg_color, 0.55); border-radius: 0 0 12px 0; }
            """);
        Gtk.StyleContext.AddProviderForDisplay(Gdk.Display.GetDefault()!, provider, 800);
    }
}

internal static class DropFiles
{
    [DllImport("libgtk-4.so.1")]
    private static extern nint gdk_file_list_get_files(nint list);

    [DllImport("libgobject-2.0.so.0")]
    private static extern nint g_value_get_boxed(nint value);

    [DllImport("libgio-2.0.so.0")]
    private static extern nint g_file_get_path(nint file);

    /// <summary>A file drop target on the window (capture phase, so the WebView does not take the drop).</summary>
    public static void Attach(Gtk.Widget widget, string where)
    {
        var target = Gtk.DropTarget.New(Gdk.FileList.GetGType(), Gdk.DragAction.Copy);
        target.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        target.OnDrop += (_, args) =>
        {
            var names = new List<string>();
            try
            {
                var list = g_value_get_boxed(args.Value.Handle.DangerousGetHandle());
                for (var node = gdk_file_list_get_files(list); node != 0; node = Marshal.ReadIntPtr(node, IntPtr.Size))
                {
                    var path = Marshal.PtrToStringUTF8(g_file_get_path(Marshal.ReadIntPtr(node)));
                    if (path is not null) names.Add(System.IO.Path.GetFileName(path));
                }
            }
            catch (Exception e)
            {
                Log.Line($"drop target={where} could not read the file list: {e.Message}");
            }
            Log.Line($"drop target={where} files={names.Count} first={(names.Count > 0 ? names[0] : "")}");
            return true;
        };
        widget.AddController(target);
    }
}
#endif
