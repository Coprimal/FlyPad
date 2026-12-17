using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;

namespace FlyPad.Core.Tests;

public sealed class TabStoreTests : IDisposable
{
    // A data folder that does not exist yet. One per test.
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");
    private readonly UiThread _ui = new();

    public void Dispose()
    {
        _ui.Dispose();
        if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true);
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

    private TabStore NewStore() =>
        new(new SessionStore(_base), _ui.Post, UiThread.NeverFires, _ => { }, () => EditorMode.Wysiwyg);
}
