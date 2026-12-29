// The Linux transport of the editor bridge (Core's EditorBridge has none): native -> page goes through WebKit's async
// JavaScript call with one fixed function body and one JSON string argument, so no host string is ever evaluated as
// script. This class holds the parts that need no GTK: the allow-list, the argument, the replies, the inbound filter.
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FlyPad.Linux.Core.Bridge;

/// <summary>A call the host may send: the bridge's request id, the page function, and the JSON for the fixed body.</summary>
public sealed record PreparedCall(long Id, string Name, string Argument);

public static class WebKitCall
{
    /// <summary>
    /// The one function body ever sent. It runs in the page with <c>call</c> bound to <see cref="PreparedCall.Argument"/>:
    /// the text of the argument is data (parsed, never evaluated). The result is a JSON string.
    /// </summary>
    public const string Body = """
        const c = JSON.parse(call);
        const f = window.flypad && window.flypad[c.name];
        if (typeof f !== 'function') throw new Error('window.flypad.' + c.name + ' is not available');
        const r = await f.apply(window.flypad, c.args);
        return JSON.stringify(r === undefined ? null : r);
        """;

    /// <summary>The name of the argument that carries the JSON in the call's arguments dictionary.</summary>
    public const string ArgumentName = "call";

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "open", "activate", "replace", "setMode", "setWrap", "setTheme", "flush", "close", "focus", "headings", "scrollToHeading",
        "revealMatch", "scrollPositions", "restoreScroll",
    };

    // The page messages the host takes. "__reply" is not one: replies are made here, never read from the page, so the
    // page cannot answer a call it did not get. "key" is not one either: this host injects no shortcut shim.
    private static readonly HashSet<string> InboundTypes = new(StringComparer.Ordinal)
    {
        "ready", "changed", "escape", "openLink", "copy", "find",
    };

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.Default };

    /// <summary>Whether the page function may be called. <c>debugInsert</c> only when <paramref name="debug"/> is set.</summary>
    public static bool IsAllowed(string name, bool debug) =>
        Allowed.Contains(name) || (debug && string.Equals(name, "debugInsert", StringComparison.Ordinal));

    /// <summary>
    /// Reads a request <c>{type:"__call", id, name, args}</c> as EditorBridge posts it. Null with a ready-made error reply in
    /// <paramref name="refusal"/> when it is malformed or names a function that is not allowed: then nothing goes to the page.
    /// A request without a readable id has nobody to answer: null with a null refusal.
    /// </summary>
    public static PreparedCall? Prepare(string requestJson, bool debug, out string? refusal)
    {
        refusal = null;
        try
        {
            using var document = JsonDocument.Parse(requestJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id)) return null;
            var name = root.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString() : null;
            if (name is null || !IsAllowed(name, debug))
            {
                refusal = ReplyError(id, $"unknown call {Safe(name)}");
                return null;
            }
            if (!root.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array)
            {
                refusal = ReplyError(id, "args must be an array");
                return null;
            }
            return new PreparedCall(id, name, Argument(name, args));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // A name with an unpaired surrogate escape.
            return null;
        }
    }

    /// <summary>A successful reply for EditorBridge's Receive. A <c>null</c> result carries no value, as a page's undefined.</summary>
    public static string ReplyOk(long id, string resultJson)
    {
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteString("type", "__reply");
                writer.WriteNumber("id", id);
                writer.WriteBoolean("ok", true);
                if (document.RootElement.ValueKind != JsonValueKind.Null)
                {
                    writer.WritePropertyName("value");
                    document.RootElement.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return ReplyError(id, "the page's result is not JSON");
        }
    }

    public static string ReplyError(long id, string message)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "__reply");
            writer.WriteNumber("id", id);
            writer.WriteBoolean("ok", false);
            writer.WriteString("error", message);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// The page's message (untrusted) when it is one the host takes: <c>ready</c>, <c>changed</c>, <c>escape</c>,
    /// <c>openLink</c> or <c>copy</c>; else null. EditorBridge decodes the fields.
    /// </summary>
    public static string? FilterInbound(string? json)
    {
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() is { } text && InboundTypes.Contains(text)
                ? json : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string Argument(string name, JsonElement args)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WritePropertyName("args");
            args.WriteTo(writer);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    // The name is page-controlled only in theory (the host builds it), but never echo more than a short token.
    private static string Safe(string? name) =>
        name is { Length: > 0 and <= 32 } && name.All(char.IsAsciiLetterOrDigit) ? name : "?";
}
