// The editor host: one WebKit.WebView running the bundled web editor (App/EditorWeb, copied next to the binary) and the
// transport of Core's EditorBridge. Windows: EditorHost in windows/src/FlyPad.App/Editor/EditorHost.cs.
//
// The page is locked down: an ephemeral network session (nothing on disk), navigation only to editor.html, no new windows,
// no downloads, no permissions, a context menu with only the editing items, developer extras only in Debug. Messages
// come from `window.webkit.messageHandlers.flypad` and only the five the host takes reach the bridge; calls go through
// WebKitCall's fixed function body. The view is created on the first show and destroyed after it was hidden for a while.
using FlyPad.Core.Bridge;
using FlyPad.Linux.Core.Bridge;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Editor;

/// <summary>
/// One editor page and its <see cref="EditorBridge"/>. Create and use it on the GLib main thread. The calls below never
/// throw: without a loaded page they return at once (false, empty), and a failed or timed-out call is logged and gives the
/// same. The page keeps at most <see cref="MaxLive"/> editors; the host tracks which from its own calls (never from page
/// messages), so a reload re-opens them.
/// </summary>
internal sealed class EditorHost
{
    /// <summary>Mirrors the page's MAX_LIVE (editor/src/main.ts).</summary>
    public const int MaxLive = 3;

    public static readonly TimeSpan DefaultIdleRelease = TimeSpan.FromMinutes(10);

#if DEBUG
    public const bool IsDebug = true;
#else
    public const bool IsDebug = false;
#endif

    // The right-click menu keeps only these (WebKit's editing menu on macOS).
    private static readonly HashSet<WebKit.ContextMenuAction> EditingActions =
        [WebKit.ContextMenuAction.Cut, WebKit.ContextMenuAction.Copy, WebKit.ContextMenuAction.Paste, WebKit.ContextMenuAction.SelectAll];

    private readonly int _uiThread = Environment.CurrentManagedThreadId;
    /// <summary>Tabs opened in the page, least recently used first. Kept across a crash reload.</summary>
    private readonly List<string> _liveTabs = [];
    /// <summary>The tabs' scroll positions in the page released last, for the next page.</summary>
    private Dictionary<string, double> _savedScroll = [];
    private WebKit.NetworkSession? _session;
    private WebKit.UserContentManager? _content;
    private IDisposable? _idleTimer;
    private bool _shown;
    private bool _releasing;
    private long _created;

    public EditorHost()
    {
        Bridge = new EditorBridge(Post, TimeSpan.FromSeconds(10), IsDebug);
    }

    public EditorBridge Bridge { get; }

    /// <summary>The view, while there is one (between the first show and the idle release).</summary>
    public WebKit.WebView? View { get; private set; }

    /// <summary>How long the view stays after a hide before it is destroyed.</summary>
    public TimeSpan IdleRelease { get; set; } = DefaultIdleRelease;

    /// <summary><c>window.flypad</c> exists: the page finished loading and has not failed since.</summary>
    public bool IsPageLoaded { get; private set; }
    private bool _loadFailed;

    /// <summary>A view was created: the window puts it in place.</summary>
    public event Action<WebKit.WebView>? ViewCreated;

    /// <summary>The view is about to be destroyed: the window removes it from its parent.</summary>
    public event Action<WebKit.WebView>? ViewReleasing;

    /// <summary>The editor page finished loading (first load, or a reload after a crash), with the tabs that were live,
    /// least recently used first: open them again from the host's text.</summary>
    public event Action<IReadOnlyList<string>>? PageLoaded;

    /// <summary>The page's editors are gone (its process died); the page reloads.</summary>
    public event Action? PageReset;

    /// <summary>Edits that the host flushed itself (before an eviction or the idle release): give them to the store.</summary>
    public event Action<IReadOnlyList<EditorEdit>>? Flushed;

    private static string EditorUri => new Uri(Path.Combine(AppContext.BaseDirectory, "EditorWeb", "editor.html")).AbsoluteUri;

    // ---- Lifecycle ---------------------------------------------------------------------------------------------

    /// <summary>The panel is shown: cancels the pending release and creates the view when there is none.</summary>
    public void Show()
    {
        _shown = true;
        _idleTimer?.Dispose();
        _idleTimer = null;
        if (View is null) Create();
    }

    /// <summary>The panel is hidden: the view is destroyed after <see cref="IdleRelease"/> (one one-shot timeout per hide).</summary>
    public void Hide()
    {
        _shown = false;
        _idleTimer?.Dispose();
        _idleTimer = null;
        if (View is not null) _idleTimer = Ui.After(IdleRelease, () => _ = ReleaseAsync());
    }

    /// <summary>Flushes every live editor, then destroys the view and its processes. Not while shown; no-op without a view.</summary>
    public async Task ReleaseAsync()
    {
        _idleTimer = null;
        if (View is null || _shown || _releasing) return;
        _releasing = true;
        try
        {
            var scroll = await TryAsync("scrollPositions", () => Bridge.ScrollPositionsAsync(), []);
            var edits = await FlushAsync();
            // Shown again while the flush ran: keep the view.
            if (_shown || View is null) return;
            if (edits.Count > 0) Flushed?.Invoke(edits);
            _savedScroll = scroll;
            Destroy();
        }
        finally
        {
            _releasing = false;
        }
    }

    private void Create()
    {
        WebKit.Module.Initialize();
        _created = Environment.TickCount64;
        _session = WebKit.NetworkSession.NewEphemeral();
        _session.OnDownloadStarted += OnDownloadStarted;
        _content = WebKit.UserContentManager.New();
        _content.RegisterScriptMessageHandler("flypad", null);
        _content.OnScriptMessageReceived += OnScriptMessage;
        // Ctrl-click opens links (editor/src/main.ts: __flypadCtrlOpensLinks; macOS keeps Cmd-click only).
        _content.AddScript(WebKit.UserScript.New("window.__flypadCtrlOpensLinks = true;", WebKit.UserContentInjectedFrames.TopFrame,
            WebKit.UserScriptInjectionTime.Start, null, null));
        var view = WebKit.WebView.NewWithProperties(
        [
            new GObject.ConstructArgument("network-session", new GObject.Value(_session)),
            new GObject.ConstructArgument("user-content-manager", new GObject.Value(_content)),
        ]);
        view.SetVexpand(true);
        view.SetHexpand(true);
        var settings = view.GetSettings();
        settings.EnableDeveloperExtras = IsDebug;
        settings.EnableWriteConsoleMessagesToStdout = IsDebug;
        view.OnDecidePolicy += OnDecidePolicy;
        view.OnLoadChanged += OnLoadChanged;
        view.OnLoadFailed += OnLoadFailed;
        view.OnPermissionRequest += OnPermissionRequest;
        view.OnContextMenu += OnContextMenu;
        view.OnWebProcessTerminated += OnWebProcessTerminated;
        View = view;
        Log.Event("webview created", ("pid", Environment.ProcessId));
        ViewCreated?.Invoke(view);
        view.LoadUri(EditorUri);
    }

    private void Destroy()
    {
        DisposeView();
        // After DisposeView returned, so no local of this frame still holds a wrapper: an unoptimized (Debug) JIT keeps
        // locals alive to the end of their method, and a wrapper that is still referenced keeps its GObject (and the
        // WebKit processes) alive.
        CollectWrappers();
        Log.Event("webview released", ("pid", Environment.ProcessId));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void DisposeView()
    {
        var view = View!;
        IsPageLoaded = false;
        _liveTabs.Clear();
        ViewReleasing?.Invoke(view);
        view.OnDecidePolicy -= OnDecidePolicy;
        view.OnLoadChanged -= OnLoadChanged;
        view.OnLoadFailed -= OnLoadFailed;
        view.OnPermissionRequest -= OnPermissionRequest;
        view.OnContextMenu -= OnContextMenu;
        view.OnWebProcessTerminated -= OnWebProcessTerminated;
        _content!.OnScriptMessageReceived -= OnScriptMessage;
        _content.UnregisterScriptMessageHandler("flypad", null);
        _content.RemoveAllScripts();
        _session!.OnDownloadStarted -= OnDownloadStarted;
        view.Dispose();
        _content.Dispose();
        _session.Dispose();
        View = null;
        _content = null;
        _session = null;
    }

    /// <summary>The managed wrappers keep GObject references until they are finalized: collect now (spike S5's release step).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void CollectWrappers()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    // ---- Bridge calls ------------------------------------------------------------------------------------------

    /// <summary>Opens a tab's editor and shows it; false when the page did not take it. Over MAX_LIVE, the least recently
    /// used tab's edit is flushed first (and handed to <see cref="Flushed"/>).</summary>
    public async Task<bool> OpenAsync(string tabId, EditorTabOptions options)
    {
        if (!_liveTabs.Contains(tabId) && _liveTabs.Count >= MaxLive && IsPageLoaded)
        {
            var lru = _liveTabs[0];
            var edits = await FlushAsync(lru);
            if (edits.Count > 0) Flushed?.Invoke(edits);
        }
        var opened = await TryAsync("open", async () =>
        {
            await Bridge.OpenAsync(tabId, options);
            return true;
        }, false);
        if (opened) Touch(tabId);
        return opened;
    }

    /// <summary>Shows a live tab; false when it has no live editor (then open it).</summary>
    public async Task<bool> ActivateAsync(string tabId)
    {
        var live = await TryAsync("activate", () => Bridge.ActivateAsync(tabId), false);
        if (live) Touch(tabId);
        return live;
    }

    public Task<bool> ReplaceAsync(string tabId, string text, int rev) =>
        TryAsync("replace", () => Bridge.ReplaceAsync(tabId, text, rev), false);

    public Task<bool> SetModeAsync(string tabId, EditorMode mode) =>
        TryAsync("setMode", () => Bridge.SetModeAsync(tabId, mode), false);

    public Task SetWrapAsync(bool on) => TryAsync("setWrap", async () =>
    {
        await Bridge.SetWrapAsync(on);
        return true;
    }, false);

    public Task SetThemeAsync(EditorTheme theme) => TryAsync("setTheme", async () =>
    {
        await Bridge.SetThemeAsync(theme);
        return true;
    }, false);

    /// <summary>The unsent edits of one tab, or of every live tab; they count as sent. Untrusted: give them to the store.</summary>
    public Task<List<EditorEdit>> FlushAsync(string? tabId = null) =>
        TryAsync("flush", () => Bridge.FlushAsync(tabId), []);

    /// <summary>Destroys a tab's editor (flush first).</summary>
    public async Task CloseAsync(string tabId)
    {
        await TryAsync("close", async () =>
        {
            await Bridge.CloseAsync(tabId);
            return true;
        }, false);
        _liveTabs.Remove(tabId);
    }

    public Task<List<EditorHeading>> HeadingsAsync(string tabId) =>
        TryAsync("headings", () => Bridge.HeadingsAsync(tabId), []);

    /// <summary>Gives the editor the keyboard, then puts the caret at the tab's <paramref name="index"/>-th heading.</summary>
    public Task<bool> ScrollToHeadingAsync(string tabId, int index)
    {
        View?.GrabFocus();
        return TryAsync("scrollToHeading", () => Bridge.ScrollToHeadingAsync(tabId, index), false);
    }

    /// <summary>
    /// Selects a search match in the tab's editor and scrolls it into view (line 1-based, from/to UTF-16 columns of the
    /// line; the page clamps them). <paramref name="focus"/>: the web view and the editor take the keyboard; else the
    /// keyboard stays where it is (the page draws the match without it). False when the page found no such range.
    /// </summary>
    public Task<bool> RevealMatchAsync(string tabId, int line, int from, int to, bool focus)
    {
        if (focus) View?.GrabFocus();
        return TryAsync("revealMatch", () => Bridge.RevealMatchAsync(tabId, line, from, to, focus), false);
    }

    /// <summary>Gives the web view the keyboard and puts the caret in the active editor.</summary>
    public Task FocusAsync()
    {
        View?.GrabFocus();
        return TryAsync("focus", async () =>
        {
            await Bridge.FocusAsync();
            return true;
        }, false);
    }

#if DEBUG
    /// <summary>Types text into the tab's editor as a user edit (Debug bridges only).</summary>
    public Task<bool> DebugInsertAsync(string tabId, string text) =>
        TryAsync("debugInsert", () => Bridge.DebugInsertAsync(tabId, text), false);
#endif

    private Task RestoreScrollAsync(Dictionary<string, double> positions) => TryAsync("restoreScroll", async () =>
    {
        await Bridge.RestoreScrollAsync(positions);
        return true;
    }, false);

    /// <summary>A live editor became the most recently used; the page evicts the least recently used beyond MAX_LIVE.</summary>
    private void Touch(string tabId)
    {
        _liveTabs.Remove(tabId);
        _liveTabs.Add(tabId);
        if (_liveTabs.Count > MaxLive) _liveTabs.RemoveRange(0, _liveTabs.Count - MaxLive);
    }

    private async Task<T> TryAsync<T>(string name, Func<Task<T>> call, T fallback)
    {
        if (!IsPageLoaded) return fallback;
        try
        {
            return await call();
        }
        catch (Exception error)
        {
            // A page error, a timeout or a reply that does not decode (the page is untrusted).
            Log.Event("bridge call failed", ("name", name), ("error", error.GetType().Name));
            return fallback;
        }
    }

    // ---- Transport ---------------------------------------------------------------------------------------------

    /// <summary>EditorBridge's transport. Bridge calls may resume off the main thread, so posts are marshalled there.</summary>
    private void Post(string json)
    {
        if (Environment.CurrentManagedThreadId == _uiThread) PostNow(json);
        else Ui.Post(() => PostNow(json));
    }

    private void PostNow(string json)
    {
        var call = WebKitCall.Prepare(json, IsDebug, out var refusal);
        if (call is null)
        {
            if (refusal is not null) Bridge.Receive(refusal);
            return;
        }
        if (View is null)
        {
            Bridge.Receive(WebKitCall.ReplyError(call.Id, "no web view"));
            return;
        }
        try
        {
            WebKitNative.CallAsyncJavaScript(View.Handle.DangerousGetHandle(), WebKitCall.Body, WebKitCall.ArgumentName, call.Argument,
                (result, error) => Bridge.Receive(result is not null ? WebKitCall.ReplyOk(call.Id, result) : WebKitCall.ReplyError(call.Id, error ?? "unknown error")));
        }
        catch (Exception exception)
        {
            Bridge.Receive(WebKitCall.ReplyError(call.Id, exception.GetType().Name));
        }
    }

    // ---- Page --------------------------------------------------------------------------------------------------

    private void OnScriptMessage(WebKit.UserContentManager sender, WebKit.UserContentManager.ScriptMessageReceivedSignalArgs args)
    {
        // The page is untrusted: whatever it posts is parsed defensively, and a bad message is dropped.
        try
        {
            Bridge.Receive(WebKitCall.FilterInbound(args.Value.ToJson(0)));
        }
        catch (Exception error)
        {
            Log.Event("page message dropped", ("error", error.GetType().Name));
        }
    }

    private bool OnDecidePolicy(WebKit.WebView sender, WebKit.WebView.DecidePolicySignalArgs args)
    {
        var decision = args.Decision;
        switch (args.DecisionType)
        {
            case WebKit.PolicyDecisionType.NavigationAction:
            {
                var uri = decision is WebKit.NavigationPolicyDecision navigation ? navigation.NavigationAction.GetRequest().GetUri() : null;
                if (string.Equals(uri, EditorUri, StringComparison.Ordinal))
                {
                    decision.Use();
                }
                else
                {
                    decision.Ignore();
                    Log.Event("navigation refused");
                }
                return true;
            }
            case WebKit.PolicyDecisionType.NewWindowAction:
                decision.Ignore();
                Log.Event("new window refused");
                return true;
            default:
                decision.Use();
                return true;
        }
    }

    private void OnLoadChanged(WebKit.WebView sender, WebKit.WebView.LoadChangedSignalArgs args)
    {
        switch (args.LoadEvent)
        {
            case WebKit.LoadEvent.Started:
                IsPageLoaded = false;
                _loadFailed = false;
                break;
            case WebKit.LoadEvent.Finished:
                // WebKit emits Finished after load-failed too: a failed load is never "loaded".
                if (_loadFailed) break;
                IsPageLoaded = true;
                Log.Event("editor page loaded", ("ms", Environment.TickCount64 - _created));
                List<string> reopen = [.. _liveTabs];
                _liveTabs.Clear();
                // Sent before any open that PageLoaded queues: the page takes calls in order.
                if (_savedScroll.Count > 0) _ = RestoreScrollAsync(_savedScroll);
                _savedScroll = [];
                PageLoaded?.Invoke(reopen);
                break;
        }
    }

    private bool OnLoadFailed(WebKit.WebView sender, WebKit.WebView.LoadFailedSignalArgs args)
    {
        IsPageLoaded = false;
        _loadFailed = true;
        Log.Event("editor page failed to load");
        return false;
    }

    private static bool OnPermissionRequest(WebKit.WebView sender, WebKit.WebView.PermissionRequestSignalArgs args)
    {
        args.Request.Deny();
        return true;
    }

    private static void OnDownloadStarted(WebKit.NetworkSession sender, WebKit.NetworkSession.DownloadStartedSignalArgs args) =>
        args.Download.Cancel();

    private static bool OnContextMenu(WebKit.WebView sender, WebKit.WebView.ContextMenuSignalArgs args)
    {
        var menu = args.ContextMenu;
        for (var i = (int)menu.GetNItems() - 1; i >= 0; i--)
        {
            var item = menu.GetItemAtPosition((uint)i);
            if (!EditingActions.Contains(item.GetStockAction())) menu.Remove(item);
        }
        // No menu when nothing is left (a link, an image).
        return menu.GetNItems() == 0;
    }

    private void OnWebProcessTerminated(WebKit.WebView sender, WebKit.WebView.WebProcessTerminatedSignalArgs args)
    {
        Log.Event("web process terminated", ("reason", args.Reason));
        IsPageLoaded = false;
        PageReset?.Invoke();
        // A new web process takes the reload; the live tabs are re-opened on PageLoaded.
        sender.Reload();
    }
}
