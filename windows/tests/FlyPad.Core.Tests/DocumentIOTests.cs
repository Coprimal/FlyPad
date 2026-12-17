using System.Collections.Concurrent;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;

namespace FlyPad.Core.Tests;

public sealed class DocumentIOTests : IDisposable
{
    // One folder per test, for the user's files and the data folder.
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");
    private readonly UiThread _ui = new();

    public DocumentIOTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        _ui.Dispose();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public Task InPlaceSaveOfCrlfFileKeepsCrlf() => _ui.Run(async () =>
    {
        var path = Path.Combine(_folder, "notes.md");
        File.WriteAllBytes(path, "# Title\r\nline one\r\n"u8.ToArray());
        var io = NewIO();
        var id = Guid.NewGuid();
        await Read(io, id, path);

        // The editor gives LF.
        var (ok, external) = await WriteFile(io, id, path, "# Title\nline two\n");

        Assert.True(ok);
        Assert.Null(external);
        Assert.Equal("# Title\r\nline two\r\n"u8.ToArray(), File.ReadAllBytes(path));
    });

    [Fact]
    public Task SaveIsRefusedWhenTheFileChangedOnDiskSinceTheBaseline() => _ui.Run(async () =>
    {
        var path = Path.Combine(_folder, "notes.md");
        File.WriteAllText(path, "original\n");
        var io = NewIO();
        var id = Guid.NewGuid();
        await Read(io, id, path);
        File.WriteAllText(path, "from another app\n");

        var (ok, external) = await WriteFile(io, id, path, "my edit\n");

        Assert.Null(ok);
        Assert.IsType<FileSync.Decision.Reload>(external);
        Assert.Equal("from another app\n", File.ReadAllText(path));
        // The change became the baseline: the next Save overwrites it.
        (ok, external) = await WriteFile(io, id, path, "my edit\n");
        Assert.True(ok);
        Assert.Null(external);
        Assert.Equal("my edit\n", File.ReadAllText(path));
    });

    [Fact]
    public Task EditedFileKeepsItsBytesAndComesBackAsUnsavedAfterRelaunch() => _ui.Run(async () =>
    {
        var path = Path.Combine(_folder, "notes.md");
        var original = "original\r\n"u8.ToArray();
        File.WriteAllBytes(path, original);
        var data = Path.Combine(_folder, "data");
        Guid id;
        using (var store = NewStore(data))
        {
            id = store.Open(path);
            Assert.Equal("original\r\n", await store.TextAsync(id));
            store.Apply(new EditorEdit(id.ToString(), "edited\n", 1));
            await store.SettledAsync();
            Assert.Contains(id, store.Unsaved);
            store.SaveNow();
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        using var reopened = NewStore(data);
        Assert.Equal("edited\n", await reopened.TextAsync(id));
        Assert.Equal(path, reopened.Find(id)?.Path);
        Assert.Contains(id, reopened.Unsaved);
    });

    [Fact]
    public Task EditOfMissingFileIsKeptWhenTheFileComesBack() => _ui.Run(async () =>
    {
        var path = Path.Combine(_folder, "notes.md");
        File.WriteAllText(path, "original\n");
        var data = Path.Combine(_folder, "data");
        using var store = NewStore(data);
        var id = store.Open(path);
        Assert.Equal("original\n", await store.TextAsync(id));
        // The watcher is armed off the UI thread: delete again (after putting the same bytes back) until it sees it.
        for (var attempt = 0; ; attempt++)
        {
            Assert.True(attempt < 10, "the watcher never reported the deletion");
            File.Delete(path);
            if (await Until(() => store.Find(id)?.State is DocumentState.Missing, TimeSpan.FromSeconds(1))) break;
            File.WriteAllText(path, "original\n");
            await Task.Delay(200);
        }
        var reloaded = false;
        store.Reload += (_, _) => reloaded = true;

        store.Apply(new EditorEdit(id.ToString(), "my edit\n", 1));
        Assert.Contains(id, store.Unsaved);
        File.WriteAllText(path, "from another app\n");
        Assert.True(await Until(() => store.Find(id)?.State is DocumentState.Ok, TimeSpan.FromSeconds(10)));
        await store.SettledAsync();

        Assert.False(reloaded);
        Assert.Contains(id, store.Unsaved);
        Assert.Equal("my edit\n", await store.TextAsync(id));
        Assert.Equal("my edit\n", new SessionStore(data).ReadDraft(id));
    });

    [Fact]
    public Task EditQueuedWhileMissingIsOnItsWayIsKeptAsDraft() => _ui.Run(async () =>
    {
        var path = Path.Combine(_folder, "notes.md");
        File.WriteAllText(path, "original\n");
        var io = NewIO();
        var id = Guid.NewGuid();
        await Read(io, id, path);
        File.Delete(path);

        // The UI thread is held by this body: the edit is queued before the Missing decision is delivered.
        var events = new List<object>();
        io.Check(id, path, events.Add);
        io.WriteDraft(id, "my edit\n", dirty => events.Add(dirty));
        await WhenIdle(io);

        Assert.Equal(2, events.Count);
        Assert.IsType<FileSync.Decision.Missing>(events[0]);
        Assert.Equal(true, events[1]);
        Assert.Equal("my edit\n", new SessionStore(Path.Combine(_folder, "data")).ReadDraft(id));
        // The file comes back: a reload, which the unsaved tab skips; the draft stays.
        File.WriteAllText(path, "from another app\n");
        var back = new TaskCompletionSource<FileSync.Decision>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Check(id, path, back.SetResult);
        Assert.IsType<FileSync.Decision.Reload>(await back.Task);
        await WhenIdle(io);
        Assert.Equal("my edit\n", new SessionStore(Path.Combine(_folder, "data")).ReadDraft(id));
    });

    /// <summary>Polls on the UI thread until <paramref name="condition"/> holds; false after <paramref name="timeout"/>.</summary>
    private static async Task<bool> Until(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(20);
        }
        return true;
    }

    private DocumentIO NewIO() => new(new SessionStore(Path.Combine(_folder, "data")), _ui.Post, _ => { });

    private TabStore NewStore(string data) =>
        new(new SessionStore(data), _ui.Post, UiThread.NeverFires, _ => { }, () => EditorMode.Wysiwyg);

    private static Task Read(DocumentIO io, Guid id, string path)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read([(id, DocumentKind.File, path)], _ => done.SetResult());
        return done.Task;
    }

    /// <summary>Completes on the UI thread once every job queued before it ran and their results were delivered.</summary>
    private static Task WhenIdle(DocumentIO io)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.WhenIdle(done.SetResult);
        return done.Task;
    }

    /// <summary>The write's <c>done</c>, or the external decision that refused it.</summary>
    private static Task<(bool? Ok, FileSync.Decision? External)> WriteFile(DocumentIO io, Guid id, string path, string text)
    {
        var done = new TaskCompletionSource<(bool?, FileSync.Decision?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.WriteFile(id, path, text, ok => done.SetResult((ok, null)), decision => done.SetResult((null, decision)));
        return done.Task;
    }
}

/// <summary>
/// A test's UI thread: one thread running posted actions in order, as the App's dispatcher queue does. A test body runs
/// on it (<see cref="Run"/>), so its awaits come back there, after the store's callbacks posted before them.
/// </summary>
internal sealed class UiThread : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<Action> _queue = [];

    public UiThread()
    {
        var thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var action in _queue.GetConsumingEnumerable()) action();
        }) { IsBackground = true };
        thread.Start();
    }

    /// <summary>A store's session timer that never fires: tests save with SaveNow.</summary>
    public static IDisposable NeverFires(TimeSpan delay, Action action) => new NoTimer();

    public void Post(Action action) => _queue.Add(action);

    public override void Post(SendOrPostCallback callback, object? state) => Post(() => callback(state));

    public Task Run(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async () =>
        {
            try
            {
                await body();
                done.SetResult();
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        });
        return done.Task;
    }

    public void Dispose() => _queue.CompleteAdding();

    private sealed class NoTimer : IDisposable
    {
        public void Dispose() { }
    }
}
