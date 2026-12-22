// Every read and write of the tabs' texts: restored files, drafts, saves, closed untitled tabs. One serial queue off the
// UI thread, so a read never sees a half-written file and writes land in the order the edits were accepted.
namespace FlyPad.Core.Documents;

/// <summary>
/// Runs the tabs' disk work on one serial queue. The per-tab disk state (the baseline bytes of real files, the damaged
/// flag, the held writes) is touched only by the queue's jobs. Results go through <c>post</c> (the UI thread) in the
/// order the jobs ran.
/// <para>
/// Real files are written in place (the existing file, through a symlink), so their permissions, attributes and links
/// stay; only when a successful read or write recorded a baseline for the tab, and only when the new bytes differ from
/// it. A write first checks free space, then reads the file again: when it no longer holds the baseline (another app
/// changed it, and the watcher has not reported it yet), nothing is written and the change is handled as a watcher event
/// would (the external change wins). Every write queued before the UI thread applied an external decision (reload,
/// missing, unavailable) is dropped too, so a stale edit never lands over the new bytes. Else it truncates, writes and
/// reads back. A failure before the truncate leaves the file as it was; a failure after it marks the file damaged: until
/// a write succeeds, writes no longer truncate first, they write from offset 0 and cut the tail only once all the new
/// bytes are in, so a failing disk is never emptied again.
/// </para>
/// </summary>
public sealed class DocumentIO(SessionStore store, Action<Action> post, Action<string> moveToTrash)
{
    public abstract record ReadResult
    {
        private ReadResult() { }

        public sealed record Text(string Value) : ReadResult;

        /// <summary>A real file whose unsaved text from an earlier launch differs from the disk: the draft, not the file.</summary>
        public sealed record Draft(string Value) : ReadResult;

        public sealed record Unavailable(UnavailableReason Reason) : ReadResult;
    }

    private sealed record Baseline(byte[] Data, bool Crlf);

    private sealed class NoSpaceException() : IOException("not enough free space");

    private sealed class ReadBackException() : IOException("the file does not read back as written");

    private sealed class NotRegularException() : IOException("not a regular file");

    private readonly Lock _gate = new();
    private Task _tail = Task.CompletedTask;
    // Queue-confined.
    private readonly Dictionary<Guid, Baseline> _baselines = [];
    private readonly HashSet<Guid> _damaged = [];
    /// <summary>
    /// External decisions per tab that the UI thread has not applied yet. While one is pending, writes are dropped: they
    /// carry text accepted before the reload, and the baseline already holds the new bytes, so they would pass the
    /// pre-write check and overwrite the external change.
    /// </summary>
    private readonly Dictionary<Guid, int> _held = [];

    /// <summary>The texts of restored or opened tabs: scratch files, or real files (which also sets their baseline).</summary>
    public void Read(IReadOnlyList<(Guid Id, DocumentKind Kind, string? Path)> entries,
        Action<IReadOnlyList<(Guid Id, ReadResult Result)>> done) =>
        Enqueue(() =>
        {
            var results = entries.Select(entry => (entry.Id, Read(entry.Id, entry.Kind, entry.Path))).ToList();
            post(() => done(results));
        });

    private ReadResult Read(Guid id, DocumentKind kind, string? path)
    {
        switch (kind)
        {
            case DocumentKind.Settings:
                return new ReadResult.Text("");
            case DocumentKind.Scratch:
                try
                {
                    return new ReadResult.Text(store.ReadScratch(id));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    return new ReadResult.Unavailable(UnavailableReason.Unreadable);
                }
            default:
                if (path is null) return new ReadResult.Unavailable(UnavailableReason.Missing);
                byte[] data;
                switch (ReadFile(path, TextFile.MaxBytes))
                {
                    case FileSync.Read.Bytes(var bytes):
                        data = bytes;
                        break;
                    case FileSync.Read.NotFound:
                        return new ReadResult.Unavailable(UnavailableReason.Missing);
                    case FileSync.Read.TooLarge:
                        return new ReadResult.Unavailable(UnavailableReason.TooLarge);
                    default:
                        return new ReadResult.Unavailable(UnavailableReason.Unreadable);
                }
                if (TextFile.Decode(data) is not { } text) return new ReadResult.Unavailable(UnavailableReason.NotUtf8);
                var baseline = new Baseline(data, TextFile.HasCrlf(data));
                _baselines[id] = baseline;
                _damaged.Remove(id);
                if (store.ReadDraft(id) is { } draft)
                {
                    if (!Same(TextFile.Encode(draft, baseline.Crlf), data)) return new ReadResult.Draft(draft);
                    store.DeleteDraft(id);
                }
                return new ReadResult.Text(text);
        }
    }

    /// <summary>
    /// Reads a watched file again after a watcher event and decides with <see cref="FileSync"/>. Queued behind every write,
    /// so an event for FlyPad's own write finds the bytes it just wrote (ignore), and never reads between a truncate and
    /// its write. A reload takes the new bytes (and their line endings) as the baseline; missing and unavailable drop it,
    /// so no write can recreate or overwrite the file and the file's return always reloads. A damaged file (a write of
    /// ours failed half way) is ignored: the next write puts the tab's text back. <paramref name="done"/> runs on the UI
    /// thread.
    /// </summary>
    public void Check(Guid id, string path, Action<FileSync.Decision> done) =>
        Enqueue(() =>
        {
            var decision = _damaged.Contains(id)
                ? new FileSync.Decision.Ignore()
                : Decide(id, ReadFile(path, TextFile.MaxBytes));
            Deliver(id, decision, done);
        });

    /// <summary>
    /// Hands a decision to the UI thread, then releases the hold <see cref="Decide"/> took for it. The handler applies the
    /// decision synchronously (<c>BeginReplace</c> for a reload), so every write queued after the release carries text
    /// accepted after it. Released even when the tab is gone meanwhile, so no hold outlives its decision.
    /// </summary>
    private void Deliver(Guid id, FileSync.Decision decision, Action<FileSync.Decision> handler) =>
        post(() =>
        {
            handler(decision);
            if (decision is not FileSync.Decision.Ignore) Enqueue(() => Release(id));
        });

    /// <summary>On the queue: one pending decision was applied. Never below zero (<see cref="Forget"/> may have cleared the hold).</summary>
    private void Release(Guid id)
    {
        if (!_held.TryGetValue(id, out var count)) return;
        if (count > 1) _held[id] = count - 1;
        else _held.Remove(id);
    }

    /// <summary>
    /// On the queue: FileSync's decision for the file's new content, with its effect on the baseline. Any other decision
    /// than ignore holds the tab's writes until <see cref="Deliver"/> released it.
    /// </summary>
    private FileSync.Decision Decide(Guid id, FileSync.Read read)
    {
        var decision = FileSync.Decide(_baselines.GetValueOrDefault(id)?.Data, read);
        switch (decision)
        {
            case FileSync.Decision.Ignore:
                return decision;
            case FileSync.Decision.Reload:
                if (read is FileSync.Read.Bytes(var data)) _baselines[id] = new Baseline(data, TextFile.HasCrlf(data));
                break;
            default:
                _baselines.Remove(id);
                break;
        }
        _held[id] = _held.GetValueOrDefault(id) + 1;
        return decision;
    }

    /// <summary>
    /// Reads a file through any symlink, at most <paramref name="limit"/> bytes, never more. Only regular files: a folder,
    /// a device or a pipe is unreadable. A file another program holds is tried again for a moment.
    /// </summary>
    private static FileSync.Read ReadFile(string path, int limit)
    {
        try
        {
            if (Directory.Exists(path)) return new FileSync.Read.Unreadable();
            using var stream = HeldFile.Retry(() => OpenExisting(path, FileAccess.Read), move: false);
            return ReadAll(stream, limit);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new FileSync.Read.NotFound();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new FileSync.Read.Unreadable();
        }
    }

    /// <summary>
    /// Opens an existing file (never creates it), letting other programs read, write and delete it meanwhile. .NET refuses
    /// a Windows device path here.
    /// </summary>
    private static FileStream OpenExisting(string path, FileAccess access) =>
        new(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Reads <paramref name="stream"/> from its start, or <see cref="FileSync.Read.TooLarge"/> past <paramref name="limit"/>
    /// bytes. The size is checked first, then the read stops after <c>limit + 1</c> bytes, so a file growing meanwhile is
    /// cut off too.
    /// </summary>
    private static FileSync.Read ReadAll(FileStream stream, int limit)
    {
        try
        {
            // A pipe or a character device cannot seek.
            if (!stream.CanSeek) return new FileSync.Read.Unreadable();
            if (stream.Length > limit) return new FileSync.Read.TooLarge();
            stream.Position = 0;
            using var memory = new MemoryStream((int)stream.Length);
            var chunk = new byte[81920];
            while (memory.Length <= limit)
            {
                var read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, limit + 1L - memory.Length));
                if (read == 0) break;
                memory.Write(chunk, 0, read);
            }
            return memory.Length > limit ? new FileSync.Read.TooLarge() : new FileSync.Read.Bytes(memory.ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new FileSync.Read.Unreadable();
        }
    }

    /// <summary>Writes an untitled tab's text (atomic). <c>done(true)</c> on success.</summary>
    public void WriteScratch(Guid id, string text, Action<bool> done) =>
        Enqueue(() => Report(Try(() => HeldFile.Retry(() => store.WriteScratch(text, id), move: true)), done));

    /// <summary>
    /// Save: writes a real file in place when <paramref name="text"/> (with the baseline's line endings) differs from its
    /// baseline. <c>done(false)</c> without a baseline (the file was never read). <c>done(true)</c> when the disk now holds
    /// the text, which also deletes the draft. When the file no longer holds the baseline, nothing is written:
    /// <paramref name="external"/> gets the decision on the UI thread, as <see cref="Check"/> would, and
    /// <paramref name="done"/> is not called; the change is the new baseline, so the next Save overwrites it. While an
    /// external decision waits for the UI thread, nothing is written and <c>done(false)</c> (the external change wins).
    /// </summary>
    public void WriteFile(Guid id, string path, string text, Action<bool> done, Action<FileSync.Decision> external) =>
        Enqueue(() =>
        {
            if (_held.ContainsKey(id) || !_baselines.TryGetValue(id, out var baseline))
            {
                Report(false, done);
                return;
            }
            var data = TextFile.Encode(text, baseline.Crlf);
            var isDamaged = _damaged.Contains(id);
            if (Same(data, baseline.Data) && !isDamaged)
            {
                store.DeleteDraft(id);
                Report(true, done);
                return;
            }
            var truncated = false;
            try
            {
                // A damaged file differs from its baseline by design: the write puts the tab's text back.
                if (WriteInPlace(data, path, isDamaged ? null : baseline.Data, ref truncated) is { } changed)
                {
                    Deliver(id, Decide(id, changed), external);
                    return;
                }
                _baselines[id] = baseline with { Data = data };
                _damaged.Remove(id);
                store.DeleteDraft(id);
                Report(true, done);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (truncated || isDamaged) _damaged.Add(id);
                Report(false, done);
            }
        });

    /// <summary>
    /// Opens the existing regular file (through a symlink; never creates it), checks free space, then truncates and writes
    /// (or, when damaged, writes from offset 0 and cuts the tail), and reads it back. With <paramref name="expected"/> (not
    /// damaged), the file is read through the same handle right before the truncate, after the free-space check: when it
    /// no longer holds <paramref name="expected"/>, nothing is written and its content is returned. Null once written.
    /// Only the open is tried again when another program holds the file: nothing is touched before it succeeds.
    /// </summary>
    private static FileSync.Read? WriteInPlace(byte[] data, string path, byte[]? expected, ref bool truncated)
    {
        if (Directory.Exists(path))
        {
            if (expected is not null) return new FileSync.Read.Unreadable();
            throw new NotRegularException();
        }
        FileStream stream;
        try
        {
            stream = HeldFile.Retry(() => OpenExisting(path, FileAccess.ReadWrite), move: false);
        }
        catch (Exception error) when (expected is not null && error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new FileSync.Read.NotFound();
        }
        using (stream)
        {
            if (!stream.CanSeek)
            {
                if (expected is not null) return new FileSync.Read.Unreadable();
                throw new NotRegularException();
            }
            if (FreeSpace(path) is { } available && available < data.Length) throw new NoSpaceException();
            if (expected is not null)
            {
                var current = ReadAll(stream, TextFile.MaxBytes);
                if (current is not FileSync.Read.Bytes(var bytes) || !Same(bytes, expected)) return current;
                stream.Position = 0;
                // Set once the truncate worked: SetLength is all or nothing, and it fails (ERROR_USER_MAPPED_FILE) while
                // another program has the file memory-mapped, leaving it untouched.
                stream.SetLength(0);
                truncated = true;
                stream.Write(data);
            }
            else
            {
                stream.Position = 0;
                stream.Write(data);
                stream.SetLength(data.Length);
            }
            stream.Flush(flushToDisk: true);
            // Through the same handle: a program opening the file meanwhile cannot fail a write that worked.
            ReadBack(ReadAll(stream, Math.Max(data.Length, TextFile.MaxBytes)), data);
        }
        return null;
    }

    /// <summary>
    /// Throws unless <paramref name="read"/> holds <paramref name="data"/>. Read with a limit of at least the new size: a
    /// text over the limit typed in the editor still reads back.
    /// </summary>
    private static void ReadBack(FileSync.Read read, byte[] data)
    {
        if (read is not FileSync.Read.Bytes(var back) || !Same(back, data)) throw new ReadBackException();
    }

    /// <summary>
    /// The free bytes on the file's volume; null when unknown: 0 (some network and virtual drives report it), an error,
    /// or a UNC path. The write is then attempted.
    /// </summary>
    private static long? FreeSpace(string path)
    {
        try
        {
            var full = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal)) return null;
            // Windows takes a drive root; elsewhere any path on the volume works (Path.GetPathRoot is always "/" there).
            var volume = OperatingSystem.IsWindows() ? Path.GetPathRoot(full) : Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(volume)) return null;
            var free = new DriveInfo(volume).AvailableFreeSpace;
            return free > 0 ? free : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps a real file's edited text as a draft (not the file itself): written when it differs from the baseline (with
    /// its line endings), deleted when it matches again. <c>done(dirty)</c> on the UI thread. Without a baseline (a missing
    /// or unavailable decision dropped it, and the edit was queued before the UI thread applied it) the text is kept as
    /// <see cref="KeepDraft"/> does and <c>done(true)</c>, so the tab is marked and a reload on the file's return skips it.
    /// </summary>
    public void WriteDraft(Guid id, string text, Action<bool> done) =>
        Enqueue(() =>
        {
            if (!_baselines.TryGetValue(id, out var baseline))
            {
                Try(() => HeldFile.Retry(() => store.WriteDraft(text, id), move: true));
                Report(true, done);
                return;
            }
            var dirty = !Same(TextFile.Encode(text, baseline.Crlf), baseline.Data);
            // A draft that cannot be written still leaves the text in memory, and the tab marked.
            if (dirty) Try(() => HeldFile.Retry(() => store.WriteDraft(text, id), move: true));
            else store.DeleteDraft(id);
            Report(dirty, done);
        });

    /// <summary>
    /// Keeps a missing file's edited text as a draft, whatever it holds (there is no baseline to compare with), so a
    /// relaunch that finds the file again brings the text back unsaved. A draft that cannot be written leaves the text in
    /// memory.
    /// </summary>
    public void KeepDraft(Guid id, string text) =>
        Enqueue(() => Try(() => HeldFile.Retry(() => store.WriteDraft(text, id), move: true)));

    /// <summary>
    /// Renames a real file's tab on disk (Rename), or moves a file or folder (the Explorer), after every write already
    /// queued. Never replaces anything: a target that exists already fails. The baseline stays (same bytes).
    /// <c>done(true)</c> on the UI thread once renamed.
    /// </summary>
    public void Rename(string from, string to, Action<bool> done) =>
        Enqueue(() => Report(Try(() => HeldFile.Retry(() =>
        {
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to, overwrite: false);
        }, move: true)), done));

    /// <summary>
    /// Writes a tab's text to <paramref name="path"/> (Save of an untitled tab, Save As), after every write already
    /// queued: creates the file or replaces it (the save dialog asked), LF line endings, then reads it back. On success the
    /// bytes become the tab's baseline, so its later saves write the file in place; the tab's earlier disk state (damaged,
    /// pending decisions, draft) is dropped. <c>done(true)</c> on the UI thread once written.
    /// </summary>
    public void SaveFile(Guid id, string path, string text, Action<bool> done) =>
        Enqueue(() =>
        {
            var data = TextFile.Encode(text, crlf: false);
            var ok = Try(() =>
            {
                HeldFile.Retry(() => SessionStore.WriteAtomic(path, data), move: true);
                ReadBack(ReadFile(path, Math.Max(data.Length, TextFile.MaxBytes)), data);
            });
            if (ok)
            {
                _baselines[id] = new Baseline(data, Crlf: false);
                _damaged.Remove(id);
                _held.Remove(id);
                store.DeleteDraft(id);
            }
            Report(ok, done);
        });

    /// <summary>An untitled tab saved as a real file: its scratch file is deleted, after every write already queued.</summary>
    public void DeleteScratch(Guid id) =>
        Enqueue(() => Try(() => HeldFile.Retry(() => File.Delete(store.ScratchPath(id)), move: true)));

    /// <summary>
    /// A closed untitled tab: moved to the trash when its file holds text, else deleted. <paramref name="text"/>: the tab's
    /// last text (null when it was never read); written first when the file lacks it (an earlier write failed).
    /// </summary>
    public void CloseScratch(Guid id, string? text) =>
        Enqueue(() =>
        {
            var path = store.ScratchPath(id);
            var onDisk = File.Exists(path) ? ReadScratch(id) : null;
            if (text is not null && !IsBlank(text) && text != onDisk)
                Try(() => HeldFile.Retry(() => store.WriteScratch(text, id), move: true));
            if (!File.Exists(path)) return;
            try
            {
                // Deleted only when read as blank; a file that cannot be read goes to the trash too.
                if (ReadScratch(id) is { } disk && IsBlank(disk)) HeldFile.Retry(() => File.Delete(path), move: true);
                else moveToTrash(path);
            }
            catch (Exception)
            {
                // The trash is the App's (it may throw anything); the file stays where it is.
            }
        });

    /// <summary>A closed real-file tab: drops its disk state and its draft after the writes already queued.</summary>
    public void Forget(Guid id) =>
        Enqueue(() =>
        {
            _baselines.Remove(id);
            _damaged.Remove(id);
            _held.Remove(id);
            store.DeleteDraft(id);
        });

    /// <summary>Calls <paramref name="done"/> on the UI thread once every job queued before it ran (quit).</summary>
    public void WhenIdle(Action done) => Enqueue(() => post(done));

    private void Enqueue(Action job)
    {
        lock (_gate)
            _tail = _tail.ContinueWith(_ => job(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Report(bool ok, Action<bool> done) => post(() => done(ok));

    /// <summary>True when <paramref name="action"/> ran without a file error.</summary>
    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private string? ReadScratch(Guid id)
    {
        try
        {
            return store.ReadScratch(id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static bool Same(byte[] first, byte[] second) => first.AsSpan().SequenceEqual(second);

    private static bool IsBlank(string text) => text.All(char.IsWhiteSpace);
}

/// <summary>
/// A file another program (an antivirus, an indexer, a backup tool) has open for a moment: the open, write or rename is
/// tried again a few times, about 0.8 s in all, so a save at quit still lands. Only on Windows, where such opens refuse
/// sharing; the caller keeps the text in memory when every try fails.
/// </summary>
internal static class HeldFile
{
    private static readonly int[] DelaysMs = [25, 50, 100, 200, 400];

    public static void Retry(Action action, bool move) => Retry(() =>
    {
        action();
        return true;
    }, move);

    /// <param name="move">
    /// The action replaces or deletes a file: an access denied counts too (what MoveFileEx reports for a target another
    /// program has open).
    /// </param>
    public static T Retry<T>(Func<T> action, bool move)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception error) when (attempt < DelaysMs.Length && IsHeld(error, move))
            {
                Thread.Sleep(DelaysMs[attempt]);
            }
        }
    }

    private static bool IsHeld(Exception error, bool move) =>
        OperatingSystem.IsWindows() && error.HResult switch
        {
            // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION.
            unchecked((int)0x80070020) or unchecked((int)0x80070021) => true,
            // ERROR_ACCESS_DENIED (UnauthorizedAccessException).
            unchecked((int)0x80070005) => move,
            _ => false,
        };
}
