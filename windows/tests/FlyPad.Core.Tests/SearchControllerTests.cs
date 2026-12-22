using System.Collections.Concurrent;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;
using FlyPad.Core.Explorer;
using FlyPad.Core.Search;

namespace FlyPad.Core.Tests;

public sealed class SearchControllerTests : IDisposable
{
    // A data folder that does not exist yet, and the searched files beside it. One per test.
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");
    private readonly string _files = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}-files");

    public void Dispose()
    {
        if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true);
        if (Directory.Exists(_files)) Directory.Delete(_files, recursive: true);
    }

    [Fact]
    public void ANewerQueryDropsTheOlderRunsResults()
    {
        Directory.CreateDirectory(_files);
        File.WriteAllText(Path.Combine(_files, "alpha.md"), "alpha\n");
        File.WriteAllText(Path.Combine(_files, "beta.md"), "beta\n");
        // This test's thread is the UI thread: its own posts run at once. Posts from other threads wait until this thread
        // runs them: the search's (its runs' batches and summaries) in `held`, so a stale batch can be made to land late, the
        // explorer's and the store's (listings) in `other`.
        var ui = Environment.CurrentManagedThreadId;
        var held = new ConcurrentQueue<Action>();
        var other = new ConcurrentQueue<Action>();
        Action<Action> Post(ConcurrentQueue<Action> queue) => action =>
        {
            if (Environment.CurrentManagedThreadId == ui) action();
            else queue.Enqueue(action);
        };
        var debounces = new List<Action>();
        IDisposable Schedule(TimeSpan delay, Action action)
        {
            debounces.Add(action);
            return new FakeTimer(() => debounces.Remove(action));
        }
        using var store = new TabStore(new SessionStore(_base), Post(other), UiThread.NeverFires, _ => { }, () => EditorMode.Wysiwyg);
        using var explorer = new ExplorerController(store, Post(other), UiThread.NeverFires, _ => { }, (_, _) => { }, (_, _) => { },
            store.Relocate, (_, _, _) => { });
        var search = new SearchController(explorer, Post(held), Schedule, (_, _, _) => { });
        explorer.OpenFolder(_files);

        search.Query = "alpha";
        Assert.True(search.Running);
        debounces.Single()();
        // The older run reported its first file (at once) but its batch has not landed yet.
        Until(() => !held.IsEmpty);
        search.Query = "beta";
        debounces.Single()();
        Until(() =>
        {
            while (held.TryDequeue(out var action)) action();
            return search.Finished;
        });

        Assert.Equal(["beta.md"], search.Results.Select(file => file.RelativePath));
        Assert.Equal(1, search.MatchCount);
        Assert.Equal([new SearchController.StatusLine("1 result in 1 file", false)], search.Status);
        Assert.Equal([Path.Combine(_files, "beta.md"), $"0:{Path.Combine(_files, "beta.md")}"], search.Rows.Select(row => row.Id));
    }

    /// <summary>Waits on this thread until <paramref name="condition"/> holds; fails after 10 s.</summary>
    private static void Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Thread.Sleep(5);
        }
    }

    private sealed class FakeTimer(Action cancel) : IDisposable
    {
        public void Dispose() => cancel();
    }
}
