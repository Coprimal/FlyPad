using System.Text.Json;
using FlyPad.Core.Bridge;
using FlyPad.Linux.Core.Bridge;

namespace FlyPad.Linux.Tests.Bridge;

// The Linux transport contract: EditorBridge's requests go through WebKitCall to the page (here a fake page that parses the
// fixed body's argument as the real body does), and its replies come back through Receive.
public class WebKitCallTests
{
    private const string Tricky = "line one\n\"quoted\" \\ back\\slash\r\n\ttab, \u00e9, \u2028, \U0001F600 </script>";

    /// <summary>A bridge whose transport is WebKitCall and whose "page" records the argument and answers with <paramref name="result"/>.</summary>
    private static (EditorBridge Bridge, List<PreparedCall> Sent) Bridge(string result, bool debug = false)
    {
        var sent = new List<PreparedCall>();
        EditorBridge? bridge = null;
        bridge = new EditorBridge(json =>
        {
            var call = WebKitCall.Prepare(json, debug, out var refusal);
            if (call is null)
            {
                if (refusal is not null) bridge!.Receive(refusal);
                return;
            }
            sent.Add(call);
            bridge!.Receive(WebKitCall.ReplyOk(call.Id, result));
        }, TimeSpan.FromSeconds(5), debug);
        return (bridge, sent);
    }

    [Fact]
    public async Task AllowedCallRoundTripsItsJsonArgumentUnchanged()
    {
        var (bridge, sent) = Bridge("null");

        await bridge.OpenAsync("tab", new EditorTabOptions(Tricky, EditorTabKind.Markdown, "a \"b\".md", EditorMode.Source, true, 7));

        var call = Assert.Single(sent);
        Assert.Equal("open", call.Name);
        // What the page's fixed body does with the argument: JSON.parse, then window.flypad[name](...args).
        using var argument = JsonDocument.Parse(call.Argument);
        Assert.Equal("open", argument.RootElement.GetProperty("name").GetString());
        var args = argument.RootElement.GetProperty("args");
        Assert.Equal("tab", args[0].GetString());
        var options = args[1];
        Assert.Equal(Tricky, options.GetProperty("text").GetString());
        Assert.Equal("a \"b\".md", options.GetProperty("filename").GetString());
        Assert.Equal("source", options.GetProperty("mode").GetString());
        Assert.Equal(7, options.GetProperty("rev").GetInt32());
    }

    [Fact]
    public async Task ReplaceCarriesTextAndRevAndItsResultResolves()
    {
        var (bridge, sent) = Bridge("true");

        Assert.True(await bridge.ReplaceAsync("tab", Tricky, 3));

        using var argument = JsonDocument.Parse(Assert.Single(sent).Argument);
        var args = argument.RootElement.GetProperty("args");
        Assert.Equal(Tricky, args[1].GetString());
        Assert.Equal(3, args[2].GetInt32());
    }

    [Fact]
    public async Task FlushResultComesBackAsEdits()
    {
        var (bridge, _) = Bridge($$"""[{"tabId":"a","text":{{JsonSerializer.Serialize(Tricky)}},"rev":4}]""");

        var edits = await bridge.FlushAsync();

        Assert.Equal([new EditorEdit("a", Tricky, 4)], edits);
    }

    [Fact]
    public async Task ScrollPositionsGoBackToTheNextPageUnchanged()
    {
        const string positions = """{"3F2504E0-4F89-41D3-9A0C-0305E82C3301":335.92,"b":9006}""";
        var (bridge, sent) = Bridge(positions);

        await bridge.RestoreScrollAsync(await bridge.ScrollPositionsAsync());

        using var argument = JsonDocument.Parse(sent[1].Argument);
        Assert.Equal("restoreScroll", sent[1].Name);
        Assert.Equal(positions, argument.RootElement.GetProperty("args")[0].GetRawText());
    }

    [Fact]
    public async Task PageErrorFaultsTheCall()
    {
        EditorBridge? bridge = null;
        bridge = new EditorBridge(json =>
        {
            var call = WebKitCall.Prepare(json, false, out _)!;
            // Raised by the body when the function is missing.
            bridge!.Receive(WebKitCall.ReplyError(call.Id, "window.flypad.focus is not available"));
        }, TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<EditorBridgeException>(() => bridge.FocusAsync());
    }

    [Theory]
    [InlineData("eval")]
    [InlineData("constructor")]
    [InlineData("OPEN")]
    [InlineData("")]
    [InlineData("debugInsert")]
    public void UnknownNameIsRefusedBeforeAnythingReachesThePage(string name)
    {
        var request = JsonSerializer.Serialize(new { type = "__call", id = 9, name, args = new object[] { "x" } });

        var call = WebKitCall.Prepare(request, debug: false, out var refusal);

        Assert.Null(call);
        using var reply = JsonDocument.Parse(refusal!);
        Assert.Equal(9, reply.RootElement.GetProperty("id").GetInt64());
        Assert.False(reply.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task DebugInsertOnANonDebugBridgeNeverLeavesTheHost()
    {
        var (bridge, sent) = Bridge("null");

        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.DebugInsertAsync("a", "x"));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task DebugInsertIsAllowedOnlyForDebug()
    {
        var (bridge, sent) = Bridge("true", debug: true);

        Assert.True(await bridge.DebugInsertAsync("a", Tricky));

        Assert.Equal("debugInsert", Assert.Single(sent).Name);
        Assert.False(WebKitCall.IsAllowed("debugInsert", debug: false));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("activate")]
    [InlineData("replace")]
    [InlineData("setMode")]
    [InlineData("setWrap")]
    [InlineData("setTheme")]
    [InlineData("flush")]
    [InlineData("close")]
    [InlineData("focus")]
    [InlineData("headings")]
    [InlineData("scrollToHeading")]
    [InlineData("revealMatch")]
    [InlineData("scrollPositions")]
    [InlineData("restoreScroll")]
    public void EveryDocumentedFunctionIsAllowed(string name) => Assert.True(WebKitCall.IsAllowed(name, debug: false));

    [Fact]
    public void RequestWithoutAnIdHasNobodyToAnswer()
    {
        Assert.Null(WebKitCall.Prepare("""{"type":"__call","name":"focus","args":[]}""", false, out var refusal));
        Assert.Null(refusal);
        Assert.Null(WebKitCall.Prepare("not json", false, out refusal));
        Assert.Null(refusal);
    }

    [Theory]
    [InlineData("""{"type":"ready","tabId":"a","ms":5}""", true)]
    [InlineData("""{"type":"changed","tabId":"a","text":"x","rev":2}""", true)]
    [InlineData("""{"type":"escape"}""", true)]
    [InlineData("""{"type":"openLink","url":"https://example.com"}""", true)]
    [InlineData("""{"type":"copy","text":"x"}""", true)]
    [InlineData("""{"type":"find","open":true}""", true)]
    [InlineData("""{"type":"__reply","id":1,"ok":true}""", false)]
    [InlineData("""{"type":"key","key":"t","ctrl":true,"shift":false,"alt":false}""", false)]
    [InlineData("""{"type":"code"}""", false)]
    [InlineData("""{"type":3}""", false)]
    [InlineData("""[1]""", false)]
    [InlineData("nope", false)]
    public void OnlyTheSixPageMessagesAreTaken(string json, bool taken) =>
        Assert.Equal(taken ? json : null, WebKitCall.FilterInbound(json));

    [Fact]
    public void InboundMessagesDecodeThroughTheCoreBridge()
    {
        var bridge = new EditorBridge(_ => { }, TimeSpan.FromSeconds(1));
        var seen = new List<string>();
        bridge.Ready += (tab, ms) => seen.Add($"ready {tab} {ms}");
        bridge.Changed += edit => seen.Add($"changed {edit.TabId} {edit.Rev} {edit.Text}");
        bridge.OpenLink += url => seen.Add($"link {url}");
        bridge.Copy += text => seen.Add($"copy {text}");
        bridge.Escape += () => seen.Add("escape");
        bridge.FindChanged += open => seen.Add($"find {open}");

        foreach (var json in new[]
        {
            """{"type":"ready","tabId":"a","ms":5}""",
            """{"type":"changed","tabId":"a","text":"hi","rev":2}""",
            """{"type":"openLink","url":"https://example.com"}""",
            """{"type":"copy","text":"code"}""",
            """{"type":"escape"}""",
            """{"type":"find","open":true}""",
        })
            bridge.Receive(WebKitCall.FilterInbound(json));

        Assert.Equal(["ready a 5", "changed a 2 hi", "link https://example.com", "copy code", "escape", "find True"], seen);
    }

    [Fact]
    public void ForgedReplyFromThePageDoesNotAnswerACall()
    {
        var bridge = new EditorBridge(_ => { }, TimeSpan.FromMilliseconds(200));
        var pending = bridge.FocusAsync();

        bridge.Receive(WebKitCall.FilterInbound("""{"type":"__reply","id":1,"ok":true}"""));

        Assert.False(pending.IsCompleted);
    }
}
