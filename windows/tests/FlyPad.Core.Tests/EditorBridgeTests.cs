using System.Text.Json;
using FlyPad.Core.Bridge;

namespace FlyPad.Core.Tests;

// The host side of the bridge contract: requests are {type:"__call", id, name, args}, replies are matched by id.
public class EditorBridgeTests
{
    [Fact]
    public async Task CallResolvesWithTheReplyCarryingItsOwnId()
    {
        var posted = new List<string>();
        var bridge = new EditorBridge(posted.Add, TimeSpan.FromSeconds(5));

        var activate = bridge.ActivateAsync("a");
        var headings = bridge.HeadingsAsync("b");
        var open = bridge.OpenAsync("t", new EditorTabOptions("# Hi", EditorTabKind.Markdown, "Untitled.md", EditorMode.Wysiwyg, true, 1));

        Assert.Equal(3, posted.Count);
        var activateId = AssertRequest(posted[0], "activate", "a");
        var headingsId = AssertRequest(posted[1], "headings", "b");
        // The OpenOptions of editor/src/main.ts: lowercase kind and mode, no debug key on a non-debug bridge.
        var openId = AssertRequest(posted[2], "open", "t",
            """{"text":"# Hi","kind":"markdown","filename":"Untitled.md","mode":"wysiwyg","wrap":true,"rev":1}""");
        Assert.Equal(3, new[] { activateId, headingsId, openId }.Distinct().Count());

        bridge.Receive($$"""{"type":"__reply","id":{{headingsId}},"ok":true,"value":[{"level":2,"text":"Intro"}]}""");
        Assert.False(activate.IsCompleted);
        bridge.Receive($$"""{"type":"__reply","id":{{activateId}},"ok":true,"value":true}""");

        bridge.Receive($$"""{"type":"__reply","id":{{openId}},"ok":true}""");

        Assert.True(await activate);
        Assert.Equal([new EditorHeading(2, "Intro")], await headings);
        await open;
    }

    [Fact]
    public async Task FailedCallsFaultAndUnknownMessagesAreIgnored()
    {
        var posted = new List<string>();
        var bridge = new EditorBridge(posted.Add, TimeSpan.FromSeconds(5));
        var events = 0;
        var ready = new List<(string, int)>();
        var edits = new List<EditorEdit>();
        bridge.Ready += (tabId, ms) => { events++; ready.Add((tabId, ms)); };
        bridge.Changed += edit => { events++; edits.Add(edit); };
        bridge.Escape += () => events++;
        bridge.OpenLink += _ => events++;
        bridge.Copy += _ => events++;

        var rejected = bridge.ActivateAsync("a");
        var id = AssertRequest(posted[0], "activate", "a");
        bridge.Receive($$"""{"type":"__reply","id":{{id}},"ok":false,"error":"boom"}""");
        await Assert.ThrowsAsync<EditorBridgeException>(() => rejected);

        var unanswered = new EditorBridge(_ => { }, TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<TimeoutException>(() => unanswered.FocusAsync());

        bridge.Receive("""{"type":"somethingNew","tabId":"a"}""");
        bridge.Receive("{not json");
        Assert.Equal(0, events);

        bridge.Receive("""{"type":"ready","tabId":"a","ms":12}""");
        bridge.Receive("""{"type":"changed","tabId":"a","text":"x","rev":2}""");
        Assert.Equal([("a", 12)], ready);
        Assert.Equal([new EditorEdit("a", "x", 2)], edits);
        Assert.Equal(2, events);
    }

    [Fact]
    public void KeyRaisesOnlyTheForwardedShortcuts()
    {
        var bridge = new EditorBridge(_ => { }, TimeSpan.FromSeconds(5));
        var keys = new List<EditorKey>();
        bridge.Key += keys.Add;

        bridge.Receive("""{"type":"key","key":"tab","ctrl":true,"shift":false,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"z","ctrl":false,"shift":false,"alt":true}""");
        bridge.Receive("""{"type":"key","key":"s","ctrl":true,"shift":false,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"e","ctrl":true,"shift":true,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"o","ctrl":true,"shift":true,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"f","ctrl":true,"shift":true,"alt":false}""");
        // Not a forwarded shortcut, a disallowed modifier, a non-boolean modifier: page script is untrusted.
        bridge.Receive("""{"type":"key","key":"q","ctrl":true,"shift":false,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"t","ctrl":true,"shift":false,"alt":true}""");
        bridge.Receive("""{"type":"key","key":"w","ctrl":1,"shift":false,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"s","ctrl":true,"shift":true,"alt":false}""");
        // The sidebar and folder keys only with exactly Ctrl+Shift (Ctrl+E is the page's).
        bridge.Receive("""{"type":"key","key":"e","ctrl":true,"shift":false,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"o","ctrl":true,"shift":true,"alt":true}""");
        bridge.Receive("""{"type":"key","key":"e","ctrl":false,"shift":true,"alt":false}""");
        // Ctrl+F is the page's find; Ctrl+Shift+F (search) only with exactly Ctrl+Shift.
        bridge.Receive("""{"type":"key","key":"f","ctrl":true,"shift":false,"alt":false}""");
        bridge.Receive("""{"type":"key","key":"f","ctrl":true,"shift":true,"alt":true}""");

        Assert.Equal(
            [new EditorKey("tab", true, false, false), new EditorKey("z", false, false, true), new EditorKey("s", true, false, false),
             new EditorKey("e", true, true, false), new EditorKey("o", true, true, false), new EditorKey("f", true, true, false)],
            keys);
    }

    // payload: the raw JSON of the second argument, when the call has one.
    private static long AssertRequest(string json, string name, string arg, string? payload = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(["type", "id", "name", "args"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("__call", root.GetProperty("type").GetString());
        Assert.Equal(name, root.GetProperty("name").GetString());
        var args = root.GetProperty("args").EnumerateArray().ToList();
        Assert.Equal(arg, args[0].GetString());
        Assert.Equal(payload is null ? [] : [payload], args.Skip(1).Select(a => a.GetRawText()));
        return root.GetProperty("id").GetInt64();
    }
}
