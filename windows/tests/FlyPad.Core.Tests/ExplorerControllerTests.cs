using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;
using FlyPad.Core.Explorer;

namespace FlyPad.Core.Tests;

public sealed class ExplorerControllerTests : IDisposable
{
    // A data folder that does not exist yet, and the user's files beside it. One per test.
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");
    private readonly string _files = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}-files");
    private readonly UiThread _ui = new();

    public void Dispose()
    {
        _ui.Dispose();
        if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true);
        if (Directory.Exists(_files)) Directory.Delete(_files, recursive: true);
    }

    [Fact]
    public Task RenamingAnExpandedFolderKeepsItExpandedInTheSessionUnderItsNewName() => _ui.Run(async () =>
    {
        var folder = Path.Combine(_files, "old");
        Directory.CreateDirectory(Path.Combine(folder, "deep"));
        using var store = new TabStore(new SessionStore(_base), _ui.Post, UiThread.NeverFires, _ => { }, () => EditorMode.Wysiwyg);
        using var explorer = new ExplorerController(store, _ui.Post, UiThread.NeverFires, _ => { }, (_, _) => { }, (_, _) => { },
            store.Relocate, (_, _, _) => { });

        explorer.OpenFolder(_files);
        await Until(() => explorer.Rows.Any(row => row.Path == folder));
        explorer.Expand(folder);
        await Until(() => store.Explorer?.Expanded?.Contains("old") == true);
        var deep = Path.Combine(folder, "deep");
        await Until(() => explorer.Rows.Any(row => row.Path == deep));
        explorer.Expand(deep);
        await Until(() => store.Explorer?.Expanded?.Contains("old/deep") == true);

        explorer.Selection = folder;
        explorer.BeginRename();
        explorer.SetNameText("new");
        explorer.CommitNameField();
        await Until(() => store.Explorer?.Expanded?.Contains("new/deep") == true);

        Assert.Equal(["new", "new/deep"], store.Explorer!.Expanded!);
        Assert.True(Directory.Exists(Path.Combine(_files, "new", "deep")));
        await store.SettledAsync();
        await store.SuspendWatchesAsync(_files);
    });

    /// <summary>Waits on the UI thread (letting its queue run) until <paramref name="condition"/> holds; fails after 10 s.</summary>
    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10);
        }
    }
}
