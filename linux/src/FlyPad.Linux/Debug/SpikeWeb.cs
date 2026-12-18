#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FlyPad.Linux.Spikes;

/// <summary>
/// Spike S1/S5: one WebKit.WebView with an ephemeral network session, the "flypad" script message handler, a
/// decide-policy that allows only editor.html, and native → JS calls through WebKit's async JavaScript call with a
/// fixed function body and one JSON string argument. GirCore 0.8.1 binds the finish half of that call but not the
/// start half, so the start is a P/Invoke (Risk 4's sanctioned fix).
/// </summary>
internal sealed class WebHost
{
    private const string Webkit = "libwebkitgtk-6.0.so.4";
    private const string Jsc = "libjavascriptcoregtk-6.0.so.1";
    private const string GLibName = "libglib-2.0.so.0";
    private const string GObjectName = "libgobject-2.0.so.0";

    private static readonly HashSet<string> Allowed =
        ["open", "activate", "replace", "setMode", "setWrap", "setTheme", "flush", "close", "focus", "headings", "scrollToHeading", "debugInsert"];

    // The one function body ever sent: the argument is data, never script text.
    private const string Body = """
        const c = JSON.parse(call);
        const f = window.flypad && window.flypad[c.name];
        if (typeof f !== 'function') throw new Error('window.flypad.' + c.name + ' is not available');
        const r = await f.apply(window.flypad, c.args);
        return JSON.stringify(r === undefined ? null : r);
        """;

    private const string PageHooks = """
        window.__flypadCtrlOpensLinks = true;
        document.addEventListener('securitypolicyviolation', (e) => window.webkit.messageHandlers.flypad.postMessage({ type: '__csp', directive: e.violatedDirective, blocked: e.blockedURI }));
        window.addEventListener('error', (e) => window.webkit.messageHandlers.flypad.postMessage({ type: '__error', message: String(e.message) }));
        """;

    private WebKit.NetworkSession? _session;
    private WebKit.UserContentManager? _content;
    private long _createdMs;
    private readonly Dictionary<string, long> _openStarted = [];
    private bool _firstReadyLogged;

    public WebKit.WebView? View { get; private set; }

    private static string EditorUri => new Uri(Path.Combine(AppContext.BaseDirectory, "EditorWeb", "editor.html")).AbsoluteUri;

    public void Create()
    {
        WebKit.Module.Initialize();
        _createdMs = Log.Ms;
        _session = WebKit.NetworkSession.NewEphemeral();
        _content = WebKit.UserContentManager.New();
        _content.RegisterScriptMessageHandler("flypad", null);
        _content.OnScriptMessageReceived += (_, args) => OnMessage(args.Value.ToJson(0));
        _content.AddScript(WebKit.UserScript.New(PageHooks, WebKit.UserContentInjectedFrames.TopFrame, WebKit.UserScriptInjectionTime.Start, null, null));
        View = WebKit.WebView.NewWithProperties(
        [
            new GObject.ConstructArgument("network-session", new GObject.Value(_session)),
            new GObject.ConstructArgument("user-content-manager", new GObject.Value(_content)),
        ]);
        View.SetVexpand(true);
        View.SetHexpand(true);
        var settings = View.GetSettings();
        settings.EnableWriteConsoleMessagesToStdout = true;
        View.OnDecidePolicy += (_, args) => OnDecidePolicy(args.Decision, args.DecisionType);
        View.OnLoadChanged += (_, args) => Log.Line($"web load-changed event={args.LoadEvent} t={Log.Ms} since_create_ms={Log.Ms - _createdMs}");
        View.OnLoadFailed += (_, args) =>
        {
            Log.Line($"web load-failed uri={args.FailingUri}");
            return false;
        };
        Log.Line($"web created ephemeral={_session.GetIsEphemeral()} uri={EditorUri} t={Log.Ms}");
        View.LoadUri(EditorUri);
    }

    private static bool OnDecidePolicy(WebKit.PolicyDecision decision, WebKit.PolicyDecisionType type)
    {
        switch (type)
        {
            case WebKit.PolicyDecisionType.NavigationAction:
            {
                var uri = decision is WebKit.NavigationPolicyDecision nav ? nav.NavigationAction.GetRequest().GetUri() : null;
                if (uri == EditorUri)
                {
                    decision.Use();
                    Log.Line("web policy navigation allowed (editor.html)");
                }
                else
                {
                    decision.Ignore();
                    Log.Line($"web policy navigation refused uri={uri}");
                }
                return true;
            }
            case WebKit.PolicyDecisionType.NewWindowAction:
                decision.Ignore();
                Log.Line("web policy new window refused");
                return true;
            default:
                decision.Use();
                return true;
        }
    }

    private void OnMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        switch (type)
        {
            case "ready":
            {
                var tab = root.GetProperty("tabId").GetString();
                var started = tab is not null && _openStarted.TryGetValue(tab, out var s) ? Log.Ms - s : -1;
                var pageMs = root.TryGetProperty("ms", out var ms) ? ms.GetDouble() : -1;
                Log.Line($"bridge ready tab={tab} page_ms={pageMs:0} since_open_call_ms={started} since_create_ms={Log.Ms - _createdMs}{(_firstReadyLogged ? "" : " first=true")}");
                _firstReadyLogged = true;
                break;
            }
            case "changed":
            {
                var text = root.GetProperty("text").GetString() ?? "";
                var last = text.TrimEnd().EnumerateRunes().LastOrDefault();
                Log.Line($"bridge changed rev={root.GetProperty("rev").GetInt32()} tab={root.GetProperty("tabId").GetString()} bytes={Encoding.UTF8.GetByteCount(text)} last=U+{last.Value:X4}");
                break;
            }
            case "__csp":
                Log.Line($"web csp violation directive={root.GetProperty("directive").GetString()} blocked={root.GetProperty("blocked").GetString()}");
                break;
            case "__error":
                Log.Line($"web page error {root.GetProperty("message").GetString()}");
                break;
            default:
                Log.Line($"bridge message type={type}");
                break;
        }
    }

    // --- native → JS ---------------------------------------------------------------------------------------------

    public unsafe Task<string> CallAsync(string name, params object?[] args)
    {
        if (!Allowed.Contains(name)) throw new ArgumentException($"{name} is not an allowed call");
        if (View is null) throw new InvalidOperationException("no WebView");
        var json = JsonSerializer.Serialize(new { name, args });
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = GCHandle.Alloc(completion);
        // arguments: a{sv} { "call": <json string> }
        var key = g_variant_new_string("call");
        var value = g_variant_new_variant(g_variant_new_string(json));
        var entry = g_variant_new_dict_entry(key, value);
        var entryType = g_variant_type_new("{sv}");
        var array = g_variant_new_array(entryType, &entry, 1);
        webkit_web_view_call_async_javascript_function(View.Handle.DangerousGetHandle(), Body, -1, array, null, null, 0,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&Done, GCHandle.ToIntPtr(handle));
        return completion.Task;
    }

    [UnmanagedCallersOnly]
    private static unsafe void Done(nint source, nint result, nint userData)
    {
        var handle = GCHandle.FromIntPtr(userData);
        var completion = (TaskCompletionSource<string>)handle.Target!;
        handle.Free();
        nint error = 0;
        var value = webkit_web_view_call_async_javascript_function_finish(source, result, &error);
        if (value == 0)
        {
            var message = error == 0 ? "unknown error" : Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? "unknown error";
            if (error != 0) g_error_free(error);
            completion.TrySetException(new InvalidOperationException(message));
            return;
        }
        var text = Marshal.PtrToStringUTF8(jsc_value_to_string(value)) ?? "";
        g_object_unref(value);
        completion.TrySetResult(text);
    }

    public async Task OpenAsync(string tab, string? text)
    {
        _openStarted[tab] = Log.Ms;
        try
        {
            await CallAsync("open", tab, new { text = text ?? $"# Spike {tab}\n\nhello\n", kind = "markdown", filename = tab + ".md", mode = "wysiwyg", wrap = true, rev = 0, debug = true });
            Log.Line($"ed open returned tab={tab} since_open_call_ms={Log.Ms - _openStarted[tab]}");
        }
        catch (Exception e)
        {
            Log.Line($"ed open failed tab={tab}: {e.Message}");
        }
    }

    public async Task FlushAsync()
    {
        try
        {
            var json = await CallAsync("flush");
            using var doc = JsonDocument.Parse(json);
            var bytes = doc.RootElement.EnumerateArray().Sum(e => Encoding.UTF8.GetByteCount(e.GetProperty("text").GetString() ?? ""));
            Log.Line($"flush ok bytes={bytes} edits={doc.RootElement.GetArrayLength()}");
        }
        catch (Exception e)
        {
            Log.Line($"flush failed: {e.Message}");
        }
    }

    public async Task InsertAsync(string tab, string text)
    {
        try
        {
            var result = await CallAsync("debugInsert", tab, text);
            Log.Line($"ed insert tab={tab} result={result}");
        }
        catch (Exception e)
        {
            Log.Line($"ed insert failed: {e.Message}");
        }
    }

    public async Task FocusAsync()
    {
        View?.GrabFocus();
        try
        {
            await CallAsync("focus");
            Log.Line("ed focus ok");
        }
        catch (Exception e)
        {
            Log.Line($"ed focus failed: {e.Message}");
        }
    }

    public async Task CloseTabAsync(string tab)
    {
        try
        {
            await CallAsync("close", tab);
            Log.Line($"ed close ok tab={tab}");
        }
        catch (Exception e)
        {
            Log.Line($"ed close failed: {e.Message}");
        }
    }

    /// <summary>Drops every reference to the view, its network session and its content manager. The caller unparents the view first.</summary>
    public void Destroy()
    {
        _content?.UnregisterScriptMessageHandler("flypad", null);
        _content?.RemoveAllScripts();
        View?.Dispose();
        _content?.Dispose();
        _session?.Dispose();
        View = null;
        _content = null;
        _session = null;
    }

    [DllImport(Webkit)]
    private static extern void webkit_web_view_call_async_javascript_function(nint view, [MarshalAs(UnmanagedType.LPUTF8Str)] string body, nint length,
        nint arguments, [MarshalAs(UnmanagedType.LPUTF8Str)] string? world, [MarshalAs(UnmanagedType.LPUTF8Str)] string? sourceUri, nint cancellable,
        nint callback, nint userData);

    [DllImport(Webkit)]
    private static extern unsafe nint webkit_web_view_call_async_javascript_function_finish(nint view, nint result, nint* error);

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
    private static extern unsafe nint g_variant_new_array(nint childType, nint* children, nuint count);

    [DllImport(GLibName)]
    private static extern void g_error_free(nint error);

    [DllImport(GObjectName)]
    private static extern void g_object_unref(nint obj);
}
#endif
