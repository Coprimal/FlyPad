// The application: the Adw.Application, the floating button and the panel (Phase 6) that hosts the editor, the tabs
// (Core's TabStore) and the editor host. Debug builds add DebugHooks.
using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;
using FlyPad.Linux.Documents;
using FlyPad.Linux.Editor;
using FlyPad.Linux.Float;
using FlyPad.Linux.Panel;
using FlyPad.Linux.Services;
using FlyPad.Linux.Windowing;

namespace FlyPad.Linux;

internal sealed class App
{
    private readonly Adw.Application _app = Adw.Application.New("com.math2it.flypad", Gio.ApplicationFlags.HandlesCommandLine);
    private readonly EditorHost _host = new();
    private DocumentsController? _documents;
    private bool _quitting;
    private PanelRoot? _root;
    private SettingsService? _settings;
    private PanelWindow? _panel;
    private FloatingButtonWindow? _button;
    private PanelController? _controller;
    private bool _started;
    /// <summary>The panel's first frame was painted and the editor load started (ends a <see cref="WhenShownAsync"/> wait).</summary>
    private TaskCompletionSource _painted = new(TaskCreationOptions.RunContinuationsAsynchronously);
#if DEBUG
    private DebugOptions _options = DebugOptions.None;
#endif

    public static int Run(string[] args)
    {
        // Before GTK init: the editor and the floating button need X11 (XWayland on Wayland sessions).
        Program.AllowX11Only();
        var app = new App();
        // Application.Run takes argv[0] first.
        return app._app.RunWithSynchronizationContext([Environment.ProcessPath ?? "FlyPad", .. args]);
    }

    private App()
    {
        _app.OnCommandLine += (_, a) => OnCommandLine(a.CommandLine);
        _app.OnShutdown += (_, _) => Shutdown();
    }

    public TabStore Store => _documents!.Store;

    /// <summary>The tabs: the shortcuts, the save dialogs and the drops call it.</summary>
    public DocumentsController Documents => _documents!;

    /// <summary>The panel's content (tab row, toolbar, content card, the Settings slot).</summary>
    public PanelRoot Root => _root!;

    public EditorHost Host => _host;

    /// <summary>Shows, hides and anchors the panel: every way to open or close it (button, hotkey, tray, DEBUGCMD) goes through it.</summary>
    public PanelController Controller => _controller!;

    private int OnCommandLine(Gio.ApplicationCommandLine commandLine)
    {
        var deferred = false;
        try
        {
            var args = commandLine.GetArguments(out _).Skip(1).ToArray();
#if DEBUG
            if (!_started) _options = DebugOptions.Parse(args);
#endif
            Start();
#if DEBUG
            if (DebugHooks.Batch(args) is { } batch)
            {
                if (DebugHooks.Wait(args))
                {
                    deferred = true;
                    _ = RunBatchAsync(batch, commandLine);
                }
                else _ = RunBatchAsync(batch, null);
            }
#endif
        }
        catch (Exception error)
        {
            Log.Event("command line failed", ("error", error.GetType().Name));
            return 1;
        }
        finally
        {
            if (!deferred) ReleaseCommandLine(commandLine);
        }
        return 0;
    }

    /// <summary>GirCore's wrapper keeps a reference on the GApplicationCommandLine until it is collected, and the remote
    /// process waits for the last one: drop it now (spike S3), or the second process would not exit until the next GC.</summary>
    private static void ReleaseCommandLine(Gio.ApplicationCommandLine commandLine)
    {
        commandLine.Dispose();
        Ui.Post(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        });
    }

    private void Start()
    {
        if (_started) return;
        _started = true;
        Log.Event("started", ("pid", Environment.ProcessId));
        var dataDirectory = DataDirectory();
        Directory.CreateDirectory(dataDirectory);
        var sessions = new SessionStore(dataDirectory);
        _settings = new SettingsService(Path.Combine(dataDirectory, "settings.json"));
        _documents = new DocumentsController(_host, _settings, sessions) { PageTheme = PageTheme };
        _host.Bridge.Escape += () => _controller!.Hide();
        _host.Bridge.OpenLink += ShellActions.OpenLink;
        _host.Bridge.Copy += ShellActions.CopyText;
#if DEBUG
        if (_options.IdleReleaseSeconds is { } seconds) _host.IdleRelease = TimeSpan.FromSeconds(seconds);
#endif
        // FlyPad lives in the button and the tray, not in a window: without a hold the application would quit when the
        // panel is hidden.
        _app.Hold();
        CreateFloat();
#if DEBUG
        if (_options.OpenPanel) _controller!.Show();
#endif
    }

    private string DataDirectory()
    {
#if DEBUG
        if (_options.DataDirectory is { } directory) return directory;
#endif
        var home = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(home) || !Path.IsPathRooted(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(home, "FlyPad");
    }

    /// <summary>The page follows the color scheme libadwaita shows (the card around it does too).</summary>
    private static EditorTheme PageTheme() => Adw.StyleManager.GetDefault().GetDark() ? EditorTheme.Dark : EditorTheme.Light;

    private void Shutdown()
    {
        try
        {
            _documents?.Store.SaveNow();
            // Settings are written on the thread pool: wait for the queued writes (the last drop or resize).
            _settings?.WhenWritten().Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception error)
        {
            Log.Event("save at quit failed", ("error", error.GetType().Name));
        }
        Log.Event("quit");
    }

    // ---- Button and panel --------------------------------------------------------------------------------------

    private void CreateFloat()
    {
        PanelWindow? panel = null;
        var button = new FloatingButtonWindow(_settings!);
        panel = new PanelWindow(() => new PanelAnchor(button.Frame, button.Edge, button.Display.WorkArea),
            noInput: ShowWithoutFocus());
        // Closing (Alt+F4) only hides: the application stays in the button.
        panel.Window.OnCloseRequest += (_, _) =>
        {
            _controller!.Hide();
            return true;
        };
        ShellActions.Parent = panel.Window;
        _panel = panel;
        _button = button;
        _controller = new PanelController(panel, button, _settings!);
        button.FilesDropped += paths =>
        {
            if (_controller.IsBusy) return;
            _controller.Show();
            _documents!.Open(paths);
        };
        _root = new PanelRoot(panel, _controller, _documents!, _settings!, _host);
        // The panel is on screen with the placeholder when Shown is raised: the editor loads after, never in the click.
        _controller.Shown += OnPanelShown;
        _controller.Hidden += OnPanelHidden;
        Displays.Watch();
        button.Show();
    }

    private bool ShowWithoutFocus()
    {
#if DEBUG
        return _options.ShowWithoutFocus;
#else
        return false;
#endif
    }

    private void OnPanelShown()
    {
        _host.Show();
        Log.Event("panel shown");
        _documents!.PanelWillShow(focus: true);
        _painted.TrySetResult();
    }

    private void OnPanelHidden()
    {
        _documents!.PanelDidHide();
        _host.Hide();
        // A wait for a first frame that never came ends; the next show starts a new one.
        _painted.TrySetResult();
        _painted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Show() => _controller!.Show();

    public void Hide() => _controller!.Hide();

    public void Toggle() => _controller!.Toggle();

    /// <summary>The panel painted its first frame, the page is loaded and every host step queued so far ran.</summary>
    public async Task WhenShownAsync()
    {
        if (_controller!.IsShown) await _painted.Task;
        await _documents!.WhenSettledAsync();
    }

    // ---- Operations the debug commands and later phases use ----------------------------------------------------

    /// <summary>Every quit (DEBUGCMD, tray) goes here: the editors' unsent edits are flushed (2 s at most, the GLib loop still
    /// running) before the application is released; Shutdown then saves the session. A second call does nothing.</summary>
    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _ = QuitAsync();
    }

    private async Task QuitAsync()
    {
        try
        {
            if (_documents is { } documents) await documents.FlushForQuitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception error)
        {
            Log.Event("flush at quit failed", ("error", error.GetType().Name));
        }
        _app.Release();
        _app.Quit();
    }

    public Task NewTabAsync() => _documents!.NewTabSettledAsync();

    public Task SelectTabAsync(int index) => _documents!.SelectIndexSettledAsync(index);

    public Task CloseTabAsync(int index) => _documents!.CloseIndexSettledAsync(index);

    public Task OpenFileAsync(string path) => _documents!.OpenSettledAsync(path);

    public Task ToggleModeAsync() => _documents!.ToggleModeSettledAsync();

#if DEBUG
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    public Task<bool> InsertAsync(string text) => _documents!.InsertAsync(text);

    private async Task RunBatchAsync(IReadOnlyList<string> batch, Gio.ApplicationCommandLine? waiter)
    {
        var exit = 0;
        foreach (var line in batch)
        {
            var run = DebugHooks.RunAsync(this, line);
            var finished = await Task.WhenAny(run, Task.Delay(CommandTimeout));
            if (finished != run)
            {
                Log.Event("debug command timed out", ("command", line.Split(' ')[0]));
                exit = 3;
                break;
            }
            try
            {
                await run;
            }
            catch (Exception error)
            {
                Log.Event("debug command failed", ("command", line.Split(' ')[0]), ("error", error.GetType().Name));
                exit = 1;
                break;
            }
        }
        if (waiter is null) return;
        waiter.SetExitStatus(exit);
        ReleaseCommandLine(waiter);
    }
#endif
}
