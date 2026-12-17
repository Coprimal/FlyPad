// The editor host: WinUI's WebView2 running the bundled web editor (App/EditorWeb, copied next to FlyPad.exe) and the
// transport of its bridge. Mac: EditorHost in App/Panel/EditorWebView.swift.
//
// The page is locked down as Histq's terminal page (TerminalWebView.LockDown): its own user data folder, one virtual
// host mapped to the EditorWeb folder and only its editor.html may load; new windows, frames, downloads, permissions
// and external schemes refused; host objects, the default context menu, the status bar, zoom and browser accelerator
// keys off, DevTools only in Debug. bridge-shim.js is injected before the page loads; messages from any other source
// than the editor page are ignored. The page is transparent so the panel's backdrop shows through.
using FlyPad.Core.Bridge;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace FlyPad.Editor;

/// <summary>One editor page and its <see cref="EditorBridge"/>. Create and use it on the UI thread.</summary>
internal sealed class EditorHost
{
    public const string HostName = "flypad.example";
    public const string PageUrl = "https://" + HostName + "/editor.html";

#if DEBUG
    private const bool IsDebug = true;
#else
    private const bool IsDebug = false;
#endif

    private readonly DispatcherQueue _dispatcher;

    public EditorHost()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        WebView = new WebView2 { DefaultBackgroundColor = Colors.Transparent };
        Bridge = new EditorBridge(Post, TimeSpan.FromSeconds(10), IsDebug);
    }

    /// <summary>The control the window places.</summary>
    public WebView2 WebView { get; }

    public EditorBridge Bridge { get; }

    /// <summary>The editor page finished loading (first load or a reload after a crash).</summary>
    public event Action? PageLoaded;

    /// <summary>The page's editors are gone (its process failed); a render process exit reloads the page.</summary>
    public event Action<CoreWebView2ProcessFailedKind>? PageReset;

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
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsReputationCheckingRequired = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsSwipeNavigationEnabled = false;

        core.NavigationStarting += (_, e) =>
        {
            if (!string.Equals(e.Uri, PageUrl, StringComparison.Ordinal))
                e.Cancel = true;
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
        core.WebMessageReceived += (_, e) =>
        {
            if (string.Equals(e.Source, PageUrl, StringComparison.Ordinal))
                Bridge.Receive(e.WebMessageAsJson);
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess)
                PageLoaded?.Invoke();
        };
        core.ProcessFailed += OnProcessFailed;
    }

    private void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
    {
        CoreWebView2ProcessFailedKind kind = e.ProcessFailedKind;
        if (kind is not (CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
            or CoreWebView2ProcessFailedKind.BrowserProcessExited))
            return;
        PageReset?.Invoke(kind);
        // A new render process takes the reload; a dead browser process needs a new environment (Phase 5).
        if (kind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            sender.Navigate(PageUrl);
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
