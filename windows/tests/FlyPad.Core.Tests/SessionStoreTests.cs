using FlyPad.Core.Bridge;

namespace FlyPad.Core.Tests;

public sealed class SessionStoreTests : IDisposable
{
    // A base folder that does not exist yet, so the store's own folder creation is exercised. One per test.
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");

    public void Dispose()
    {
        if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public void SessionAndScratchTextRoundTrip()
    {
        var scratch = new Document { Kind = DocumentKind.Scratch, Mode = EditorMode.Wysiwyg };
        var file = new Document { Kind = DocumentKind.File, Path = "/tmp/notes.md", Mode = EditorMode.Source };
        var code = new Document { Kind = DocumentKind.File, Path = "/tmp/main.swift" };
        var settings = new Document { Kind = DocumentKind.Settings };
        var session = new Session { Tabs = [scratch, file, code, settings], ActiveTab = code.Id };
        const string text = "# Ghi chú\r\nđã lưu ✓\n";

        var store = new SessionStore(_base);
        store.Save(session);
        store.WriteScratch(text, scratch.Id);

        var reopened = new SessionStore(_base);
        Assert.Equal(session, reopened.Load());
        Assert.Equal(text, reopened.ReadScratch(scratch.Id));
    }

    [Fact]
    public void CorruptSessionFallsBackToEmptyAndKeepsScratch()
    {
        var store = new SessionStore(_base);
        var id = Guid.NewGuid();
        store.WriteScratch("keep me", id);
        File.WriteAllText(store.SessionPath, """{"tabs": [ not json""");

        Assert.Equal(Session.Empty, store.Load());
        Assert.True(File.Exists(store.ScratchPath(id)));
        Assert.Equal("keep me", store.ReadScratch(id));
    }

    [Fact]
    public void SessionWithoutPinnedOrCustomTitleStillLoads()
    {
        var id = Guid.NewGuid();
        // Uppercase ids, as Swift's uuidString.
        var upperId = id.ToString().ToUpperInvariant();
        var store = new SessionStore(_base);
        Directory.CreateDirectory(_base);
        File.WriteAllText(store.SessionPath, $$"""
            {"activeTab": "{{upperId}}",
             "tabs": [{"id": "{{upperId}}", "kind": "scratch", "mode": "wysiwyg"},
                      {"id": "{{Guid.NewGuid().ToString().ToUpperInvariant()}}", "kind": "file", "path": "/tmp/a.md"}]}
            """);

        var session = store.Load();
        Assert.Equal(2, session.Tabs.Count);
        Assert.Equal(id, session.ActiveTab);
        Assert.All(session.Tabs, tab => Assert.True(!tab.Pinned && tab.CustomTitle is null));
        Assert.Equal("/tmp/a.md", session.Tabs[1].Path);
    }

    [Fact]
    public void PinnedAndCustomTitleRoundTrip()
    {
        var pinned = new Document { Kind = DocumentKind.Settings, Pinned = true };
        var named = new Document { Kind = DocumentKind.Scratch, Mode = EditorMode.Source, CustomTitle = "Groceries" };
        var plain = new Document { Kind = DocumentKind.File, Path = "/tmp/b.md" };
        var session = new Session { Tabs = [pinned, named, plain], ActiveTab = named.Id };

        var store = new SessionStore(_base);
        store.Save(session);
        Assert.Equal(session, store.Load());
        // The defaults are left out of the file.
        var text = File.ReadAllText(store.SessionPath);
        Assert.Equal(2, text.Split("pinned").Length);
        Assert.Equal(2, text.Split("customTitle").Length);
    }

    [Fact]
    public void DraftRoundTripAndDelete()
    {
        var store = new SessionStore(_base);
        var id = Guid.NewGuid();
        Assert.Null(store.ReadDraft(id));

        store.WriteDraft("chưa lưu ✓\n", id);
        Assert.Equal("chưa lưu ✓\n", new SessionStore(_base).ReadDraft(id));

        store.DeleteDraft(id);
        Assert.Null(store.ReadDraft(id));
    }
}
