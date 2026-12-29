// The native side of the editor bridge, `window.flypad` (see the comment at the top of editor/src/main.ts), without the
// transport: the App sends with CoreWebView2.PostWebMessageAsJson and feeds WebMessageReceived's WebMessageAsJson to
// Receive. WebView2's ExecuteScriptAsync does not await promises, so calls are request/reply messages handled by
// bridge-shim.js in the page.
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlyPad.Core.Bridge;

public enum EditorTabKind { Markdown, Code }

public enum EditorMode { Wysiwyg, Source }

public enum EditorTheme { Light, Dark }

/// <summary>What <c>open</c> loads a tab with. The host owns the text; the page keeps it only while the tab's editor is live.</summary>
public sealed record EditorTabOptions(string Text, EditorTabKind Kind, string Filename, EditorMode Mode, bool Wrap, int Rev);

/// <summary>A tab's text after a user edit (<c>changed</c>, or a <c>flush</c> result).</summary>
public sealed record EditorEdit(string TabId, string Text, int Rev);

/// <summary>One Markdown heading of a tab, for the table of contents.</summary>
public sealed record EditorHeading(int Level, string Text);

/// <summary>
/// A host shortcut the page took before the editor (the host does not see keys while WebView2 has the focus):
/// <c>t</c>, <c>w</c>, <c>s</c>, <c>tab</c>, <c>1</c>-<c>9</c>, <c>z</c>, <c>e</c>, <c>o</c> or <c>f</c> with its modifiers.
/// </summary>
public sealed record EditorKey(string Key, bool Ctrl, bool Shift, bool Alt);

/// <summary>The page answered a call with an error.</summary>
public sealed class EditorBridgeException(string name, string error) : Exception($"flypad.{name} failed: {error}");

/// <summary>
/// Calls <c>window.flypad</c> and decodes the page's messages. Call the methods on the thread that may post to the web
/// view (the UI thread); <see cref="Receive"/> may run there too: replies resume their callers asynchronously.
/// </summary>
public sealed class EditorBridge(Action<string> postJson, TimeSpan timeout, bool debug = false)
{
    public const string ShimResourceName = "FlyPad.Core.Bridge.bridge-shim.js";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly ConcurrentDictionary<long, (string Name, TaskCompletionSource<JsonElement> Reply)> _pending = new();
    private long _lastId;

    /// <summary>An editor finished opening: tab id and milliseconds from the open call (-1 when unknown).</summary>
    public event Action<string, int>? Ready;

    /// <summary>The text after a user edit (debounced), or before the page evicted the tab's editor.</summary>
    public event Action<EditorEdit>? Changed;

    /// <summary>Esc that no editor menu, picker or tooltip used.</summary>
    public event Action? Escape;

    /// <summary>The raw href of a clicked link ("" when it had none); check it with the link policy before opening.</summary>
    public event Action<string>? OpenLink;

    /// <summary>A code block's copy button was clicked: the text for the clipboard.</summary>
    public event Action<string>? Copy;

    /// <summary>Ctrl+T, Ctrl+Shift+T, Ctrl+W, Ctrl+S, Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+1-9, Alt+Z, Ctrl+Shift+E, Ctrl+Shift+O or
    /// Ctrl+Shift+F, pressed in the page.</summary>
    public event Action<EditorKey>? Key;

    /// <summary>The page's find widget opened (true) or closed (false); while it is open, Esc is the page's.</summary>
    public event Action<bool>? FindChanged;

    /// <summary>The page script that bridge-shim.js provides, to inject at document creation.</summary>
    public static string ReadShimScript()
    {
        using var stream = typeof(EditorBridge).Assembly.GetManifestResourceStream(ShimResourceName)
            ?? throw new InvalidOperationException($"missing resource {ShimResourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Opens a tab's editor with the host's text and shows it.</summary>
    public Task OpenAsync(string tabId, EditorTabOptions options) =>
        CallAsync("open", tabId, new OpenPayload(options.Text, options.Kind, options.Filename, options.Mode, options.Wrap,
            options.Rev, debug ? true : null));

    /// <summary>Shows a live tab. False when the tab has no live editor: then open it.</summary>
    public Task<bool> ActivateAsync(string tabId) => CallAsync<bool>("activate", tabId);

    /// <summary>Puts an external text in (no edit, not in the undo history) and sets the tab's rev.</summary>
    public Task<bool> ReplaceAsync(string tabId, string text, int rev) => CallAsync<bool>("replace", tabId, text, rev);

    public Task<bool> SetModeAsync(string tabId, EditorMode mode) => CallAsync<bool>("setMode", tabId, mode);

    public Task SetWrapAsync(bool on) => CallAsync("setWrap", on);

    public Task SetThemeAsync(EditorTheme theme) => CallAsync("setTheme", theme);

    /// <summary>The unsent edits of one tab, or of every live tab when <paramref name="tabId"/> is null; they count as sent.</summary>
    public Task<List<EditorEdit>> FlushAsync(string? tabId = null) =>
        tabId is null ? CallAsync<List<EditorEdit>>("flush") : CallAsync<List<EditorEdit>>("flush", tabId);

    /// <summary>Destroys a tab's editor and drops its unsent edit (flush first).</summary>
    public Task CloseAsync(string tabId) => CallAsync("close", tabId);

    /// <summary>Every tab's scroll position, for <see cref="RestoreScrollAsync"/> in the next page.</summary>
    public Task<Dictionary<string, double>> ScrollPositionsAsync() => CallAsync<Dictionary<string, double>>("scrollPositions");

    /// <summary>On a new page, before the first open: tabs open at these positions.</summary>
    public Task RestoreScrollAsync(Dictionary<string, double> positions) => CallAsync("restoreScroll", positions);

    public Task FocusAsync() => CallAsync("focus");

    /// <summary>The tab's Markdown headings in order; empty for code tabs.</summary>
    public Task<List<EditorHeading>> HeadingsAsync(string tabId) => CallAsync<List<EditorHeading>>("headings", tabId);

    public Task<bool> ScrollToHeadingAsync(string tabId, int index) => CallAsync<bool>("scrollToHeading", tabId, index);

    /// <summary>
    /// Selects a search match (1-based line, UTF-16 columns in it) and scrolls it into view; <paramref name="focus"/> false
    /// never focuses the editor. False when the tab has no live editor, or (Markdown WYSIWYG) the matched text is not found.
    /// </summary>
    public Task<bool> RevealMatchAsync(string tabId, int line, int from, int to, bool focus) =>
        CallAsync<bool>("revealMatch", tabId, line, from, to, focus);

    /// <summary>Types text into the tab's editor as a user edit. Debug bridges only; exists once an open passed debug.</summary>
    public Task<bool> DebugInsertAsync(string tabId, string text) =>
        debug ? CallAsync<bool>("debugInsert", tabId, text) : throw new InvalidOperationException("debugInsert needs a debug bridge");

    /// <summary>Handles one message from the page. Malformed JSON, unknown types and bad fields are ignored.</summary>
    public void Receive(string? json)
    {
        if (json is null) return;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }
        if (root.ValueKind != JsonValueKind.Object || StringOf(root, "type") is not { } type) return;
        switch (type)
        {
            case "__reply":
                Resolve(root);
                break;
            case "ready":
                if (StringOf(root, "tabId") is { } readyTab) Ready?.Invoke(readyTab, IntOf(root, "ms") ?? -1);
                break;
            case "changed":
                if (StringOf(root, "tabId") is { } tabId && StringOf(root, "text") is { } text && IntOf(root, "rev") is { } rev)
                    Changed?.Invoke(new EditorEdit(tabId, text, rev));
                break;
            case "escape":
                Escape?.Invoke();
                break;
            case "openLink":
                OpenLink?.Invoke(StringOf(root, "url") ?? "");
                break;
            case "copy":
                if (StringOf(root, "text") is { } copied) Copy?.Invoke(copied);
                break;
            case "key":
                if (KeyOf(root) is { } key) Key?.Invoke(key);
                break;
            case "find":
                if (BoolOf(root, "open") is { } open) FindChanged?.Invoke(open);
                break;
        }
    }

    private void Resolve(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
            || !idElement.TryGetInt64(out var id) || !_pending.TryRemove(id, out var call)) return;
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            // Calls that return nothing get no `value` key: undefined is dropped on the way.
            call.Reply.TrySetResult(root.TryGetProperty("value", out var value) ? value : default);
        else
            call.Reply.TrySetException(new EditorBridgeException(call.Name, StringOf(root, "error") ?? "unknown error"));
    }

    private async Task<T> CallAsync<T>(string name, params object?[] args)
    {
        var value = await CallAsync(name, args).ConfigureAwait(false);
        return value.Deserialize<T>(Json) ?? throw new EditorBridgeException(name, "null result");
    }

    private async Task<JsonElement> CallAsync(string name, params object?[] args)
    {
        var id = Interlocked.Increment(ref _lastId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Registered before posting: a transport may deliver the reply before postJson returns.
        _pending[id] = (name, reply);
        try
        {
            postJson(JsonSerializer.Serialize(new CallRequest("__call", id, name, args), Json));
            return await reply.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"flypad.{name} got no reply within {timeout.TotalMilliseconds} ms");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private static string? StringOf(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String) return null;
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            // An unpaired UTF-16 surrogate escape (JSON.stringify writes "\ud83d" for one): not a valid string.
            return null;
        }
    }

    // The shortcuts bridge-shim.js forwards, with their exact modifier sets; anything else is dropped.
    private static EditorKey? KeyOf(JsonElement root)
    {
        if (StringOf(root, "key") is not { } key || BoolOf(root, "ctrl") is not { } ctrl
            || BoolOf(root, "shift") is not { } shift || BoolOf(root, "alt") is not { } alt) return null;
        bool allowed = key switch
        {
            "t" or "tab" => ctrl && !alt,
            "w" or "s" or "1" or "2" or "3" or "4" or "5" or "6" or "7" or "8" or "9" => ctrl && !shift && !alt,
            "z" => alt && !ctrl && !shift,
            "e" or "o" or "f" => ctrl && shift && !alt,
            _ => false,
        };
        return allowed ? new EditorKey(key, ctrl, shift, alt) : null;
    }

    private static bool? BoolOf(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static int? IntOf(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : null;

    private sealed record CallRequest(string Type, long Id, string Name, object?[] Args);

    // Debug installs window.flypad.debugInsert (Debug builds only); omitted when null.
    private sealed record OpenPayload(string Text, EditorTabKind Kind, string Filename, EditorMode Mode, bool Wrap, int Rev,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Debug);
}
