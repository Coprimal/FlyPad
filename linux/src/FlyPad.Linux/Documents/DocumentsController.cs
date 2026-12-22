// The tabs on the GLib main loop: Core's TabStore (session, texts, drafts, watcher) driven together with the editor host.
// Windows: windows/src/FlyPad.App/Panel/PanelEditorModel.cs; mac: PanelEditorModel in App/Panel/PanelRootView.swift.
using System.Diagnostics;
using System.Globalization;
using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;
using FlyPad.Core.Explorer;
using FlyPad.Core.Search;
using FlyPad.Linux.Core.Panel;
using FlyPad.Linux.Editor;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Documents;

/// <summary>The answer to "Save changes?" when a file tab with unsaved changes closes.</summary>
internal enum CloseAnswer { Save, DontSave, Cancel }

/// <summary>
/// The tabs (<see cref="TabStore"/>), which of them the page shows, and the host's lifecycle around panel shows. A show or
/// a tab switch makes the active tab pending at once (a switch also shows the placeholder in the same frame); the tab is
/// ready on the bridge's <c>ready</c>, or at once when <c>activate</c> finds its editor live. A tab that gets no editor
/// (unreadable file) is done at once and the card says why. Host calls run one after another (<see cref="Enqueue"/>), so
/// a late answer for one switch never shows over a newer one. UI thread only.
/// <para>
/// Hooks for the shortcuts, the save dialogs and drops: <see cref="NewTab"/>, <see cref="CloseActive"/>,
/// <see cref="ReopenClosedTab"/>, <see cref="SelectNumber"/>, <see cref="SelectAdjacent"/>, <see cref="ToggleWrap"/>,
/// <see cref="SaveActive"/>, <see cref="Open"/>, <see cref="HandleShortcut"/>, <see cref="PickSavePath"/>.
/// </para>
/// </summary>
internal sealed class DocumentsController
{
    private readonly EditorHost _host;
    private readonly SettingsService _settings;
    private readonly SessionStore _sessions;
    /// <summary>Tabs whose "Save changes?" dialog is up.</summary>
    private readonly HashSet<Guid> _confirmingClose = [];
    /// <summary>The last queued host step; the next one starts after it.</summary>
    private Task _tail = Task.CompletedTask;
    private TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _saveDialogOpen;
    private bool _folderDialogOpen;
    /// <summary>The flush of the last preview a new one replaced (the debug commands wait for it).</summary>
    private Task _previewFlush = Task.CompletedTask;
    /// <summary>The tab a show or a switch waits for.</summary>
    private Guid? _pendingTab;
    private bool _focusOnReady;
    private long? _shownAt;
    /// <summary>The click (or show) that started the wait, and when its placeholder was painted: the timings in the log.</summary>
    private long? _switchStartedAt;
    private long? _placeholderShownAt;
    private bool _wrap;
    /// <summary>The search match to select once its tab is ready (<see cref="RevealWhenReady"/>); the latest one wins.</summary>
    private (Guid Id, TextSearch.LineMatch Match, bool Focus)? _pendingReveal;
    /// <summary>Completes (with the page's answer, false when dropped) once the pending reveal ran or was dropped.</summary>
    private TaskCompletionSource<bool>? _revealDone;

    public DocumentsController(EditorHost host, SettingsService settings, SessionStore sessions)
    {
        _host = host;
        _settings = settings;
        _sessions = sessions;
        Store = new TabStore(sessions, Ui.Post, (delay, action) => Ui.After(delay, action), ShellActions.MoveToTrash,
            () => _settings.Current.DefaultMarkdownMode);
        // Created after the store's restore: it reads the saved sidebar, so Visible and Width are right from now on.
        Explorer = new ExplorerController(Store, Ui.Post, (delay, action) => Ui.After(delay, action), ShellActions.MoveToTrash,
            (path, focus) => OpenPreview(path, focus), OpenPermanent, Relocate, AnswerDelete);
        Explorer.Failed += ShellActions.Beep;
        // Attaches itself to the Explorer, which clears it when the folder changes and runs it when its view shows.
        Search = new SearchController(Explorer, Ui.Post, (delay, action) => Ui.After(delay, action), OpenSearchMatch);
        Explorer.SidebarChanged += () => SidebarChanged?.Invoke();
        _wrap = settings.Current.WordWrap;

        host.PageLoaded += PageLoaded;
        host.PageReset += PageReset;
        host.ViewReleasing += _ => ViewReleased();
        host.Flushed += ApplyEdits;
        host.Bridge.Ready += TabReady;
        // The page is untrusted: TabStore.Apply drops an edit for a tab it does not own, or with a stale rev.
        host.Bridge.Changed += OnChanged;
        Store.Reload += Reload;
        Store.EditorChange += EditorChanged;
        Store.Changed += NotifyChanged;
        settings.Changed += SettingsChanged;
    }

    public TabStore Store { get; }

    public EditorHost Host => _host;

    /// <summary>The Explorer sidebar: its tree, and its visibility, width and view.</summary>
    public ExplorerController Explorer { get; }

    /// <summary>The sidebar's search in the Explorer's open folder.</summary>
    public SearchController Search { get; }

    /// <summary>The latest search match reveal: true once the page selected it; false when it was dropped or failed.</summary>
    public Task<bool> RevealTask => _revealDone?.Task ?? Task.FromResult(false);

    /// <summary>The sidebar showed or hid (toggle, Open Folder, Close Folder): the panel renders it again (its frame stays).
    /// Never for a divider drag.</summary>
    public event Action? SidebarChanged;

    /// <summary>The folder dialog: the folder chosen, or null when cancelled.</summary>
    public Func<Task<string?>>? PickFolder { get; set; }

    /// <summary>"Delete?" for an Explorer entry (path, is a folder): true to move it to the trash. Without it nothing is deleted.</summary>
    public Func<string, bool, Task<bool>>? ConfirmDelete { get; set; }

    /// <summary>Wrap for Source mode and code tabs: the "Wrap long lines" setting, which the toolbar toggle also writes.</summary>
    public bool Wrap => _wrap;

    /// <summary>The active tab's editor shows its content; the placeholder shows until then.</summary>
    public bool IsContentReady { get; private set; }

    /// <summary>Between <see cref="PanelWillShow"/> and <see cref="PanelDidHide"/>.</summary>
    public bool IsPanelShown { get; private set; }

    /// <summary>The tab whose title is being edited in the tab row (Rename...).</summary>
    public Guid? RenamingId { get; private set; }

    /// <summary>Bumped by every wait for the active tab: a new placeholder (its spinner delay restarts) each time.</summary>
    public int WaitGeneration { get; private set; }

    /// <summary>The model or the store changed: the panel renders again.</summary>
    public event Action? Changed;

    /// <summary>A rename ended or started (the tab row focuses its field / the panel gets the keyboard back).</summary>
    public event Action? RenameChanged;

    /// <summary>The panel window is the active window (the editor may take the keyboard).</summary>
    public Func<bool> IsWindowActive { get; set; } = () => false;

    /// <summary>The page theme for the current color scheme.</summary>
    public Func<EditorTheme> PageTheme { get; set; } = () => EditorTheme.Dark;

    /// <summary>"Save changes?" for a file tab (one dialog at a time). Without it a close with unsaved changes keeps the tab.</summary>
    public Func<Document, Task<CloseAnswer>>? AskSaveChanges { get; set; }

    /// <summary>The save dialog for a tab: the path chosen, or null when cancelled (Phase 7.5).</summary>
    public Func<Document, EditorTabKind, Task<string?>>? PickSavePath { get; set; }

    /// <summary>The save dialog is up.</summary>
    public bool IsSaveDialogOpen => _saveDialogOpen;

    public bool IsSettingsActive => Store.ActiveDocument?.Kind == DocumentKind.Settings;

    /// <summary>WYSIWYG or Source for a Markdown tab; null for a code tab or a tab without an editor.</summary>
    public EditorMode? ActiveMode =>
        Store.ActiveDocument is { } document && TabStore.EditorKind(document) == EditorTabKind.Markdown
            ? document.Mode == EditorMode.Source ? EditorMode.Source : EditorMode.Wysiwyg
            : null;

    /// <summary>Why the active tab has no editor, shown on the card; null when it has one.</summary>
    public string? UnavailableMessage => PanelText.UnavailableMessage(Store.ActiveDocument?.State);

    public static string TabId(Guid id) => id.ToString("D").ToUpperInvariant();

    // ---- Panel lifecycle ---------------------------------------------------------------------------------------

    /// <summary>The panel is on screen with its first frame painted (the view exists). <paramref name="focus"/>: give the editor the keyboard once ready.</summary>
    public void PanelWillShow(bool focus)
    {
        _shownAt = Stopwatch.GetTimestamp();
        IsPanelShown = true;
        _focusOnReady = focus;
        if (!_host.IsPageLoaded && _loaded.Task.IsCompleted) _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // A live editor keeps its content up while `activate` answers; else PageLoaded opens the tab.
        BeginWait(resetContent: false);
    }

    public void PanelDidHide()
    {
        CancelRename();
        IsPanelShown = false;
        _focusOnReady = false;
        NotifyChanged();
    }

    /// <summary>The page is loaded and every host step queued so far ran (the debug commands return after it).</summary>
    public async Task WhenSettledAsync()
    {
        if (IsPanelShown && !_host.IsPageLoaded) await _loaded.Task;
        await _tail;
    }

    // ---- Tabs --------------------------------------------------------------------------------------------------

    public void NewTab()
    {
        CancelRename();
        Store.NewTab();
        ActiveTabChanged();
    }

    public void Select(Guid id)
    {
        CancelRename();
        if (id == Store.ActiveId) return;
        Store.Select(id);
        ActiveTabChanged();
    }

    /// <summary>Shows the Settings tab: the open one, else a new one.</summary>
    public void OpenSettings()
    {
        var previous = Store.ActiveId;
        Store.OpenSettings();
        if (Store.ActiveId != previous) ActiveTabChanged();
    }

    /// <summary>
    /// Dropped files and command-line paths, in order: each gets its tab (or its open tab), the last one is shown. New tabs
    /// open from <paramref name="index"/> on (dropped on the tab row), else at the end. The tab and its placeholder show at
    /// once; the file is read off the UI thread. A folder opens in the Explorer instead (the first one).
    /// </summary>
    public void Open(IReadOnlyList<string> paths, int? index = null)
    {
        CancelRename();
        bool[] folders = [.. paths.Select(Directory.Exists)];
        if (paths.Where((_, i) => folders[i]).FirstOrDefault() is { } folder) Explorer.OpenFolder(folder);
        var previous = Store.ActiveId;
        var next = index;
        foreach (var path in paths.Where((_, i) => !folders[i]))
        {
            var count = Store.Tabs.Count;
            var id = Store.Open(path, next);
            // A new tab: the next one goes right after it.
            if (next is not null && Store.Tabs.Count > count) next = Store.IndexOf(id) + 1;
        }
        if (Store.ActiveId != previous) ActiveTabChanged();
    }

    /// <summary>Ctrl+1 to Ctrl+8 select that tab, Ctrl+9 the last one.</summary>
    public void SelectNumber(int number)
    {
        if (TabNavigation.IndexForNumber(number, Store.Tabs.Count) is { } index) Select(Store.Tabs[index].Id);
    }

    /// <summary>Ctrl+Tab (<paramref name="offset"/> 1) and Ctrl+Shift+Tab (-1), wrapping around.</summary>
    public void SelectAdjacent(int offset)
    {
        if (Store.ActiveId is not { } active || Store.IndexOf(active) is not { } current) return;
        if (TabNavigation.Adjacent(current, offset, Store.Tabs.Count) is { } index) Select(Store.Tabs[index].Id);
    }

    /// <summary>A tab dragged in the tab row to <paramref name="index"/>; the store keeps it inside its group.</summary>
    public void MoveTab(Guid id, int index)
    {
        var from = Store.IndexOf(id);
        if (Store.Move(id, index)) Log.Event("tab moved", ("from", from), ("to", Store.IndexOf(id)));
        else NotifyChanged();
    }

    /// <summary>
    /// Closes the tab. A real file's tab first takes its editor's unsent edit and, when it has unsaved changes, asks Save /
    /// Don't Save / Cancel; the others close at once. A pinned tab is never closed (beep).
    /// </summary>
    public async Task CloseAsync(Guid id)
    {
        CancelRename();
        if (Store.Find(id) is not { } document) return;
        if (document.Pinned)
        {
            Log.Event("close refused pinned");
            ShellActions.Beep();
            return;
        }
        if (document is not { Kind: DocumentKind.File, State: DocumentState.Ok })
        {
            PerformClose(id);
            return;
        }
        foreach (var edit in await _host.FlushAsync(TabId(id))) Store.Apply(edit);
        await Store.SettledAsync();
        if (Store.Find(id) is null) return;
        if (Store.Unsaved.Contains(id)) await ConfirmCloseAsync(id);
        else PerformClose(id);
    }

    public void Close(Guid id) => Forget(CloseAsync(id), "close");

    public void CloseActive()
    {
        if (Store.ActiveId is { } id) Close(id);
    }

    /// <summary>"Save changes?" for a real file's tab with unsaved changes: Save writes the file, then closes (only when the
    /// write worked); Don't Save closes and drops the changes; Cancel keeps the tab.</summary>
    private async Task ConfirmCloseAsync(Guid id)
    {
        if (AskSaveChanges is null || Store.Find(id) is not { } document || !_confirmingClose.Add(id)) return;
        Log.Event("close confirm shown");
        CloseAnswer answer;
        try
        {
            answer = await AskSaveChanges(document);
        }
        finally
        {
            _confirmingClose.Remove(id);
        }
        switch (answer)
        {
            case CloseAnswer.Save:
                SaveFile(id, ok =>
                {
                    if (ok) PerformClose(id);
                });
                break;
            case CloseAnswer.DontSave:
                PerformClose(id);
                break;
            default:
                Log.Event("close cancelled");
                break;
        }
    }

    /// <summary>
    /// Removes the tab at once, then takes its unsent edit (flush), so it is written before the store trashes or deletes an
    /// untitled tab's file, and closes its editor. The Settings tab has no editor: it is just removed.
    /// <paramref name="remember"/> false (a replaced preview) keeps it out of Reopen Closed Tab.
    /// </summary>
    private void PerformClose(Guid id, bool remember = true)
    {
        if (Store.Find(id) is not { } document) return;
        var previous = Store.ActiveId;
        Store.Close(id);
        if (document.Kind == DocumentKind.Settings)
        {
            Store.FinishClose(id, remember);
        }
        else
        {
            var tabId = TabId(id);
            Enqueue(async () =>
            {
                foreach (var edit in await _host.FlushAsync(tabId)) Store.Apply(edit);
                Store.FinishClose(id, remember);
                await _host.CloseAsync(tabId);
            });
        }
        if (Store.ActiveId != previous) ActiveTabChanged();
    }

    /// <summary>DEBUGCMD closeTab: closes the tab without asking, whatever it holds (a dialog would hold the batch).</summary>
    public Task CloseWithoutAskingAsync(Guid id)
    {
        CancelRename();
        PerformClose(id);
        return WhenSettledAsync();
    }

    /// <summary>Quit: takes every live tab's unsent edit, finishes the closes still waiting, saves the session and completes
    /// once every write ran. Never asks: drafts bring unsaved edits back.</summary>
    public async Task FlushForQuitAsync()
    {
        foreach (var edit in await _host.FlushAsync()) Store.Apply(edit);
        Store.FinishPendingCloses();
        Store.SaveNow();
        await Store.SettledAsync();
    }

    /// <summary>Ctrl+S: the save dialog for an untitled tab or a missing file's tab (saved as a new file); a real file's tab
    /// writes its file.</summary>
    public void SaveActive()
    {
        if (Store.ActiveDocument is not { } document) return;
        switch (document.Kind)
        {
            case DocumentKind.Scratch:
                SaveAs(document.Id);
                break;
            case DocumentKind.File:
                if (document.State is DocumentState.Missing) SaveAs(document.Id);
                else SaveFile(document.Id);
                break;
        }
    }

    /// <summary>Writes a real file's tab to its file (Ctrl+S, Save in the close dialog), after taking its editor's last edit;
    /// a beep when it cannot be written. <paramref name="done"/>(true) when the disk holds the text.</summary>
    public void SaveFile(Guid id, Action<bool>? done = null)
    {
        CancelRename();
        var tabId = TabId(id);
        Enqueue(async () =>
        {
            foreach (var edit in await _host.FlushAsync(tabId)) Store.Apply(edit);
            var ok = false;
            if (Store.Find(id) is { Kind: DocumentKind.File, State: DocumentState.Ok })
            {
                await Store.TextAsync(id);
                await Store.SettledAsync();
                if (Store.Unsaved.Contains(id))
                {
                    var saved = new TaskCompletionSource<bool>();
                    Store.SaveFile(id, saved.SetResult);
                    ok = await saved.Task;
                }
                else
                {
                    ok = true;
                }
            }
            if (!ok)
            {
                Log.Event("save failed", ("tab", TabId(id)));
                ShellActions.Beep();
            }
            done?.Invoke(ok);
        });
    }

    /// <summary>Ctrl+Shift+T: the last closed tab back, after every close queued before it, so the tab just closed is the one
    /// that comes back, with its last edit. A beep when none is left.</summary>
    public void ReopenClosedTab()
    {
        CancelRename();
        Enqueue(() =>
        {
            var previous = Store.ActiveId;
            if (Store.ReopenClosed() is null)
            {
                ShellActions.Beep();
                return Task.CompletedTask;
            }
            if (Store.ActiveId != previous) ActiveTabChanged();
            return Task.CompletedTask;
        });
    }

    /// <summary>Whether Close Others would close anything: another tab that is not pinned.</summary>
    public bool CanCloseOthers(Guid id) => Store.Tabs.Any(tab => tab.Id != id && !tab.Pinned);

    /// <summary>Shows the tab and closes every other one that is not pinned, each through <see cref="Close"/>.</summary>
    public void CloseOthers(Guid id)
    {
        List<Guid> others = [.. Store.Tabs.Where(tab => tab.Id != id && !tab.Pinned).Select(tab => tab.Id)];
        if (others.Count == 0 || Store.Find(id) is null) return;
        Select(id);
        Log.Event("close others", ("count", others.Count));
        foreach (var other in others) Close(other);
    }

    // ---- Tab menu ----------------------------------------------------------------------------------------------

    public void SetPinned(Guid id, bool pinned) => Store.SetPinned(id, pinned);

    /// <summary>Rename...: the tab's title turns into a text field (<see cref="CommitRename"/> / <see cref="CancelRename"/>).</summary>
    public void BeginRename(Guid id)
    {
        if (Store.Find(id) is not ({ Kind: DocumentKind.Scratch } or { Kind: DocumentKind.File, State: DocumentState.Ok })) return;
        RenamingId = id;
        Log.Event("rename started");
        RenameChanged?.Invoke();
        NotifyChanged();
    }

    /// <summary>Ends a rename without a change (Esc, the field losing the keyboard, another tab action). True when one ran.</summary>
    public bool CancelRename()
    {
        if (RenamingId is null) return false;
        RenamingId = null;
        Log.Event("rename cancelled");
        RenameChanged?.Invoke();
        FocusEditorAfterRename();
        NotifyChanged();
        return true;
    }

    /// <summary>Enter in the rename field: an untitled tab takes <paramref name="name"/> as its title (empty: the automatic
    /// one back); a real file is renamed on disk in its folder, and the tab follows it. A refused name beeps.</summary>
    public void CommitRename(Guid id, string name)
    {
        if (RenamingId != id) return;
        RenamingId = null;
        RenameChanged?.Invoke();
        FocusEditorAfterRename();
        NotifyChanged();
        if (Store.Find(id) is not { } document) return;
        switch (document.Kind)
        {
            case DocumentKind.Scratch:
                // Enter on the unchanged automatic title keeps it automatic.
                if (document.CustomTitle is null && string.Equals(name.Trim(), document.Title, StringComparison.Ordinal)) return;
                Store.SetCustomTitle(id, name);
                break;
            case DocumentKind.File:
                Store.RenameFile(id, name, ok =>
                {
                    if (!ok)
                    {
                        Log.Event("rename refused");
                        ShellActions.Beep();
                        return;
                    }
                    Enqueue(() => RefreshEditorAsync(id, document));
                });
                break;
        }
    }

    private void FocusEditorAfterRename()
    {
        if (!IsContentReady || IsSettingsActive || !IsWindowActive()) return;
        _ = _host.FocusAsync();
    }

    /// <summary>Save... (an untitled tab) and Save As... (any tab with an editor): the save dialog, named after the tab.</summary>
    public async void SaveAs(Guid id)
    {
        CancelRename();
        if (PickSavePath is null || Store.Find(id) is not { } document || TabStore.EditorKind(document) is not { } kind) return;
        if (_saveDialogOpen)
        {
            Log.Event("save dialog already open");
            return;
        }
        _saveDialogOpen = true;
        Log.Event("save dialog shown");
        string? path;
        try
        {
            path = await PickSavePath(document, kind);
        }
        catch (Exception error)
        {
            Log.Event("save dialog failed", ("error", error.GetType().Name));
            path = null;
        }
        finally
        {
            _saveDialogOpen = false;
        }
        if (path is null)
        {
            Log.Event("save cancelled");
            return;
        }
        Save(id, path);
    }

    /// <summary>The save dialog's OK: the editor's last edit is taken first, then the text is written to <paramref name="path"/>
    /// and the tab becomes that file's. Refused (beep) when another tab has that file open.</summary>
    private void Save(Guid id, string path)
    {
        if (Store.TabOpeningFile(path, id) is not null)
        {
            Log.Event("save refused: file open in another tab");
            ShellActions.Beep();
            return;
        }
        var tabId = TabId(id);
        Enqueue(async () =>
        {
            foreach (var edit in await _host.FlushAsync(tabId)) Store.Apply(edit);
            if (Store.Find(id) is not { } before) return;
            var text = await Store.TextAsync(id);
            var saved = new TaskCompletionSource<bool>();
            Store.SaveAs(id, path, text, saved.SetResult);
            if (!await saved.Task)
            {
                ShellActions.Beep();
                return;
            }
            await RefreshEditorAsync(id, before);
        });
    }

    /// <summary>The tab got another file (Rename, Save, Save As): when its editor kind changed, or a code tab's file name (the
    /// language comes from it), the page's editor is closed after its last edit was taken, and the tab opens again with the
    /// new options when it is the active one. Runs inside the host queue.</summary>
    private async Task RefreshEditorAsync(Guid id, Document before)
    {
        if (Store.Find(id) is not { } after) return;
        var kind = TabStore.EditorKind(after);
        var renamed = !string.Equals(Path.GetFileName(before.Path), Path.GetFileName(after.Path), StringComparison.Ordinal);
        if (kind == TabStore.EditorKind(before) && !(kind == EditorTabKind.Code && renamed)) return;
        var tabId = TabId(id);
        foreach (var edit in await _host.FlushAsync(tabId)) Store.Apply(edit);
        await _host.CloseAsync(tabId);
        Log.Event("editor reopened", ("tab", tabId), ("kind", kind?.ToString() ?? "none"));
        if (Store.ActiveId == id) ActiveTabChanged();
    }

    public void CopyPath(Guid id)
    {
        if (Store.Find(id)?.Path is not { } path) return;
        ShellActions.CopyText(path);
    }

    /// <summary>Copy Relative Path: from the file's git repository root, else "~/...", else absolute. The <c>.git</c> lookup runs
    /// off the UI thread and never throws.</summary>
    public async void CopyRelativePath(Guid id)
    {
        if (Store.Find(id)?.Path is not { } path) return;
        ShellActions.CopyText(await DisplayPathAsync(path));
    }

    /// <summary>Show in Files: the file manager with the file selected.</summary>
    public void ShowInFiles(Guid id)
    {
        if (Store.Find(id)?.Path is { } path) ShellActions.ShowInFiles(path);
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static async Task<string> DisplayPathAsync(string path)
    {
        try
        {
            return await Task.Run(() => RelativePath.Display(path, Home, Exists));
        }
        catch (Exception)
        {
            return PanelText.ToolbarPath(path, Home);
        }

        static bool Exists(string candidate)
        {
            try
            {
                return File.Exists(candidate) || Directory.Exists(candidate);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // ---- Explorer -----------------------------------------------------------------------------------------------

    /// <summary>
    /// An Explorer single click (<paramref name="focus"/> false) or keyboard open (true). The file's open tab (the preview
    /// itself included: a re-click, or the single click of a double click) is only selected, and nothing is replaced or
    /// closed. Else a new preview tab takes the place of the current preview (<see cref="TabOrder.PreviewSlot"/>), or goes
    /// at the end; it and its placeholder show in this frame. The replaced preview is flushed after that
    /// (<see cref="FinishReplacingAsync"/>). <paramref name="focus"/>: the editor takes the keyboard once ready; else it stays
    /// where it is (the tree). Returns the tab shown.
    /// </summary>
    public Guid OpenPreview(string path, bool focus)
    {
        path = Path.GetFullPath(path);
        if (Store.TabOpeningFile(path, Guid.Empty) is { } existing)
        {
            if (existing != Store.ActiveId)
            {
                CancelRename();
                Store.Select(existing);
                ActiveTabChanged(focus);
            }
            else if (focus)
            {
                FocusWhenReady(existing);
            }
            return existing;
        }
        CancelRename();
        Guid? replaced = TabOrder.PreviewSlot(Store.Tabs, Store.Unsaved, Store.PreviewsBeingReplaced) is { } slot
            ? Store.Tabs[slot].Id
            : null;
        if (replaced is { } old) Store.PreviewsBeingReplaced.Add(old);
        var id = Store.InsertPreview(path, replaced);
        Log.Event("preview opened", ("tab", TabId(id)), ("replacing", replaced is { } r ? TabId(r) : "none"));
        ActiveTabChanged(focus);
        if (replaced is { } previous) _previewFlush = FinishReplacingAsync(previous);
        return id;
    }

    /// <summary>An Explorer double click or Enter: the file's open tab is selected, else it opens at the end (never in the
    /// preview's place); either way it becomes permanent. <paramref name="focus"/>: the editor takes the keyboard.</summary>
    public void OpenPermanent(string path, bool focus)
    {
        var previous = Store.ActiveId;
        var id = Store.Open(path);
        Store.MakePermanent(id);
        if (Store.ActiveId != previous)
        {
            CancelRename();
            ActiveTabChanged(focus);
        }
        else if (focus)
        {
            FocusWhenReady(id);
        }
    }

    /// <summary>
    /// A search result (SearchController's openAt): a single click (<paramref name="permanent"/> false) opens the file as the
    /// preview tab with the keyboard kept in the results; a double click or Enter opens it as a permanent tab with the
    /// keyboard in the editor. The tab and its placeholder show in this frame (the file is read off the UI thread); the
    /// match is selected once the tab is ready (<see cref="RevealWhenReady"/>).
    /// </summary>
    private void OpenSearchMatch(string path, TextSearch.LineMatch match, bool permanent)
    {
        Guid id;
        if (permanent)
        {
            OpenPermanent(path, focus: true);
            if (Store.ActiveId is not { } active) return;
            id = active;
        }
        else
        {
            id = OpenPreview(path, focus: false);
        }
        RevealWhenReady(id, match, focus: permanent);
    }

    /// <summary>
    /// Once the tab is ready (now when it already shows its content), the page selects the match and scrolls to it; with
    /// <paramref name="focus"/> false the editor does not take the keyboard (the page draws the match without it). Nothing
    /// when another tab became active meanwhile or the tab got no editor. The latest call wins.
    /// </summary>
    private void RevealWhenReady(Guid id, TextSearch.LineMatch match, bool focus)
    {
        DropReveal();
        _pendingReveal = (id, match, focus);
        _revealDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (id == Store.ActiveId && IsContentReady && _pendingTab is null) RevealPending();
        // The tab shows without an editor (the file became too big or not UTF-8): nothing to reveal, now or later.
        else if (id == Store.ActiveId && Store.ActiveDocument is { } document && TabStore.EditorKind(document) is null) DropReveal();
    }

    /// <summary>The pending reveal, after the host steps already queued (the tab's activate or open), if its tab is still the one shown.</summary>
    private void RevealPending()
    {
        if (_pendingReveal is not { } reveal || _revealDone is not { } done) return;
        _pendingReveal = null;
        if (reveal.Id != Store.ActiveId)
        {
            done.TrySetResult(false);
            return;
        }
        Enqueue(async () =>
        {
            var revealed = false;
            try
            {
                if (reveal.Id != Store.ActiveId || !IsContentReady) return;
                var match = reveal.Match;
                revealed = await _host.RevealMatchAsync(TabId(reveal.Id), match.Line, match.From, match.To, reveal.Focus);
                Log.Event("search reveal", ("tabId", TabId(reveal.Id)), ("line", match.Line), ("from", match.From), ("to", match.To),
                    ("focus", reveal.Focus ? "true" : "false"), ("ok", revealed ? "true" : "false"));
            }
            finally
            {
                done.TrySetResult(revealed);
            }
        });
    }

    /// <summary>A pending reveal that will never run (another tab shows, or its tab got no editor) is dropped.</summary>
    private void DropReveal()
    {
        _pendingReveal = null;
        _revealDone?.TrySetResult(false);
    }

    /// <summary>
    /// The preview a new one replaced: its editor is flushed outside the host queue, as <see cref="CloseAsync"/> does, so
    /// this never waits behind the new tab's read. An edit that landed (or a pin, or the tab shown again meanwhile) keeps it
    /// as a normal tab; else it closes the usual way without going to Reopen Closed Tab. Either way it leaves
    /// <see cref="TabStore.PreviewsBeingReplaced"/>. Never throws.
    /// </summary>
    private async Task FinishReplacingAsync(Guid id)
    {
        try
        {
            try
            {
                foreach (var edit in await _host.FlushAsync(TabId(id))) Store.Apply(edit);
            }
            finally
            {
                Store.PreviewsBeingReplaced.Remove(id);
            }
            if (Store.Find(id) is not { } document) return;
            if (!document.Preview || document.Pinned || Store.Unsaved.Contains(id) || Store.ActiveId == id)
            {
                Store.MakePermanent(id);
                Log.Event("preview kept", ("tab", TabId(id)));
            }
            else
            {
                Log.Event("preview replaced", ("tab", TabId(id)));
                PerformClose(id, remember: false);
            }
        }
        catch (Exception error)
        {
            Log.Event("preview replace failed", ("error", error.GetType().Name));
        }
    }

    /// <summary>The active tab's editor takes the keyboard: now when it shows its content, else once it is ready.</summary>
    private void FocusWhenReady(Guid id)
    {
        if (id != Store.ActiveId || !IsWindowActive()) return;
        if (IsContentReady) _ = _host.FocusAsync();
        else if (_pendingTab == id) _focusOnReady = true;
    }

    /// <summary>A double click on a tab: a preview tab becomes a normal one.</summary>
    public void MakePermanent(Guid id) => Store.MakePermanent(id);

    /// <summary>
    /// Rename or move of a file or folder in the Explorer (<see cref="TabStore.Relocate"/>). On success the tab of the moved
    /// file itself becomes permanent and each re-pathed tab's editor is refreshed (its kind or language may change with the
    /// name). <paramref name="done"/> gets the store's result.
    /// </summary>
    public void Relocate(string from, string to, Action<bool> done)
    {
        List<Document> before = [.. Store.Tabs];
        Store.Relocate(from, to, ok =>
        {
            if (ok)
            {
                foreach (var document in before)
                {
                    if (string.Equals(document.Path, from, StringComparison.Ordinal)) Store.MakePermanent(document.Id);
                }
                List<Document> moved = [.. before.Where(document =>
                    Store.Find(document.Id) is { } after && !string.Equals(after.Path, document.Path, StringComparison.Ordinal))];
                if (moved.Count > 0)
                {
                    Enqueue(async () =>
                    {
                        foreach (var document in moved) await RefreshEditorAsync(document.Id, document);
                    });
                }
            }
            done(ok);
        });
    }

    /// <summary>Open Folder... (Ctrl+Shift+O, the Explorer's "..." menu and empty state): the folder dialog; the chosen
    /// folder opens in the Explorer. One dialog at a time.</summary>
    public async void ChooseFolder()
    {
        CancelRename();
        if (PickFolder is null) return;
        if (_folderDialogOpen)
        {
            Log.Event("open folder dialog already open");
            return;
        }
        _folderDialogOpen = true;
        Log.Event("open folder dialog shown");
        string? path;
        try
        {
            path = await PickFolder();
        }
        catch (Exception error)
        {
            Log.Event("open folder dialog failed", ("error", error.GetType().Name));
            path = null;
        }
        finally
        {
            _folderDialogOpen = false;
        }
        if (path is null)
        {
            Log.Event("open folder cancelled");
            return;
        }
        Explorer.OpenFolder(path);
    }

    /// <summary>The Explorer's delete confirmation, answered on the UI thread (no dialog: not deleted).</summary>
    private async void AnswerDelete(string path, bool isDirectory, Action<bool> answer)
    {
        var confirmed = false;
        try
        {
            if (ConfirmDelete is { } ask) confirmed = await ask(path, isDirectory);
        }
        catch (Exception error)
        {
            Log.Event("delete confirm failed", ("error", error.GetType().Name));
        }
        answer(confirmed);
    }

    // ---- Toolbar -----------------------------------------------------------------------------------------------

    /// <summary>Switches the active Markdown tab's view, after taking its unsent edit. The store changes at once; the page
    /// follows, then the new editor gets the keyboard.</summary>
    public void SetMode(EditorMode mode)
    {
        if (Store.ActiveId is not { } id || ActiveMode is not { } current || current == mode) return;
        Store.SetMode(id, mode);
        var tabId = TabId(id);
        Enqueue(async () =>
        {
            foreach (var edit in await _host.FlushAsync(tabId)) Store.Apply(edit);
            var switched = await _host.SetModeAsync(tabId, mode);
            if (switched && Store.ActiveId == id && IsWindowActive()) await _host.FocusAsync();
        });
    }

    /// <summary>The active Markdown tab's headings, read from its live editor (empty while it has none).</summary>
    public async Task<List<EditorHeading>> HeadingsAsync()
    {
        if (ActiveMode is null || Store.ActiveId is not { } id) return [];
        return await _host.HeadingsAsync(TabId(id));
    }

    /// <summary>Puts the caret at the active tab's <paramref name="index"/>-th heading and scrolls to it.</summary>
    public async void JumpToHeading(int index)
    {
        if (Store.ActiveId is not { } id) return;
        try
        {
            var moved = await _host.ScrollToHeadingAsync(TabId(id), index);
            Log.Event("toc jump", ("index", index), ("ok", moved));
        }
        catch (Exception error)
        {
            Log.Event("toc jump failed", ("error", error.GetType().Name));
        }
    }

    /// <summary>Wrap applies to Source mode and code tabs (WYSIWYG code blocks have their own toggle). True when it toggled.</summary>
    public bool ToggleWrap()
    {
        if (!PanelText.WrapEnabled(ActiveMode, IsSettingsActive)) return false;
        SetWrap(!_wrap);
        return true;
    }

    /// <summary>Sets "Wrap long lines" (the toolbar toggle and the Settings switch): saved, sent to the editor, the toolbar follows.</summary>
    public void SetWrap(bool on) => _settings.Update(settings => settings with { WordWrap = on });

    private void SettingsChanged()
    {
        if (_wrap == _settings.Current.WordWrap) return;
        _wrap = _settings.Current.WordWrap;
        Log.Event("wrap", ("on", _wrap));
        _ = _host.SetWrapAsync(_wrap);
        NotifyChanged();
    }

    /// <summary>The color scheme changed: the page follows.</summary>
    public void ThemeChanged() => Enqueue(async () => await _host.SetThemeAsync(PageTheme()));

    // ---- Shortcuts ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A tab shortcut: Ctrl+T, Ctrl+Shift+T, Ctrl+W, Ctrl+S, Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+1-9, Alt+Z, Ctrl+Shift+E (toggle
    /// the sidebar; on Search: the Explorer), Ctrl+Shift+F (the sidebar on Search, the query focused with its text selected),
    /// Ctrl+Shift+O (Open Folder...). <paramref name="key"/> is <c>t</c>, <c>w</c>, <c>s</c>, <c>tab</c>, <c>z</c>, <c>e</c>,
    /// <c>f</c>, <c>o</c> or a digit. True when it was one.
    /// </summary>
    public bool HandleShortcut(string key, bool ctrl, bool shift, bool alt)
    {
        switch (key)
        {
            case "tab" when ctrl && !alt:
                SelectAdjacent(shift ? -1 : 1);
                return true;
            case "t" when ctrl && shift && !alt:
                ReopenClosedTab();
                return true;
            case "t" when ctrl && !shift && !alt:
                NewTab();
                return true;
            case "w" when ctrl && !shift && !alt:
                CloseActive();
                return true;
            case "s" when ctrl && !shift && !alt:
                SaveActive();
                return true;
            case "z" when alt && !ctrl && !shift:
                return ToggleWrap();
            case "e" when ctrl && shift && !alt:
                Explorer.ToggleSidebar();
                return true;
            case "f" when ctrl && shift && !alt:
                // The Search view's query field takes the keyboard with its text selected (SearchView, after this update).
                Explorer.ShowSearch();
                return true;
            case "o" when ctrl && shift && !alt:
                ChooseFolder();
                return true;
            case [>= '1' and <= '9'] when ctrl && !shift && !alt:
                SelectNumber(key[0] - '0');
                return true;
            default:
                return false;
        }
    }

    // ---- External changes --------------------------------------------------------------------------------------

    /// <summary>Another app changed the tab's file. The store takes the text at once (synchronously, in the event), so an edit
    /// the page posts from now on is dropped; the page gets it after any host step already queued.</summary>
    private void Reload(Guid id, string text)
    {
        var rev = Store.BeginReplace(id, text);
        var tabId = TabId(id);
        Enqueue(async () =>
        {
            try
            {
                await _host.ReplaceAsync(tabId, text, rev);
            }
            finally
            {
                Store.EndReplace(id);
            }
        });
    }

    /// <summary>The tab gained or lost its editor (an external change made its file unreadable, or readable again).</summary>
    private void EditorChanged(Guid id)
    {
        if (id == Store.ActiveId) BeginWait(resetContent: true);
    }

    // ---- Switching ---------------------------------------------------------------------------------------------

    /// <summary>The placeholder for the active tab was painted (the click to placeholder timing).</summary>
    public void PlaceholderDidAppear(int generation)
    {
        if (generation != WaitGeneration || _placeholderShownAt is not null) return;
        _placeholderShownAt = Stopwatch.GetTimestamp();
    }

    /// <summary>A click (or shortcut, menu) changed the active tab: the placeholder shows in this frame. <paramref name="focus"/>
    /// false (an Explorer preview): the editor does not take the keyboard once ready. The Explorer reveals the new active file
    /// (only here, never on every store change, so folders the user collapsed stay collapsed).</summary>
    private void ActiveTabChanged(bool focus = true)
    {
        // A search match waiting for the previous tab never lands later (OpenSearchMatch sets its reveal after this).
        DropReveal();
        _focusOnReady = focus && IsWindowActive();
        BeginWait(resetContent: true);
        Explorer.RevealActiveTab();
    }

    /// <summary>Starts waiting for the active tab while the panel is shown; a tab without an editor is done at once.</summary>
    private void BeginWait(bool resetContent)
    {
        _switchStartedAt = Stopwatch.GetTimestamp();
        _placeholderShownAt = null;
        WaitGeneration++;
        if (resetContent) IsContentReady = false;
        if (!IsPanelShown || Store.ActiveDocument is not { } document)
        {
            _pendingTab = null;
            NotifyChanged();
            return;
        }
        if (document.Kind == DocumentKind.Settings)
        {
            ShowSettings(document.Id);
            return;
        }
        if (TabStore.EditorKind(document) is null)
        {
            FinishWithoutEditor(document.Id);
            return;
        }
        _pendingTab = document.Id;
        NotifyChanged();
        SyncEditor();
    }

    /// <summary>Shows the pending tab: <c>activate</c> it, else <c>open</c> it with the store's text once that is read. Does
    /// nothing while the page loads (PageLoaded calls it again).</summary>
    private void SyncEditor()
    {
        Enqueue(async () =>
        {
            if (_pendingTab is not { } id || id != Store.ActiveId || !_host.IsPageLoaded) return;
            if (await _host.ActivateAsync(TabId(id)))
            {
                if (_pendingTab == id) ContentReady(id, live: true, milliseconds: null);
                return;
            }
            if (_pendingTab != id) return;
            var options = await OpenOptionsAsync(id);
            if (_pendingTab != id) return;
            if (options is null)
            {
                FinishWithoutEditor(id);
                return;
            }
            // `ready` arrives before this returns.
            await _host.OpenAsync(TabId(id), options);
        });
    }

    /// <summary>What <c>open</c> loads the tab with, once its text is read; null when the tab gets no editor.</summary>
    private async Task<EditorTabOptions?> OpenOptionsAsync(Guid id)
    {
        var text = await Store.TextAsync(id);
        if (Store.Find(id) is not { } document || TabStore.EditorKind(document) is not { } kind) return null;
        var filename = document.Path is { } path ? Path.GetFileName(path) : "Untitled.md";
        var mode = document.Mode == EditorMode.Source ? EditorMode.Source : EditorMode.Wysiwyg;
        return new EditorTabOptions(text, kind, filename, mode, _wrap, Store.Rev(id));
    }

    /// <summary>Runs host steps one after another on the UI thread; a failed step is logged and the next one runs.</summary>
    private Task Enqueue(Func<Task> operation)
    {
        var link = new Link(_tail);
        _tail = RunAfterAsync(link, operation);
        return _tail;
    }

    /// <summary>The previous step, handed over in a box that <see cref="RunAfterAsync"/> empties. An async method keeps its
    /// arguments for as long as its task lives, so passing the previous task itself made every step hold all earlier ones.</summary>
    private sealed class Link(Task previous)
    {
        private Task? _previous = previous;

        public Task Take()
        {
            var previous = _previous ?? Task.CompletedTask;
            _previous = null;
            return previous;
        }
    }

    private static async Task RunAfterAsync(Link link, Func<Task> operation)
    {
        await link.Take().ConfigureAwait(true);
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            Log.Event("host step failed", ("error", error.GetType().Name));
        }
    }

    private static async void Forget(Task task, string what)
    {
        try
        {
            await task;
        }
        catch (Exception error)
        {
            Log.Event($"{what} failed", ("error", error.GetType().Name));
        }
    }

    // ---- Host events -------------------------------------------------------------------------------------------

    /// <summary>The page loaded (first load, or again after a crash): its theme first (the page starts light), then the tabs
    /// that were live re-open, the active one last (each open shows its tab).</summary>
    private void PageLoaded(IReadOnlyList<string> reopen)
    {
        _loaded.TrySetResult();
        var active = Store.ActiveId is { } activeId ? TabId(activeId) : null;
        Enqueue(async () =>
        {
            await _host.SetThemeAsync(PageTheme());
            foreach (var tabId in reopen)
            {
                if (string.Equals(tabId, active, StringComparison.Ordinal) || !Guid.TryParse(tabId, out var id)) continue;
                if (await OpenOptionsAsync(id) is { } options) await _host.OpenAsync(tabId, options);
            }
        });
        SyncEditor();
    }

    private void PageReset()
    {
        IsContentReady = false;
        if (IsPanelShown) BeginWait(resetContent: true);
        else NotifyChanged();
    }

    /// <summary>The view is destroyed (idle release): the next show waits for a new page.</summary>
    private void ViewReleased()
    {
        IsContentReady = false;
        _pendingTab = null;
        NotifyChanged();
    }

    private void TabReady(string tabId, int milliseconds)
    {
        if (!Guid.TryParse(tabId, out var id) || id != _pendingTab || id != Store.ActiveId) return;
        ContentReady(id, live: false, milliseconds);
    }

    private void ApplyEdits(IReadOnlyList<EditorEdit> edits)
    {
        foreach (var edit in edits) Store.Apply(edit);
    }

    private void OnChanged(EditorEdit edit)
    {
        Store.Apply(edit);
        Log.Event("changed", ("tab", edit.TabId), ("rev", edit.Rev), ("bytes", System.Text.Encoding.UTF8.GetByteCount(edit.Text)));
        if (Guid.TryParse(edit.TabId, out var id) && Store.Find(id) is { Kind: DocumentKind.Scratch })
        {
            var path = _sessions.ScratchPath(id);
            Store.WhenWritten(() => Log.Event("scratch write", ("bytes", File.Exists(path) ? new FileInfo(path).Length : -1)));
        }
    }

    private void ContentReady(Guid id, bool live, int? milliseconds)
    {
        var now = Stopwatch.GetTimestamp();
        var kind = Store.Find(id) is { } document && TabStore.EditorKind(document) is { } editorKind
            ? editorKind.ToString().ToLowerInvariant()
            : "none";
        // click placeholder content: the click to the painted placeholder, and from it to the content (-1: the content was
        // already up, no placeholder was painted).
        Log.Event("tab ready", ("tab", TabId(id)), ("kind", kind), ("live", live), ("ms", milliseconds ?? -1),
            ("click_to_placeholder_ms", Milliseconds(_switchStartedAt, _placeholderShownAt)),
            ("placeholder_to_content_ms", Milliseconds(_placeholderShownAt, now)),
            ("since_show_ms", Milliseconds(_shownAt, now)));
        IsContentReady = true;
        EndWait();
        if (_focusOnReady)
        {
            _focusOnReady = false;
            _ = _host.FocusAsync();
        }
        // A search match waiting for this tab; one for a tab no longer shown is dropped.
        if (_pendingReveal is { } reveal)
        {
            if (reveal.Id == id) RevealPending();
            else DropReveal();
        }
    }

    /// <summary>The Settings tab: shown in this frame, so nothing to wait for. The panel takes the keyboard from the hidden
    /// editor, so typing never edits the previous tab unseen.</summary>
    private void ShowSettings(Guid id)
    {
        Log.Event("tab shown", ("tab", TabId(id)), ("kind", "settings"));
        DropReveal();
        IsContentReady = false;
        _focusOnReady = false;
        EndWait();
    }

    /// <summary>A tab that never gets an editor: nothing to wait for; the card shows <see cref="UnavailableMessage"/>.</summary>
    private void FinishWithoutEditor(Guid id)
    {
        Log.Event("tab shown", ("tab", TabId(id)), ("kind", "none"));
        DropReveal();
        IsContentReady = false;
        EndWait();
    }

    private void EndWait()
    {
        _pendingTab = null;
        NotifyChanged();
    }

    private static string Milliseconds(long? start, long? end) =>
        start is { } from && end is { } to
            ? Stopwatch.GetElapsedTime(from, to).TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture)
            : "-1";

    private void NotifyChanged() => Changed?.Invoke();

    // ---- Debug commands ----------------------------------------------------------------------------------------

    /// <summary>The debug commands' steps: each returns once the host queue ran (the content is shown).</summary>
    public Task NewTabSettledAsync()
    {
        NewTab();
        return WhenSettledAsync();
    }

    public Task SelectIndexSettledAsync(int index)
    {
        if (index < 0 || index >= Store.Tabs.Count) throw new ArgumentOutOfRangeException(nameof(index));
        Select(Store.Tabs[index].Id);
        return WhenSettledAsync();
    }

    public Task CloseIndexSettledAsync(int index)
    {
        if (index < 0 || index >= Store.Tabs.Count) throw new ArgumentOutOfRangeException(nameof(index));
        return CloseWithoutAskingAsync(Store.Tabs[index].Id);
    }

    public Task OpenSettledAsync(string path)
    {
        Open([path]);
        return WhenSettledAsync();
    }

    /// <summary>The host queue ran and the last replaced preview was flushed (and closed, unless kept).</summary>
    public async Task WhenPreviewSettledAsync()
    {
        await WhenSettledAsync();
        await _previewFlush;
        await WhenSettledAsync();
    }

    public Task ToggleModeSettledAsync()
    {
        if (ActiveMode is { } mode) SetMode(mode == EditorMode.Source ? EditorMode.Wysiwyg : EditorMode.Source);
        return WhenSettledAsync();
    }

#if DEBUG
    public async Task<bool> InsertAsync(string text)
    {
        if (Store.ActiveId is not { } id) return false;
        var inserted = false;
        await Enqueue(async () => inserted = await _host.DebugInsertAsync(TabId(id), text));
        return inserted;
    }
#endif
}
