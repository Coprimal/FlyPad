// The application: the Adw.Application, the floating button and the panel (Phase 6) that hosts the editor, the tabs
// (Core's TabStore) and the editor host. Debug builds add DebugHooks.
using System.Text;
using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;
using FlyPad.Linux.Editor;
using FlyPad.Linux.Float;
using FlyPad.Linux.Services;
using FlyPad.Linux.Windowing;

namespace FlyPad.Linux;

internal sealed class App
{
    private readonly Adw.Application _app = Adw.Application.New("com.math2it.flypad", Gio.ApplicationFlags.HandlesCommandLine);
    private readonly EditorHost _host = new();
    private readonly Gtk.Overlay _overlay = Gtk.Overlay.New();
    private readonly Gtk.Label _placeholder = Gtk.Label.New("Loading\u2026");
    private SessionStore? _sessions;
    private TabStore? _store;
    private SettingsService? _settings;
    private PanelWindow? _panel;
    private FloatingButtonWindow? _button;
    private PanelController? _controller;
    private bool _started;
    /// <summary>The last queued host step; the next one starts after it, so a late answer never shows over a newer switch.</summary>
    private Task _tail = Task.CompletedTask;
    private TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        _placeholder.AddCssClass("background");
        _placeholder.AddCssClass("dim-label");
    }

    public TabStore Store => _store!;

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
        _sessions = new SessionStore(dataDirectory);
        _settings = new SettingsService(Path.Combine(dataDirectory, "settings.json"));
        _store = new TabStore(_sessions, Ui.Post, (delay, action) => Ui.After(delay, action), ShellActions.MoveToTrash,
            () => EditorMode.Wysiwyg);
        _host.ViewCreated += OnViewCreated;
        _host.ViewReleasing += OnViewReleasing;
        _host.PageLoaded += OnPageLoaded;
        _host.Flushed += ApplyEdits;
        _host.Bridge.Ready += OnReady;
        // The page is untrusted: TabStore.Apply drops an edit for a tab it does not own, or with a stale rev.
        _host.Bridge.Changed += OnChanged;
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

    private void Shutdown()
    {
        try
        {
            _store?.SaveNow();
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
        _overlay.AddOverlay(_placeholder);
        _overlay.SetVexpand(true);
        panel.SetBody(_overlay);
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
        if (!_host.IsPageLoaded && _loaded.Task.IsCompleted) _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Show();
        Log.Event("panel shown");
        // A page that is still loading opens the active tab when it is done (OnPageLoaded).
        if (_host.IsPageLoaded) Enqueue(() => ShowActiveAsync(focus: true));
        _painted.TrySetResult();
    }

    private void OnPanelHidden()
    {
        _host.Hide();
        // A wait for a first frame that never came ends; the next show starts a new one.
        _painted.TrySetResult();
        _painted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void OnViewCreated(WebKit.WebView view)
    {
        _placeholder.SetVisible(true);
        _overlay.SetChild(view);
    }

    private void OnViewReleasing(WebKit.WebView view)
    {
        // A hidden window keeps the focused view in its focus chain: clear it, or the view (and the WebKit processes)
        // outlive the release.
        _panel?.Window.SetFocus(null);
        _overlay.SetChild(null);
        _placeholder.SetVisible(true);
    }

    public void Show() => _controller!.Show();

    public void Hide() => _controller!.Hide();

    public void Toggle() => _controller!.Toggle();

    /// <summary>The page is loaded and the active tab (and any tab live before a crash) is open.</summary>
    public async Task WhenShownAsync()
    {
        if (_controller!.IsShown) await _painted.Task;
        if (!_host.IsPageLoaded) await _loaded.Task;
        await _tail;
    }

    // ---- Tabs and the page -------------------------------------------------------------------------------------

    private static string TabId(Guid id) => id.ToString("D").ToUpperInvariant();

    private void OnPageLoaded(IReadOnlyList<string> reopen)
    {
        _loaded.TrySetResult();
        Enqueue(async () =>
        {
            // After a crash, the tabs that were live come back, least recently used first; the active tab last.
            var active = _store!.ActiveId is { } id ? TabId(id) : null;
            foreach (var tab in reopen)
            {
                if (tab != active && Guid.TryParse(tab, out var guid)) await OpenTabAsync(guid);
            }
            await ShowActiveAsync(focus: true);
        });
    }

    private async Task ShowActiveAsync(bool focus)
    {
        if (_store!.ActiveId is not { } id) return;
        if (_store.Find(id) is not { } document || TabStore.EditorKind(document) is null)
        {
            Log.Event("tab has no editor");
            _placeholder.SetVisible(false);
            return;
        }
        if (!await _host.ActivateAsync(TabId(id)))
        {
            if (!await OpenTabAsync(id)) return;
        }
        else OnReady(TabId(id), -1);
        if (focus) await _host.FocusAsync();
    }

    private async Task<bool> OpenTabAsync(Guid id)
    {
        var text = await _store!.TextAsync(id);
        if (_store.Find(id) is not { } document || TabStore.EditorKind(document) is not { } kind) return false;
        var filename = document.Path is { } path ? Path.GetFileName(path) : "Untitled.md";
        var mode = document.Mode == EditorMode.Source ? EditorMode.Source : EditorMode.Wysiwyg;
        // `ready` arrives before this returns.
        return await _host.OpenAsync(TabId(id), new EditorTabOptions(text, kind, filename, mode, Wrap: true, _store.Rev(id)));
    }

    private void OnReady(string tabId, int ms)
    {
        Log.Event("tab ready", ("tab", tabId), ("ms", ms));
        if (_store?.ActiveId is { } active && TabId(active) == tabId) _placeholder.SetVisible(false);
    }

    private void OnChanged(EditorEdit edit)
    {
        _store!.Apply(edit);
        Log.Event("changed", ("tab", edit.TabId), ("rev", edit.Rev), ("bytes", Encoding.UTF8.GetByteCount(edit.Text)));
        if (Guid.TryParse(edit.TabId, out var id) && _store.Find(id) is { Kind: DocumentKind.Scratch })
        {
            var path = _sessions!.ScratchPath(id);
            _store.WhenWritten(() => Log.Event("scratch write", ("bytes", File.Exists(path) ? new FileInfo(path).Length : -1)));
        }
    }

    private void ApplyEdits(IReadOnlyList<EditorEdit> edits)
    {
        foreach (var edit in edits) _store!.Apply(edit);
    }

    /// <summary>Runs host steps one after another; a failed step is logged and the next one runs.</summary>
    private Task Enqueue(Func<Task> operation)
    {
        var previous = _tail;
        _tail = RunAfterAsync(previous, operation);
        return _tail;
    }

    private static async Task RunAfterAsync(Task previous, Func<Task> operation)
    {
        await previous.ConfigureAwait(true);
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            Log.Event("host step failed", ("error", error.GetType().Name));
        }
    }

    // ---- Operations the debug commands and later phases use ----------------------------------------------------

    public void Quit()
    {
        _app.Release();
        _app.Quit();
    }

    public Task NewTabAsync()
    {
        _store!.NewTab();
        return _host.View is null ? Task.CompletedTask : Enqueue(() => ShowActiveAsync(focus: true));
    }

    public Task SelectTabAsync(int index)
    {
        if (index < 0 || index >= _store!.Tabs.Count) throw new ArgumentOutOfRangeException(nameof(index));
        _store.Select(_store.Tabs[index].Id);
        return _host.View is null ? Task.CompletedTask : Enqueue(() => ShowActiveAsync(focus: true));
    }

    public Task CloseTabAsync(int index)
    {
        if (index < 0 || index >= _store!.Tabs.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var id = _store.Tabs[index].Id;
        return Enqueue(async () =>
        {
            foreach (var edit in await _host.FlushAsync(TabId(id))) _store.Apply(edit);
            _store.Close(id);
            await _host.CloseAsync(TabId(id));
            _store.FinishClose(id);
            if (_host.View is not null) await ShowActiveAsync(focus: true);
        });
    }

    public Task OpenFileAsync(string path)
    {
        _store!.Open(path);
        return _host.View is null ? Task.CompletedTask : Enqueue(() => ShowActiveAsync(focus: true));
    }

    public Task ToggleModeAsync() => Enqueue(async () =>
    {
        if (_store!.ActiveDocument is not { Mode: { } mode } document) return;
        var next = mode == EditorMode.Source ? EditorMode.Wysiwyg : EditorMode.Source;
        _store.SetMode(document.Id, next);
        await _host.SetModeAsync(TabId(document.Id), next);
    });

#if DEBUG
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    public async Task<bool> InsertAsync(string text)
    {
        if (_store!.ActiveId is not { } id) return false;
        var inserted = false;
        await Enqueue(async () => inserted = await _host.DebugInsertAsync(TabId(id), text));
        return inserted;
    }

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
