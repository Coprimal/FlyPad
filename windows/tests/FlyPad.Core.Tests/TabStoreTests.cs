using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;

namespace FlyPad.Core.Tests;

public sealed class TabStoreTests : IDisposable
{
    // A data folder that does not exist yet. One per test.
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");
    // The user's files, in a sibling folder: _base stays a data folder that does not exist yet.
    private readonly string _files = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}-files");
    private readonly UiThread _ui = new();

    public void Dispose()
    {
        _ui.Dispose();
        if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true);
        if (Directory.Exists(_files)) Directory.Delete(_files, recursive: true);
    }

    [Fact]
    public Task EditedUntitledTabsComeBackWithTextOrderAndPin() => _ui.Run(async () =>
    {
        Guid first, second;
        using (var store = NewStore())
        {
            // A new store starts with one fresh untitled tab.
            first = Assert.Single(store.Tabs).Id;
            second = store.NewTab();
            store.Apply(new EditorEdit(first.ToString(), "first note", 1));
            store.Apply(new EditorEdit(second.ToString(), "second note", 1));
            store.SetPinned(second, true);
            await store.SettledAsync();
            store.SaveNow();
        }

        using var reopened = NewStore();
        Assert.Equal(new[] { second, first }, reopened.Tabs.Select(tab => tab.Id));
        Assert.Equal(new[] { true, false }, reopened.Tabs.Select(tab => tab.Pinned));
        Assert.Equal("second note", await reopened.TextAsync(second));
        Assert.Equal("first note", await reopened.TextAsync(first));
    });

    [Fact]
    public Task APreviewTakesTheSlotOfThePreviewItReplaces() => _ui.Run(async () =>
    {
        using var store = NewStore();
        var untitled = Assert.Single(store.Tabs).Id;
        var a = store.Open(NewFile("a.md"));
        var old = store.InsertPreview(NewFile("b.md"), inPlaceOf: null);
        var c = store.Open(NewFile("c.md"));

        // As the app does: the slot, then the new preview in its place while the old one is flushed and closed.
        var slot = TabOrder.PreviewSlot(store.Tabs, store.Unsaved, store.PreviewsBeingReplaced);
        Assert.Equal(2, slot);
        store.PreviewsBeingReplaced.Add(store.Tabs[2].Id);
        Assert.Null(TabOrder.PreviewSlot(store.Tabs, store.Unsaved, store.PreviewsBeingReplaced));
        var replacement = store.InsertPreview(NewFile("d.md"), inPlaceOf: store.Tabs[2].Id);

        Assert.Equal([untitled, a, replacement, old, c], store.Tabs.Select(tab => tab.Id));
        Assert.True(store.Find(replacement)?.Preview);
        Assert.Equal(replacement, store.ActiveId);
        await QuietAsync(store);
    });

    [Fact]
    public Task AnUnsavedPreviewIsNotReplaced() => _ui.Run(async () =>
    {
        // A preview restored with a draft: unsaved, still a preview.
        var preview = new Document { Kind = DocumentKind.File, Path = NewFile("a.md"), Preview = true };
        var other = new Document { Kind = DocumentKind.File, Path = NewFile("b.md") };
        var sessionStore = new SessionStore(_base);
        sessionStore.Save(new Session { Tabs = [preview, other], ActiveTab = preview.Id });
        sessionStore.WriteDraft("my edit\n", preview.Id);

        using var store = NewStore();
        await store.TextAsync(preview.Id);
        Assert.Contains(preview.Id, store.Unsaved);
        Assert.True(store.Find(preview.Id)?.Preview);

        Assert.Null(TabOrder.PreviewSlot(store.Tabs, store.Unsaved, store.PreviewsBeingReplaced));
        var added = store.InsertPreview(NewFile("c.md"), inPlaceOf: null);
        Assert.Equal([preview.Id, other.Id, added], store.Tabs.Select(tab => tab.Id));
        await QuietAsync(store);
    });

    [Fact]
    public Task AReplacedPreviewIsNotRememberedForReopen() => _ui.Run(async () =>
    {
        using var store = NewStore();
        var file = NewFile("a.md");
        var a = store.Open(file);
        await store.TextAsync(a);
        store.Close(a);
        store.FinishClose(a);
        var preview = store.InsertPreview(NewFile("b.md"), inPlaceOf: null);
        await store.TextAsync(preview);

        store.Close(preview);
        store.FinishClose(preview, remember: false);

        // Only the file closed before comes back.
        var reopened = store.ReopenClosed();
        Assert.Equal(Path.GetFullPath(file), store.Find(reopened!.Value)?.Path);
        Assert.False(store.CanReopenClosed);
        await QuietAsync(store);
    });

    [Fact]
    public Task TheFirstEditMakesAPreviewPermanent() => _ui.Run(async () =>
    {
        using var store = NewStore();
        var preview = store.InsertPreview(NewFile("a.md"), inPlaceOf: null);
        await store.TextAsync(preview);
        Assert.True(store.Find(preview)?.Preview);

        store.Apply(new EditorEdit(preview.ToString(), "edited\n", store.Rev(preview) + 1));

        Assert.False(store.Find(preview)?.Preview);
        await QuietAsync(store);
    });

    [Fact]
    public Task RelocatingAFolderMovesItOnDiskAndRePathsTheTabsUnderIt() => _ui.Run(async () =>
    {
        var folder = Path.Combine(_files, "a");
        var moved = Path.Combine(_files, "moved");
        Directory.CreateDirectory(Path.Combine(folder, "deep"));
        Directory.CreateDirectory(Path.Combine(_files, "ab"));
        using var store = NewStore();
        var x = store.Open(NewFile(Path.Combine("a", "x.md")));
        var y = store.Open(NewFile(Path.Combine("a", "deep", "y.md")));
        // A sibling whose name starts with the folder's: not under it.
        var sibling = NewFile(Path.Combine("ab", "z.md"));
        var z = store.Open(sibling);
        await store.SettledAsync();

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Relocate(folder, moved, done.SetResult);

        Assert.True(await done.Task);
        Assert.False(Directory.Exists(folder));
        Assert.Equal("x\n", File.ReadAllText(Path.Combine(moved, "x.md")));
        Assert.Equal(Path.Combine(moved, "x.md"), store.Find(x)?.Path);
        Assert.Equal("x.md", store.Find(x)?.Title);
        Assert.Equal(Path.Combine(moved, "deep", "y.md"), store.Find(y)?.Path);
        Assert.Equal(sibling, store.Find(z)?.Path);
        await QuietAsync(store);
    });

    /// <summary>A file under <see cref="_files"/> whose text is its name without the extension, then a newline.</summary>
    private string NewFile(string relativePath)
    {
        var path = Path.Combine(_files, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Path.GetFileNameWithoutExtension(path) + "\n");
        return path;
    }

    /// <summary>
    /// Every read and write applied, and no watcher left on the test's files: on Windows a watcher's handle would keep
    /// <see cref="Dispose"/> from deleting them.
    /// </summary>
    private async Task QuietAsync(TabStore store)
    {
        await store.SettledAsync();
        await store.SuspendWatchesAsync(_files);
    }

    private TabStore NewStore() =>
        new(new SessionStore(_base), _ui.Post, UiThread.NeverFires, _ => { }, () => EditorMode.Wysiwyg);
}
