// The open tabs: their documents, their text (the host owns it; the page keeps it only while a tab's editor is live), the
// active tab and the saved session.
using FlyPad.Core.Bridge;

namespace FlyPad.Core.Documents;

/// <summary>
/// Owns the documents and their text. The tab list comes from <c>session.json</c> at once (a tiny file); the texts (scratch
/// files and real files) are read on <see cref="DocumentIO"/>'s queue, and <see cref="TextAsync"/> waits for them. Every
/// accepted edit is written there too: an untitled tab's to its scratch file, a real file's to a draft (the file itself
/// only by <see cref="SaveFile"/>). The session is saved <see cref="SaveDelay"/> after a change, on its own serial queue,
/// and synchronously by <see cref="SaveNow"/> at quit: kept apart from the text queue, so the save at quit never waits
/// behind a slow file write. There is always at least one tab.
/// <para>
/// Every member is called on the UI thread, and every callback and event comes there (through <c>post</c>).
/// </para>
/// </summary>
public sealed class TabStore : IDisposable
{
    public static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(0.3);
    public const string SettingsTitle = "Settings";
    public const int ClosedTabLimit = 20;

    /// <summary>A closed tab as Reopen Closed Tab brings it back: its document, its place, and an untitled tab's last text.</summary>
    private sealed record ClosedTab(Document Document, int Index, string? Text);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly char[] InvalidNameChars = [.. Path.GetInvalidFileNameChars().Union(['/', '\\', ':'])];

    private readonly List<Document> _tabs = [];
    /// <summary>
    /// Tabs with changes not saved yet: a real file's text differs from the disk (kept as a draft), or an untitled tab's
    /// last write failed.
    /// </summary>
    private readonly HashSet<Guid> _unsaved = [];

    private readonly SessionStore _sessionStore;
    private readonly DocumentIO _io;
    private readonly Action<Action> _post;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly Func<EditorMode> _defaultMarkdownMode;
    /// <summary>Watches every real file's tab, whatever its state, so a missing or unreadable file coming back reloads.</summary>
    private readonly FileWatcher _watcher;
    private readonly Dictionary<Guid, string> _texts = [];
    /// <summary>The last rev the host saw or set per tab: a <c>changed</c> is applied only with a greater one.</summary>
    private readonly Dictionary<Guid, int> _revs = [];
    /// <summary>
    /// <c>replace</c> calls in flight per tab: <c>changed</c> is dropped until they resolve, so an edit posted while a
    /// replace waits on the page's queue never lands over the replaced text.
    /// </summary>
    private readonly Dictionary<Guid, int> _replacing = [];
    /// <summary>Tabs removed from the list whose editor is still being flushed, with their place: their last edit is still written.</summary>
    private readonly Dictionary<Guid, (Document Document, int Index)> _closing = [];
    /// <summary>Closed tabs Reopen Closed Tab brings back, the last closed at the end; at most <see cref="ClosedTabLimit"/>, for this launch only.</summary>
    private readonly List<ClosedTab> _closedTabs = [];
    /// <summary>
    /// "Untitled N" of each untitled tab: the smallest number no other open untitled tab has, given again in tab order at
    /// restore (so numbers can shift after a relaunch when an earlier untitled tab was closed).
    /// </summary>
    private readonly Dictionary<Guid, int> _untitledNumbers = [];
    /// <summary>Reads the restored tabs' texts; null once done.</summary>
    private Task? _loading;
    /// <summary>Reads of files opened since launch (drop, Reopen), per tab, until done.</summary>
    private readonly Dictionary<Guid, Task> _reads = [];
    private IDisposable? _pendingSave;
    /// <summary>The session's save queue: every save, the one at quit too, lands in the order it was asked for.</summary>
    private Task _saveTail = Task.CompletedTask;
    /// <summary>The paths last given to the watcher.</summary>
    private HashSet<string> _watchedPaths = [];
    /// <summary>
    /// Tabs whose file is being renamed or saved to a new path: their edits wait (<see cref="_deferred"/>) until it is
    /// done, so no write goes to the old path or the scratch file about to be deleted.
    /// </summary>
    private readonly HashSet<Guid> _relocating = [];
    /// <summary>Relocating tabs that got an edit meanwhile: their latest text is written once the move is done.</summary>
    private readonly HashSet<Guid> _deferred = [];

    /// <param name="sessionStore">The data folder's store (session, scratch files, drafts).</param>
    /// <param name="post">Runs an action on the UI thread, after the ones posted before it.</param>
    /// <param name="schedule">Runs an action on the UI thread after a delay; disposing the result cancels it.</param>
    /// <param name="moveToTrash">Moves a file to the Recycle Bin (the platform's trash). May throw.</param>
    /// <param name="defaultMarkdownMode">The mode a new Markdown tab starts in (the setting).</param>
    public TabStore(SessionStore sessionStore, Action<Action> post, Func<TimeSpan, Action, IDisposable> schedule,
        Action<string> moveToTrash, Func<EditorMode> defaultMarkdownMode)
    {
        _sessionStore = sessionStore;
        _post = post;
        _schedule = schedule;
        _defaultMarkdownMode = defaultMarkdownMode;
        _io = new DocumentIO(sessionStore, post, moveToTrash);
        _watcher = new FileWatcher(path => post(() => FileChanged(path)));
        Restore();
    }

    public IReadOnlyList<Document> Tabs => _tabs;

    public Guid? ActiveId { get; private set; }

    public IReadOnlySet<Guid> Unsaved => _unsaved;

    public Document? ActiveDocument => ActiveId is { } id ? Find(id) : null;

    public bool CanReopenClosed => _closedTabs.Count > 0;

    /// <summary>The tabs, the active tab, the unsaved set or a tab's state changed.</summary>
    public event Action? Changed;

    /// <summary>
    /// A file changed by another app was reloaded into the tab (the store's text is not set yet): the handler sends it to the
    /// page with <see cref="BeginReplace"/> (called synchronously, in the handler) → <c>replace</c> → <see cref="EndReplace"/>.
    /// </summary>
    public event Action<Guid, string>? Reload;

    /// <summary>A tab gained or lost its editor after an external change (unavailable ↔ ok).</summary>
    public event Action<Guid>? EditorChange;

    public Document? Find(Guid id) => _tabs.Find(tab => tab.Id == id);

    public int? IndexOf(Guid id) => _tabs.FindIndex(tab => tab.Id == id) is var index and >= 0 ? index : null;

    /// <summary>The tab's text, once the launch reads and its own read (an opened file) are done.</summary>
    public async Task<string> TextAsync(Guid id)
    {
        if (_loading is { } loading) await loading;
        if (_reads.TryGetValue(id, out var read)) await read;
        return _texts.GetValueOrDefault(id, "");
    }

    public int Rev(Guid id) => _revs.GetValueOrDefault(id);

    /// <summary>
    /// The editor for a document: untitled tabs and <c>.md</c>/<c>.markdown</c> files are Markdown, other files code. Null
    /// for a tab that never gets an editor (Settings, or a file that could not be read).
    /// </summary>
    public static EditorTabKind? EditorKind(Document document)
    {
        // A missing file keeps its editor and text; it is just never written.
        if (!HasEditor(document.State)) return null;
        return document.Kind switch
        {
            DocumentKind.Scratch => EditorTabKind.Markdown,
            DocumentKind.Settings => null,
            _ => Path.GetExtension(document.Path ?? "").ToLowerInvariant() is ".md" or ".markdown"
                ? EditorTabKind.Markdown
                : EditorTabKind.Code,
        };
    }

    /// <summary>A new untitled Markdown tab at the end, made active, in the default Markdown mode (Settings).</summary>
    public Guid NewTab()
    {
        var document = new Document { Kind = DocumentKind.Scratch, Mode = _defaultMarkdownMode() };
        InsertUntitled(document, "");
        ActiveId = document.Id;
        ScheduleSave();
        return document.Id;
    }

    /// <summary>
    /// A real file's tab, made active: the open tab whose path resolves to the same file (left where it is), else a new tab
    /// at <paramref name="index"/> (kept after the pinned tabs; the end when null) whose text is read on DocumentIO's queue
    /// like a restored one (same size limit and reasons, so a file that cannot be read becomes unavailable and gets no
    /// editor). Reading never writes: a write needs a later user edit and a Save.
    /// </summary>
    public Guid Open(string path, int? index = null)
    {
        path = Path.GetFullPath(path);
        if (TabOpeningFile(path, except: Guid.Empty) is { } existing)
        {
            Select(existing);
            return existing;
        }
        var document = new Document { Kind = DocumentKind.File, Path = path, Title = Path.GetFileName(path) };
        if (EditorKind(document) == EditorTabKind.Markdown) document = document with { Mode = _defaultMarkdownMode() };
        var id = document.Id;
        if (index is { } at) _tabs.Insert(Math.Clamp(at, PinnedCount, _tabs.Count), document);
        else _tabs.Add(document);
        ActiveId = id;
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reads[id] = read.Task;
        _io.Read([(id, DocumentKind.File, path)], results =>
        {
            _reads.Remove(id);
            foreach (var (readId, result) in results) Loaded(readId, result);
            read.SetResult();
        });
        WatchFiles();
        ScheduleSave();
        return id;
    }

    /// <summary>The Settings tab, made active: the open one (at most one), else a new one at the end.</summary>
    public Guid OpenSettings()
    {
        if (_tabs.Find(tab => tab.Kind == DocumentKind.Settings) is { } existing)
        {
            Select(existing.Id);
            return existing.Id;
        }
        var document = new Document { Kind = DocumentKind.Settings, Title = SettingsTitle };
        _tabs.Add(document);
        ActiveId = document.Id;
        ScheduleSave();
        return document.Id;
    }

    public void Select(Guid id)
    {
        if (id == ActiveId || Find(id) is null) return;
        ActiveId = id;
        ScheduleSave();
    }

    /// <summary>
    /// Removes the tab from the list (pinned or not: the panel refuses pinned ones). When it was active, the tab now at its
    /// place (else the one before) becomes active; closing the last tab leaves one fresh untitled tab. Its text stays until
    /// <see cref="FinishClose"/>, so the edit its editor still holds (flushed by the caller) is written first.
    /// </summary>
    public void Close(Guid id)
    {
        if (IndexOf(id) is not { } index) return;
        _closing[id] = (_tabs[index], index);
        _tabs.RemoveAt(index);
        _unsaved.Remove(id);
        _untitledNumbers.Remove(id);
        WatchFiles();
        if (_tabs.Count == 0)
        {
            NewTab();
            return;
        }
        if (ActiveId == id) ActiveId = _tabs[Math.Min(index, _tabs.Count - 1)].Id;
        ScheduleSave();
    }

    /// <summary>
    /// Reopen Closed Tab: the last closed tab back at its place (inside the unpinned tabs), made active. A file is opened
    /// again from its path (its open tab when it is already open), an untitled tab gets a new tab with its last text,
    /// written to a new untitled file (its old file went to the trash), the Settings tab is shown. Null when no closed tab
    /// is left.
    /// </summary>
    public Guid? ReopenClosed()
    {
        if (_closedTabs.Count == 0) return null;
        var closed = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        var count = _tabs.Count;
        Guid id;
        switch (closed.Document.Kind)
        {
            case DocumentKind.File:
                if (closed.Document.Path is not { } path) return null;
                id = Open(path);
                if (_tabs.Count > count && closed.Document.Mode is { } mode) SetMode(id, mode);
                break;
            case DocumentKind.Scratch:
                var document = new Document
                {
                    Kind = DocumentKind.Scratch, Mode = closed.Document.Mode, CustomTitle = closed.Document.CustomTitle,
                };
                id = document.Id;
                InsertUntitled(document, closed.Text ?? "");
                ActiveId = id;
                if (closed.Text is { } text) Write(document, text);
                break;
            default:
                id = OpenSettings();
                break;
        }
        if (_tabs.Count > count) Move(id, closed.Index);
        ScheduleSave();
        return id;
    }

    /// <summary>Moves a tab to <paramref name="index"/>, kept inside its group (pinned tabs first). True when it moved.</summary>
    public bool Move(Guid id, int index)
    {
        if (IndexOf(id) is not { } from) return false;
        var moved = TabOrder.Moving(_tabs, from, index);
        if (moved.Select(tab => tab.Id).SequenceEqual(_tabs.Select(tab => tab.Id))) return false;
        SetTabs(moved);
        ScheduleSave();
        return true;
    }

    /// <summary>Pins a tab (to the end of the pinned tabs) or unpins it (to the start of the others).</summary>
    public void SetPinned(Guid id, bool pinned)
    {
        if (IndexOf(id) is not { } index || _tabs[index].Pinned == pinned) return;
        SetTabs(TabOrder.SettingPinned(_tabs, index, pinned));
        ScheduleSave();
    }

    /// <summary>Rename of an untitled tab: the trimmed <paramref name="name"/> becomes its title; an empty one gives "Untitled N" back.</summary>
    public void SetCustomTitle(Guid id, string name)
    {
        if (IndexOf(id) is not { } index || _tabs[index].Kind != DocumentKind.Scratch) return;
        var trimmed = name.Trim();
        var custom = trimmed.Length == 0 ? null : trimmed;
        if (custom == _tabs[index].CustomTitle) return;
        _tabs[index] = _tabs[index] with { CustomTitle = custom };
        UpdateTitle(index);
        ScheduleSave();
    }

    /// <summary>The other open tab whose file is <paramref name="path"/> (through a symlink), if any.</summary>
    public Guid? TabOpeningFile(string path, Guid except)
    {
        var resolved = ResolvedPath(path);
        return _tabs.Find(tab => tab.Id != except && tab.Kind == DocumentKind.File && tab.Path is { } other
            && string.Equals(ResolvedPath(other), resolved, PathComparison))?.Id;
    }

    /// <summary>
    /// Rename of a real file's tab (state ok): renames the file in its folder to <paramref name="name"/> as typed (no
    /// extension is added), after every write already queued, then the tab follows it. <c>done(false)</c>, with nothing
    /// renamed, for a name that is not a valid file name, an existing target or a failure; <c>done(true)</c> without a
    /// rename for the same name.
    /// </summary>
    public void RenameFile(Guid id, string name, Action<bool> done)
    {
        if (Find(id) is not { Kind: DocumentKind.File, State: DocumentState.Ok, Path: { } from } || _relocating.Contains(id))
        {
            done(false);
            return;
        }
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed is "." or ".." || trimmed.IndexOfAny(InvalidNameChars) >= 0)
        {
            done(false);
            return;
        }
        var to = Path.Combine(Path.GetDirectoryName(from) ?? "", trimmed);
        if (to == from)
        {
            done(true);
            return;
        }
        _relocating.Add(id);
        _io.Rename(from, to, ok =>
        {
            _relocating.Remove(id);
            if (ok && IndexOf(id) is { } index && _tabs[index].Path == from)
            {
                _tabs[index] = _tabs[index] with { Path = to, Title = Path.GetFileName(to) };
                FitMode(index);
                WatchFiles();
                ScheduleSave();
            }
            WriteDeferred(id);
            done(ok);
        });
    }

    /// <summary>
    /// Save (an untitled tab) and Save As (a tab with an editor): writes <paramref name="text"/> to <paramref name="path"/>
    /// after every write already queued, creating or replacing the file, LF line endings. On success the tab becomes that
    /// file's tab (ok; an untitled tab drops its custom title and number, and its scratch file is deleted; the draft is
    /// dropped); a real file it showed before stays as it was.
    /// </summary>
    public void SaveAs(Guid id, string path, string text, Action<bool> done)
    {
        if (Find(id) is not { } document || EditorKind(document) is null || _relocating.Contains(id))
        {
            done(false);
            return;
        }
        _relocating.Add(id);
        _io.SaveFile(id, path, text, ok =>
        {
            _relocating.Remove(id);
            if (ok && IndexOf(id) is { } index)
            {
                var wasScratch = _tabs[index].Kind == DocumentKind.Scratch;
                _tabs[index] = _tabs[index] with
                {
                    Kind = DocumentKind.File,
                    Path = path,
                    Title = Path.GetFileName(path),
                    State = new DocumentState.Ok(),
                    CustomTitle = null,
                };
                _untitledNumbers.Remove(id);
                _unsaved.Remove(id);
                FitMode(index);
                if (wasScratch) _io.DeleteScratch(id);
                WatchFiles();
                ScheduleSave();
            }
            WriteDeferred(id);
            done(ok);
        });
    }

    public void SetMode(Guid id, EditorMode mode)
    {
        if (IndexOf(id) is not { } index || _tabs[index].Mode is not { } current || current == mode) return;
        _tabs[index] = _tabs[index] with { Mode = mode };
        ScheduleSave();
    }

    /// <summary>
    /// After a closed tab's editor was flushed: its untitled file goes to the trash (or is deleted when blank), a real
    /// file's disk state and draft are dropped. Every write queued before runs first.
    /// </summary>
    public void FinishClose(Guid id)
    {
        if (!_closing.Remove(id, out var closed)) return;
        var document = closed.Document;
        var text = _texts.Remove(id, out var last) ? last : null;
        _revs.Remove(id);
        _replacing.Remove(id);
        // An untitled tab without text has nothing to bring back (its file is deleted, not trashed).
        if (document.Kind != DocumentKind.Scratch || !string.IsNullOrWhiteSpace(text))
        {
            _closedTabs.Add(new ClosedTab(document, closed.Index, text));
            if (_closedTabs.Count > ClosedTabLimit) _closedTabs.RemoveAt(0);
        }
        switch (document.Kind)
        {
            case DocumentKind.Scratch:
                _io.CloseScratch(id, text);
                break;
            case DocumentKind.File:
                _io.Forget(id);
                break;
        }
    }

    /// <summary>Quit: closes still waiting for their flush finish now (the quit flush took their edits).</summary>
    public void FinishPendingCloses()
    {
        foreach (var id in _closing.Keys.ToList()) FinishClose(id);
    }

    /// <summary>
    /// A user edit from the page (<c>changed</c>, a flush, an eviction), then written to disk. Dropped unless its rev is
    /// greater than the last one the host saw or set, so a late push never undoes a newer text, and while a
    /// <c>replace</c> for the tab is in flight.
    /// </summary>
    public void Apply(EditorEdit edit)
    {
        if (!Guid.TryParse(edit.TabId, out var id)) return;
        var document = Find(id) ?? (_closing.TryGetValue(id, out var closing) ? closing.Document : null);
        if (document is null || edit.Rev <= Rev(id) || _replacing.ContainsKey(id)) return;
        _texts[id] = edit.Text;
        _revs[id] = edit.Rev;
        Write(document, edit.Text);
    }

    /// <summary>
    /// Sets an external text (a reload) and returns the rev to pass to the page's <c>replace</c>. <c>changed</c> for the tab
    /// is dropped until <see cref="EndReplace"/>, called once that <c>replace</c> resolved.
    /// </summary>
    public int BeginReplace(Guid id, string text)
    {
        var rev = Rev(id) + 1;
        _texts[id] = text;
        _revs[id] = rev;
        _replacing[id] = _replacing.GetValueOrDefault(id) + 1;
        return rev;
    }

    public void EndReplace(Guid id)
    {
        if (!_replacing.TryGetValue(id, out var count)) return;
        if (count > 1) _replacing[id] = count - 1;
        else _replacing.Remove(id);
    }

    /// <summary>Calls <paramref name="done"/> on the UI thread once every queued read and write ran (quit).</summary>
    public void WhenWritten(Action done) => _io.WhenIdle(done);

    /// <summary>Completes once every queued read and write ran and its result was applied.</summary>
    public Task SettledAsync()
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WhenWritten(settled.SetResult);
        return settled.Task;
    }

    /// <summary>
    /// Queues the write of an accepted edit: untitled tabs always, real files as a draft while they are ok or missing. A
    /// missing file's edit marks the tab unsaved at once, so the file's return never reloads over it.
    /// </summary>
    private void Write(Document document, string text)
    {
        var id = document.Id;
        if (_relocating.Contains(id))
        {
            _deferred.Add(id);
            return;
        }
        switch (document.Kind)
        {
            case DocumentKind.Scratch:
                _io.WriteScratch(id, text, ok => WriteFinished(id, ok));
                break;
            case DocumentKind.File:
                // Never recreates a missing file or overwrites one that cannot be edited. The file itself is written only
                // by SaveFile: an edit is kept as a draft.
                if (document.Path is null) return;
                switch (document.State)
                {
                    case DocumentState.Ok:
                        _io.WriteDraft(id, text, dirty => DraftWritten(id, dirty));
                        break;
                    // Marked here, not after the draft is written: a reload already on its way to the UI thread finds
                    // the mark. A closing tab (not in the list) is not marked again.
                    case DocumentState.Missing when Find(id) is not null:
                        _io.KeepDraft(id, text);
                        if (_unsaved.Add(id)) NotifyChanged();
                        break;
                }
                break;
        }
    }

    /// <summary>
    /// Save: writes a file tab's text to its file in place, after every write already queued. <c>done(true)</c> once the
    /// disk holds the text, which clears the mark and the draft; <c>done(false)</c> when the file cannot be written, or
    /// another app changed it first (its change is then kept as the new baseline, so a second Save overwrites it).
    /// </summary>
    public void SaveFile(Guid id, Action<bool> done)
    {
        if (Find(id) is not { Kind: DocumentKind.File, State: DocumentState.Ok, Path: { } path }
            || !_texts.TryGetValue(id, out var text) || _relocating.Contains(id))
        {
            done(false);
            return;
        }
        _io.WriteFile(id, path, text, ok =>
        {
            if (ok && Find(id) is not null && _texts.GetValueOrDefault(id) == text)
            {
                _unsaved.Remove(id);
                NotifyChanged();
            }
            done(ok);
        }, decision =>
        {
            ExternalChange(id, path, decision);
            done(false);
        });
    }

    /// <summary>A rename or save finished: the edit that waited is written now (to the new file, or the old one on failure).</summary>
    private void WriteDeferred(Guid id)
    {
        if (!_deferred.Remove(id) || Find(id) is not { } document || !_texts.TryGetValue(id, out var text)) return;
        Write(document, text);
    }

    /// <summary>After a tab's path changed: a Markdown tab keeps (or gets) a mode, a code tab has none, as <see cref="Open"/> does.</summary>
    private void FitMode(int index)
    {
        switch (EditorKind(_tabs[index]))
        {
            case EditorTabKind.Markdown when _tabs[index].Mode is null:
                _tabs[index] = _tabs[index] with { Mode = _defaultMarkdownMode() };
                break;
            case EditorTabKind.Code:
                _tabs[index] = _tabs[index] with { Mode = null };
                break;
        }
    }

    /// <summary>Results arrive in write order, so the last one decides the mark.</summary>
    private void DraftWritten(Guid id, bool dirty)
    {
        if (Find(id) is null) return;
        if (dirty) _unsaved.Add(id);
        else _unsaved.Remove(id);
        NotifyChanged();
    }

    /// <summary>Results arrive in write order, so the last one decides the mark.</summary>
    private void WriteFinished(Guid id, bool ok)
    {
        if (Find(id) is null) return;
        if (ok) _unsaved.Remove(id);
        else _unsaved.Add(id);
        NotifyChanged();
    }

    /// <summary>
    /// Quit: writes the session now, after any save already queued, so a change inside the delay is kept. Every unsaved
    /// tab's text is queued again first (its scratch file or draft), so a write that failed because another program held
    /// the file is tried once more; wait for it with <see cref="WhenWritten"/>.
    /// </summary>
    public void SaveNow()
    {
        _pendingSave?.Dispose();
        _pendingSave = null;
        foreach (var document in _tabs.Where(tab => _unsaved.Contains(tab.Id)).ToList())
            if (_texts.TryGetValue(document.Id, out var text)) Write(document, text);
        EnqueueSave().Wait();
    }

    private void ScheduleSave()
    {
        NotifyChanged();
        _pendingSave?.Dispose();
        _pendingSave = _schedule(SaveDelay, () =>
        {
            _pendingSave = null;
            EnqueueSave();
        });
    }

    /// <summary>Queues a save of the current tabs: a later save always holds a later state.</summary>
    private Task EnqueueSave()
    {
        var session = new Session { Tabs = [.. _tabs], ActiveTab = ActiveId };
        return _saveTail = _saveTail.ContinueWith(_ => WriteSession(session), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void WriteSession(Session session)
    {
        try
        {
            HeldFile.Retry(() => _sessionStore.Save(session), move: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The next change saves it again; the tabs' texts are in their own files.
        }
    }

    /// <summary>The tab list from <c>session.json</c> (or one fresh untitled tab), then the texts off the UI thread.</summary>
    private void Restore()
    {
        var session = _sessionStore.Load();
        foreach (var saved in session.Tabs)
        {
            var document = saved;
            switch (document.Kind)
            {
                case DocumentKind.Scratch:
                    InsertUntitled(document, text: null);
                    continue;
                case DocumentKind.File when document.Path is { } path:
                    document = document with { Title = Path.GetFileName(path) };
                    break;
                case DocumentKind.Settings:
                    // At most one Settings tab.
                    if (_tabs.Exists(tab => tab.Kind == DocumentKind.Settings)) continue;
                    document = document with { Title = SettingsTitle };
                    break;
            }
            _tabs.Add(document);
        }
        if (_tabs.Count == 0)
        {
            NewTab();
            return;
        }
        SetTabs(TabOrder.Normalized(_tabs));
        ActiveId = session.ActiveTab is { } active && Find(active) is not null ? active : _tabs[0].Id;
        WatchFiles();
        var entries = _tabs.Select(tab => (tab.Id, tab.Kind, tab.Path)).ToList();
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _loading = loading.Task;
        _io.Read(entries, results =>
        {
            _loading = null;
            foreach (var (id, result) in results) Loaded(id, result);
            loading.SetResult();
        });
    }

    /// <summary>A restored or opened tab's read finished.</summary>
    private void Loaded(Guid id, DocumentIO.ReadResult result)
    {
        if (IndexOf(id) is not { } index) return;
        switch (result)
        {
            case DocumentIO.ReadResult.Text(var text):
                // A tab edited before its read finished keeps the edit.
                _texts.TryAdd(id, text);
                break;
            case DocumentIO.ReadResult.Draft(var text):
                _texts.TryAdd(id, text);
                _unsaved.Add(id);
                break;
            case DocumentIO.ReadResult.Unavailable(var reason):
                _tabs[index] = _tabs[index] with { State = new DocumentState.Unavailable(reason) };
                break;
        }
        NotifyChanged();
    }

    /// <summary>Gives the watcher the real files' paths when they changed.</summary>
    private void WatchFiles()
    {
        var paths = _tabs.Where(tab => tab.Kind == DocumentKind.File).Select(tab => tab.Path).OfType<string>().ToHashSet();
        if (paths.SetEquals(_watchedPaths)) return;
        _watchedPaths = paths;
        _watcher.Watch(paths);
    }

    /// <summary>The watcher saw <paramref name="path"/> change: re-read it on DocumentIO's queue (after its launch or open read) and apply the decision.</summary>
    private void FileChanged(string path)
    {
        // A tab being renamed or saved elsewhere is skipped: its old path's event (the rename itself) must not drop or
        // replace the baseline its new file needs.
        foreach (var document in _tabs.Where(tab => tab.Kind == DocumentKind.File && tab.Path == path && !_relocating.Contains(tab.Id)).ToList())
        {
            var id = document.Id;
            void Check() => _io.Check(id, path, decision => ExternalChange(id, path, decision));
            var waits = new List<Task>();
            if (_loading is { } loading) waits.Add(loading);
            if (_reads.TryGetValue(id, out var read)) waits.Add(read);
            if (waits.Count == 0) Check();
            else _ = Task.WhenAll(waits).ContinueWith(_ => _post(Check), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void ExternalChange(Guid id, string path, FileSync.Decision decision)
    {
        if (IndexOf(id) is not { } index || _tabs[index].Path != path) return;
        var before = _tabs[index].State;
        switch (decision)
        {
            case FileSync.Decision.Reload(var text):
                _tabs[index] = _tabs[index] with { State = new DocumentState.Ok() };
                // Unsaved edits are never replaced: the next Save overwrites the other app's change.
                if (_unsaved.Contains(id)) break;
                Reload?.Invoke(id, text);
                break;
            case FileSync.Decision.Missing:
                // A file that was never loaded stays unavailable: there is no text to keep.
                if (before is DocumentState.Ok) _tabs[index] = _tabs[index] with { State = new DocumentState.Missing() };
                break;
            case FileSync.Decision.Unavailable(var reason):
                _tabs[index] = _tabs[index] with { State = new DocumentState.Unavailable(reason) };
                break;
        }
        if (Find(id) is { } now && HasEditor(before) != HasEditor(now.State)) EditorChange?.Invoke(id);
        NotifyChanged();
    }

    private static bool HasEditor(DocumentState state) => state is DocumentState.Ok or DocumentState.Missing;

    /// <summary>The same file through a symlink at the path, for spotting a file that is already open.</summary>
    private static string ResolvedPath(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>Appends an untitled tab with the smallest free "Untitled N". <paramref name="text"/> null: still being read.</summary>
    private void InsertUntitled(Document document, string? text)
    {
        var used = _untitledNumbers.Values.ToHashSet();
        var number = 1;
        while (used.Contains(number)) number++;
        _untitledNumbers[document.Id] = number;
        _tabs.Add(document);
        if (text is not null) _texts[document.Id] = text;
        UpdateTitle(_tabs.Count - 1);
    }

    /// <summary>An untitled tab's title: its custom one (Rename), else "Untitled N", whatever its text.</summary>
    private void UpdateTitle(int index)
    {
        var tab = _tabs[index];
        var title = tab.CustomTitle ?? $"Untitled {_untitledNumbers.GetValueOrDefault(tab.Id, 1)}";
        if (tab.Title != title) _tabs[index] = tab with { Title = title };
    }

    private int PinnedCount => _tabs.Count(tab => tab.Pinned);

    private void SetTabs(IReadOnlyList<Document> tabs)
    {
        var copy = tabs.ToList();
        _tabs.Clear();
        _tabs.AddRange(copy);
    }

    private void NotifyChanged() => Changed?.Invoke();

    public void Dispose()
    {
        _pendingSave?.Dispose();
        _pendingSave = null;
        _watcher.Dispose();
    }
}
