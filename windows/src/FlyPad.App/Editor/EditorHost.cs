// The editor host: WinUI's WebView2 running the bundled web editor (App/EditorWeb, copied next to FlyPad.exe) and the
// transport of its bridge. Mac: EditorHost in App/Panel/EditorWebView.swift.
//
// The page is locked down as Histq's terminal page (TerminalWebView.LockDown): its own user data folder, one virtual
// host mapped to the EditorWeb folder and only its editor.html may load; new windows, frames, downloads, permissions
// and external schemes refused; host objects, the status bar, zoom and browser accelerator keys off, DevTools only in
// Debug. The right-click menu keeps only Cut, Copy, Paste and Select All (WebKit's editing menu on macOS).
// bridge-shim.js is injected before the page loads; messages from any other source than the editor page are ignored.
// The page is transparent so the panel's backdrop shows through.
using FlyPad.Core.Bridge;
using FlyPad.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace FlyPad.Editor;

/// <summary>
/// One editor page and its <see cref="EditorBridge"/>. Create and use it on the UI thread. The calls below never throw:
/// without a loaded page they return at once (false, empty), and a failed or timed-out call is logged and gives the
/// same. The page keeps at most <see cref="MaxLive"/> editors; the host tracks which from its own calls (never from page
/// messages), so a page reload re-opens them.
/// </summary>
internal sealed class EditorHost
{
    public const string HostName = "flypad.example";
    public const string PageUrl = "https://" + HostName + "/editor.html";

    /// <summary>Mirrors the page's MAX_LIVE (editor/src/main.ts): the tabs re-opened after the page reloads.</summary>
    private const int MaxLive = 3;

    /// <summary>The right-click menu's items that stay (CoreWebView2ContextMenuItem.Name).</summary>
    private static readonly HashSet<string> EditingMenuItems = new(StringComparer.Ordinal) { "cut", "copy", "paste", "selectAll" };

#if DEBUG
    private const bool IsDebug = true;
#else
    private const bool IsDebug = false;
#endif

    private readonly DispatcherQueue _dispatcher;
    /// <summary>Tabs opened in the page, least recently used first.</summary>
    private readonly List<string> _liveTabs = [];

    public EditorHost()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        WebView = NewWebView();
        Bridge = new EditorBridge(Post, TimeSpan.FromSeconds(10), IsDebug);
    }

    /// <summary>The control the window places; replaced after the browser process died (<see cref="WebViewReplaced"/>).</summary>
    public WebView2 WebView { get; private set; }

    public EditorBridge Bridge { get; }

    /// <summary><c>window.flypad</c> exists: the page finished loading and has not failed since.</summary>
    public bool IsPageLoaded { get; private set; }

    /// <summary>The editor page finished loading (first load or a reload after a crash), with the tabs that were live,
    /// least recently used first: open them again from the host's text.</summary>
    public event Action<IReadOnlyList<string>>? PageLoaded;

    /// <summary>The page's editors are gone (its process failed); the page reloads.</summary>
    public event Action<CoreWebView2ProcessFailedKind>? PageReset;

    /// <summary>The browser process died: <see cref="WebView"/> is a new control; the argument is the old one, which the
    /// window replaces with it.</summary>
    public event Action<WebView2>? WebViewReplaced;

    /// <summary>The installed WebView2 runtime's version; null when there is none (a missing runtime throws or gives
    /// an empty string).</summary>
    public static string? RuntimeVersion()
    {
        try
        {
            string version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return string.IsNullOrEmpty(version) ? null : version;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Starts WebView2 with FlyPad's data folder, locks it down, injects the shim and loads the editor.</summary>
    public async Task InitializeAsync()
    {
        string userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlyPadData", "WebView2");
        CoreWebView2Environment environment = await CoreWebView2Environment.CreateWithOptionsAsync(
            null, userDataFolder, new CoreWebView2EnvironmentOptions());
        await WebView.EnsureCoreWebView2Async(environment);
        CoreWebView2 core = WebView.CoreWebView2;
        LockDown(core);
        core.SetVirtualHostNameToFolderMapping(
            HostName, Path.Combine(AppContext.BaseDirectory, "EditorWeb"), CoreWebView2HostResourceAccessKind.Deny);
        await core.AddScriptToExecuteOnDocumentCreatedAsync(EditorBridge.ReadShimScript());
        core.Navigate(PageUrl);
    }

    // ---- Bridge calls ------------------------------------------------------------------------------------------

    /// <summary>Opens a tab's editor and shows it; false when the page did not take it.</summary>
    public async Task<bool> OpenAsync(string tabId, EditorTabOptions options)
    {
        bool opened = await TryAsync("open", async () =>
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
        bool live = await TryAsync("activate", () => Bridge.ActivateAsync(tabId), false);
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
        WebView.Focus(FocusState.Programmatic);
        return TryAsync("scrollToHeading", () => Bridge.ScrollToHeadingAsync(tabId, index), false);
    }

    /// <summary>
    /// Selects a search match (line 1-based, UTF-16 columns of the line) in the tab's editor and scrolls it into view; false
    /// when the page did not find it. <paramref name="focus"/>: the web view and the editor take the keyboard; else neither
    /// does (the page draws the match without the focus).
    /// </summary>
    public Task<bool> RevealMatchAsync(string tabId, int line, int from, int to, bool focus)
    {
        if (focus) WebView.Focus(FocusState.Programmatic);
        return TryAsync("revealMatch", () => Bridge.RevealMatchAsync(tabId, line, from, to, focus), false);
    }

    /// <summary>Gives the web view the keyboard and puts the caret in the active editor.</summary>
    public Task FocusAsync()
    {
        WebView.Focus(FocusState.Programmatic);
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
            AppLog.Info($"bridge call failed name={name} error={error.GetType().Name}");
            return fallback;
        }
    }

    // ---- Page --------------------------------------------------------------------------------------------------

    private static WebView2 NewWebView() => new() { DefaultBackgroundColor = Colors.Transparent };

    private void LockDown(CoreWebView2 core)
    {
        CoreWebView2Settings settings = core.Settings;
        settings.IsScriptEnabled = true;
        settings.IsWebMessageEnabled = true;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = IsDebug;
        settings.IsStatusBarEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        // On, for Cut, Copy, Paste and Select All; ContextMenuRequested drops every other item.
        settings.AreDefaultContextMenusEnabled = true;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsReputationCheckingRequired = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsSwipeNavigationEnabled = false;

        core.NavigationStarting += (_, e) =>
        {
            if (!string.Equals(e.Uri, PageUrl, StringComparison.Ordinal))
            {
                e.Cancel = true;
                return;
            }
            IsPageLoaded = false;
        };
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) =>
        {
            e.Cancel = true;
            e.Handled = true;
        };
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.ContextMenuRequested += KeepEditingItems;
        core.WebMessageReceived += (_, e) =>
        {
            if (string.Equals(e.Source, PageUrl, StringComparison.Ordinal))
                Bridge.Receive(e.WebMessageAsJson);
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess)
            {
                AppLog.Info($"editor page failed to load status={e.WebErrorStatus}");
                return;
            }
            IsPageLoaded = true;
            AppLog.Info("editor page loaded");
            List<string> reopen = [.. _liveTabs];
            _liveTabs.Clear();
            PageLoaded?.Invoke(reopen);
        };
        core.ProcessFailed += OnProcessFailed;
    }

    /// <summary>Only the editing items of the default menu; no menu when none is left (a link, an image).</summary>
    private static void KeepEditingItems(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        IList<CoreWebView2ContextMenuItem> items = e.MenuItems;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (!EditingMenuItems.Contains(items[i].Name)) items.RemoveAt(i);
        }
        if (items.Count == 0) e.Handled = true;
    }

    private void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
    {
        CoreWebView2ProcessFailedKind kind = e.ProcessFailedKind;
        if (kind is not (CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
            or CoreWebView2ProcessFailedKind.BrowserProcessExited))
            return;
        AppLog.Info($"editor process failed kind={kind}");
        IsPageLoaded = false;
        PageReset?.Invoke(kind);
        // A new render process takes the reload (the live tabs are re-opened on PageLoaded); a dead browser process
        // needs a new control and environment.
        if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            _dispatcher.TryEnqueue(Recreate);
        else
            sender.Navigate(PageUrl);
    }

    private async void Recreate()
    {
        WebView2 old = WebView;
        WebView = NewWebView();
        WebViewReplaced?.Invoke(old);
        try
        {
            old.Close();
        }
        catch (Exception)
        {
            // Already gone with its process.
        }
        try
        {
            await InitializeAsync();
        }
        catch (Exception error)
        {
            AppLog.Info($"editor not restarted: {error.GetType().Name}");
        }
    }

    /// <summary>EditorBridge's transport. Bridge calls may resume off the UI thread, so posts are marshalled there; a
    /// post without a page is dropped and its call times out.</summary>
    private void Post(string json)
    {
        if (_dispatcher.HasThreadAccess)
        {
            PostNow(json);
            return;
        }

        _dispatcher.TryEnqueue(() => PostNow(json));
    }

    private void PostNow(string json)
    {
        try
        {
            WebView.CoreWebView2?.PostWebMessageAsJson(json);
        }
        catch (Exception)
        {
            // The page or its process is gone: ProcessFailed or the next load says so.
        }
    }
}
