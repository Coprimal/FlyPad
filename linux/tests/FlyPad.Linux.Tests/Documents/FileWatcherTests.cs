// The Phase 7.5 watcher check: Core's FileWatcher (FileSystemWatcher, inotify on Linux) reports events on exact paths only,
// without polling, survives an atomic replace (temp file + rename) and does not exhaust inotify with 20 file tabs.
using System.Collections.Concurrent;
using FlyPad.Core.Documents;

namespace FlyPad.Linux.Tests.Documents;

public sealed class FileWatcherTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly string _root = Directory.CreateTempSubdirectory("flypad-watch-").FullName;
    private readonly ConcurrentQueue<string> _events = new();
    private readonly FileWatcher _watcher;

    public FileWatcherTests() => _watcher = new FileWatcher(_events.Enqueue);

    public void Dispose()
    {
        _watcher.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string Make(string folder, string name, string text = "one")
    {
        var directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>Watches <paramref name="paths"/> and waits until a watcher is live (a probe write is seen).</summary>
    private async Task WatchAsync(params string[] paths)
    {
        _watcher.Watch(paths);
        // Rebuilds run off-thread: probe every path until each one has reported, so all watchers are live.
        var deadline = DateTime.UtcNow + Wait;
        var counter = 0;
        HashSet<string> seen = [];
        while (seen.Count < paths.Length)
        {
            Assert.True(DateTime.UtcNow < deadline, "the watcher never started");
            foreach (var path in paths.Where(path => !seen.Contains(path))) File.WriteAllText(path, $"probe {counter++}");
            await Task.Delay(200, TestContext.Current.CancellationToken);
            while (_events.TryDequeue(out var path)) seen.Add(path);
        }
        await Task.Delay(FileWatcher.Latency * 3);
        _events.Clear();
    }

    private async Task<string[]> NextAsync()
    {
        var deadline = DateTime.UtcNow + Wait;
        while (_events.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(25);
        await Task.Delay(FileWatcher.Latency * 3);
        return [.. _events];
    }

    [Fact]
    public async Task ReportsAWriteToAWatchedFile()
    {
        var path = Make("a", "doc.md");
        await WatchAsync(path);
        File.WriteAllText(path, "two");
        Assert.Contains(path, await NextAsync());
    }

    [Fact]
    public async Task IgnoresOtherFilesInTheSameFolder()
    {
        var watched = Make("a", "doc.md");
        var other = Make("a", "other.md");
        await WatchAsync(watched);
        File.WriteAllText(other, "two");
        await Task.Delay(FileWatcher.Latency * 6, TestContext.Current.CancellationToken);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task IgnoresSubfolders()
    {
        var watched = Make("a", "doc.md");
        var nested = Make(Path.Combine("a", "sub"), "doc.md");
        await WatchAsync(watched);
        File.WriteAllText(nested, "two");
        await Task.Delay(FileWatcher.Latency * 6, TestContext.Current.CancellationToken);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task SurvivesAnAtomicReplaceMoreThanOnce()
    {
        var path = Make("a", "doc.md");
        await WatchAsync(path);
        for (var round = 0; round < 3; round++)
        {
            _events.Clear();
            var temp = Path.Combine(Path.GetDirectoryName(path)!, $".doc.md.{round}.tmp");
            File.WriteAllText(temp, $"replaced {round}");
            File.Move(temp, path, overwrite: true);
            Assert.Contains(path, await NextAsync());
        }
    }

    [Fact]
    public async Task ReportsADeleteAndARecreate()
    {
        var path = Make("a", "doc.md");
        await WatchAsync(path);
        File.Delete(path);
        Assert.Contains(path, await NextAsync());
        _events.Clear();
        File.WriteAllText(path, "back");
        Assert.Contains(path, await NextAsync());
    }

    [Fact]
    public async Task TwentyFileTabsInTwentyFoldersAllReport()
    {
        var paths = Enumerable.Range(0, 20).Select(i => Make($"f{i}", "doc.md")).ToArray();
        await WatchAsync(paths);
        foreach (var path in paths) File.WriteAllText(path, "two");
        var deadline = DateTime.UtcNow + Wait;
        HashSet<string> seen = [];
        while (seen.Count < paths.Length && DateTime.UtcNow < deadline)
        {
            while (_events.TryDequeue(out var path)) seen.Add(path);
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Equal(paths.Order().ToArray(), seen.Order().ToArray());
    }
}
