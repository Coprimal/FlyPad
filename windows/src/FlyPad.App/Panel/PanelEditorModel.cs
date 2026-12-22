// The editor's state on the app side, behind the panel window. Mac: PanelEditorModel in App/Panel/PanelRootView.swift.
using System.Diagnostics;
using System.Globalization;
using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;
using FlyPad.Core.Explorer;
using FlyPad.Core.Search;
using FlyPad.Editor;
using FlyPad.Services;
using Microsoft.UI.Dispatching;

namespace FlyPad.Panel;

/// <summary>The answer to "Save changes?" when a file tab with unsaved changes closes.</summary>
internal enum CloseAnswer { Save, DontSave, Cancel }

/// <summary>
/// The tabs (<see cref="TabStore"/>), which of them the page shows, and the host's lifecycle around panel shows. A show
/// or a tab switch makes the active tab pending at once (a switch also shows the placeholder in the same frame); the tab
/// is ready on the bridge's <c>ready</c>, or at once when <c>activate</c> finds its editor live. A tab that gets no editor
/// (unreadable file) is done at once and the placeholder says why. Host calls run one after another, so a late answer
/// for one switch never shows over a newer one. UI thread only.
/// </summary>
internal sealed class PanelEditorModel : IDisposable
{
    /// <summary>Close, new-tab and save keys from the page (untrusted) closer together than this are ignored: no person
    /// types them that fast, and the shim already drops auto-repeats.</summary>
    private static readonly TimeSpan PageKeyInterval = TimeSpan.FromMilliseconds(100);

    private readonly SettingsService _settings;
    /// <summary>Tabs whose "Save changes?" dialog is up or queued.</summary>
    private readonly HashSet<Guid> _confirmingClose = [];
    /// <summary>When the page last sent each of <c>t</c>, <c>w</c>, <c>s</c>, <c>e</c>, <c>o</c> and <c>f</c> (Stopwatch ticks).</summary>
    private readonly Dictionary<string, long> _lastPageKey = new(StringComparer.Ordinal);
    /// <summary>The last queued host step; the next one starts after it.</summary>
    private Task _tail = Task.CompletedTask;
    /// <summary>A save dialog is up: another Save… or Save As… is skipped until it closed (no stacked pickers).</summary>
    private bool _saveDialogOpen;
    /// <summary>The Open Folder dialog is up: another Open Folder… is skipped until it closed.</summary>
    private bool _folderDialogOpen;
    /// <summary>The tab a show or a switch waits for.</summary>
    private Guid? _pendingTab;
    private bool _focusOnReady;
    private long? _shownAt;
    /// <summary>The click (or show) that started the wait, and when its placeholder appeared: the timings in the log.</summary>
    private long? _switchStartedAt;
    private long? _placeholderShownAt;
    /// <summary>The search match to select once its tab is ready (the latest one wins).</summary>
    private (Guid Id, TextSearch.LineMatch Match, bool Focus)? _pendingReveal;

    public PanelEditorModel(SettingsService settings, DispatcherQueue dispatcher)
    {
        _settings = settings;
        Store = new TabStore(new SessionStore(AppPaths.DataDirectory),
            action => dispatcher.TryEnqueue(() => action()),
            (delay, action) => Schedule(dispatcher, delay, action),
            ShellActions.MoveToRecycleBin,
            () => _settings.Current.DefaultMarkdownMode);
        // Created after the store's restore: it reads the saved sidebar, so Visible and Width are right from now on.
        // Its changes come on the UI queue at Normal priority, as the store's.
        Explorer = new ExplorerController(Store,
            action => dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () => action()),
            (delay, action) => Schedule(dispatcher, delay, action),
            ShellActions.MoveToRecycleBin,
            (path, focus) => OpenPreview(path, focus),
            OpenPermanent,
            Relocate,
            AnswerDelete);
        Explorer.Failed += ShellActions.Beep;
        // Attaches itself to the Explorer, which clears it when the folder changes and runs it when its view shows.
        Search = new SearchController(Explorer,
            action => dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () => action()),
            (delay, action) => Schedule(dispatcher, delay, action),
            OpenSearchMatch);
        Explorer.SidebarChanged += () => SidebarChanged?.Invoke();
        Host = new EditorHost();
        Wrap = settings.Current.WordWrap;

        Host.PageLoaded += PageLoaded;
        Host.PageReset += _ => PageReset();
        Host.Bridge.Ready += TabReady;
        // The page is untrusted: TabStore.Apply drops an edit for a tab it does not own, or with a stale rev.
        Host.Bridge.Changed += edit => Store.Apply(edit);
        Host.Bridge.Escape += () => HidePanel?.Invoke();
        Host.Bridge.OpenLink += ShellActions.OpenLink;
        Host.Bridge.Copy += text =>
        {
            ShellActions.CopyText(text);
            AppLog.Info($"copy chars={text.Length}");
        };
        Host.Bridge.Key += PageKey;
        Store.Reload += Reload;
        Store.EditorChange += EditorChanged;
        Store.Changed += NotifyChanged;
    }

    public TabStore Store { get; }

    /// <summary>The Explorer sidebar: its tree, and its visibility, width and view.</summary>
    public ExplorerController Explorer { get; }

    /// <summary>The sidebar's search in the Explorer's open folder.</summary>
    public SearchController Search { get; }

    public EditorHost Host { get; }

    /// <summary>The sidebar showed or hid (toggle, Open Folder, Close Folder): the window renders it again (the panel's
    /// frame stays). Never for a divider drag.</summary>
    public event Action? SidebarChanged;

    /// <summary>Wrap for Source mode and code tabs: the "Wrap long lines" setting, which the toolbar toggle also writes.</summary>
    public bool Wrap { get; private set; }

    /// <summary>The active tab's editor shows its content; the placeholder shows until then.</summary>
    public bool IsContentReady { get; private set; }

    /// <summary>Between <see cref="PanelWillShow"/> and <see cref="PanelDidHide"/>.</summary>
    public bool IsPanelShown { get; private set; }

    /// <summary>The tab whose title is being edited in the tab row (Rename…).</summary>
    public Guid? RenamingId { get; private set; }

    /// <summary>Bumped by every wait for the active tab: a new placeholder (its spinner delay restarts) each time.</summary>
    public int WaitGeneration { get; private set; }

    /// <summary>The model or the store changed: the window renders again.</summary>
    public event Action? Changed;

    /// <summary>Hides the panel (Esc in the editor, even when pinned).</summary>
    public Action? HidePanel { get; set; }

    /// <summary>The panel window is the active window (the editor may take the keyboard).</summary>
    public Func<bool> IsWindowActive { get; set; } = () => false;

    /// <summary>The page theme for the panel's current theme.</summary>
    public Func<EditorTheme> PageTheme { get; set; } = () => EditorTheme.Dark;

    /// <summary>"Save changes?" for a file tab (one dialog at a time: the window queues them).</summary>
    public Func<Document, Task<CloseAnswer>>? AskSaveChanges { get; set; }

    /// <summary>The save dialog for a tab: the path chosen, or null when cancelled.</summary>
    public Func<Document, EditorTabKind, Task<string?>>? PickSavePath { get; set; }

    /// <summary>The folder dialog for Open Folder…: the folder chosen, or null when cancelled.</summary>
    public Func<Task<string?>>? PickFolder { get; set; }

    /// <summary>"Delete?" for an Explorer entry (path, is a folder): true to move it to the Recycle Bin.</summary>
    public Func<string, bool, Task<bool>>? ConfirmDelete { get; set; }

    /// <summary>The save dialog is up.</summary>
    public bool IsSaveDialogOpen => _saveDialogOpen;

    /// <summary>The Open Folder dialog is up.</summary>
    public bool IsFolderDialogOpen => _folderDialogOpen;

    /// <summary>The Settings tab is active: the editor stays in place, hidden, and Settings shows over it.</summary>
    public bool IsSettingsActive => Store.ActiveDocument?.Kind == DocumentKind.Settings;

    /// <summary>WYSIWYG or Source for a Markdown tab; null for a code tab or a tab without an editor.</summary>
    public EditorMode? ActiveMode =>
        Store.ActiveDocument is { } document && TabStore.EditorKind(document) == EditorTabKind.Markdown
            ? document.Mode == EditorMode.Source ? EditorMode.Source : EditorMode.Wysiwyg
            : null;

    /// <summary>Why the active tab has no editor, shown on the placeholder; null when it has one.</summary>
    public string? UnavailableMessage => (Store.ActiveDocument?.State as DocumentState.Unavailable)?.Reason switch
    {
        UnavailableReason.NotUtf8 => "This file is not UTF-8 text.",
        UnavailableReason.TooLarge => "This file is larger than 10 MB.",
        UnavailableReason.Missing => "This file is missing.",
        UnavailableReason.Unreadable => "This file cannot be read.",
        // A file deleted while open keeps its editor (its name is struck through).
        _ => null,
    };

    /// <summary>Before the panel shows. <paramref name="focus"/>: give the editor the keyboard once it is ready.</summary>
    public void PanelWillShow(bool focus)
    {
        _shownAt = Stopwatch.GetTimestamp();
        IsPanelShown = true;
        _focusOnReady = focus;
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

    // ---- Tabs ---------------------------------------------------------------------------------------------------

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
        Guid? previous = Store.ActiveId;
        Store.OpenSettings();
        if (Store.ActiveId != previous) ActiveTabChanged();
    }

    /// <summary>
    /// Dropped files and command-line paths, in order: each gets its tab (or its open tab), the last one is shown. New
    /// tabs open from <paramref name="index"/> on (dropped on the tab row), else at the end. The tab and its placeholder
    /// show at once; the file is read off the UI thread. A folder opens in the Explorer instead (the first one).
    /// </summary>
    public void Open(IReadOnlyList<string> paths, int? index = null)
    {
        bool[] folders = [.. paths.Select(Directory.Exists)];
        if (paths.Where((_, i) => folders[i]).FirstOrDefault() is { } folder) Explorer.OpenFolder(folder);
        Guid? previous = Store.ActiveId;
        int? next = index;
        foreach (string path in paths.Where((_, i) => !folders[i]))
        {
            int count = Store.Tabs.Count;
            Guid id = Store.Open(path, next);
            // A new tab: the next one goes right after it.
            if (next is not null && Store.Tabs.Count > count) next = Store.IndexOf(id) + 1;
        }
        if (Store.ActiveId != previous) ActiveTabChanged();
    }

    // ---- Explorer -----------------------------------------------------------------------------------------------

    /// <summary>
    /// An Explorer single click (<paramref name="focus"/> false) or keyboard open (true). The file's open tab (the preview
    /// itself included: a re-click, or the single tap of a double click) is only selected, and nothing is replaced or
    /// closed. Else a new preview tab takes the place of the current preview (<see cref="TabOrder.PreviewSlot"/>), or goes
    /// at the end; it and its placeholder show in this frame. The replaced preview is flushed after that
    /// (<see cref="FinishReplacing"/>). <paramref name="focus"/>: the editor takes the keyboard once ready; else it stays
    /// where it is (the tree).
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
        Guid id = Store.InsertPreview(path, replaced);
        AppLog.Info($"preview opened tabId={id} replacing={(replaced is { } r ? r.ToString() : "none")}");
        ActiveTabChanged(focus);
        if (replaced is { } previous) FinishReplacing(previous);
        return id;
    }

    /// <summary>An Explorer double click or Enter: the file's open tab is selected, else it opens at the end (never in
    /// the preview's place); either way it becomes permanent. <paramref name="focus"/>: the editor takes the keyboard.</summary>
    public void OpenPermanent(string path, bool focus)
    {
        Guid? previous = Store.ActiveId;
        Guid id = Store.Open(path);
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
        _pendingReveal = (id, match, focus);
        if (id == Store.ActiveId && IsContentReady && _pendingTab is null) RevealPending();
    }

    /// <summary>The pending reveal, after the host steps already queued (the tab's activate or open), if its tab is still the one shown.</summary>
    private void RevealPending()
    {
        if (_pendingReveal is not { } reveal) return;
        _pendingReveal = null;
        if (reveal.Id != Store.ActiveId) return;
        Enqueue(async () =>
        {
            if (reveal.Id != Store.ActiveId || !IsContentReady) return;
            TextSearch.LineMatch match = reveal.Match;
            bool revealed = await Host.RevealMatchAsync(TabId(reveal.Id), match.Line, match.From, match.To, reveal.Focus);
            AppLog.Info($"search reveal tabId={reveal.Id} line={match.Line} from={match.From} to={match.To} focus={reveal.Focus} ok={revealed}");
        });
    }

    /// <summary>A double click on a tab's title: a preview tab becomes a normal one.</summary>
    public void MakePermanent(Guid id) => Store.MakePermanent(id);

    /// <summary>
    /// Rename or move of a file or folder in the Explorer (<see cref="TabStore.Relocate"/>). On success the tab of the
    /// moved file itself becomes permanent and each re-pathed tab's editor is refreshed (its kind or language may change
    /// with the name). <paramref name="done"/> gets the store's result.
    /// </summary>
    public void Relocate(string from, string to, Action<bool> done)
    {
        List<Document> before = [.. Store.Tabs];
        Store.Relocate(from, to, ok =>
        {
            if (ok)
            {
                foreach (Document document in before)
                {
                    // Windows paths: case ignored, as the tree and a dropped file may spell it otherwise.
                    if (string.Equals(document.Path, from, StringComparison.OrdinalIgnoreCase)) Store.MakePermanent(document.Id);
                }
                List<Document> moved = [.. before.Where(document =>
                    Store.Find(document.Id) is { } after && !string.Equals(after.Path, document.Path, StringComparison.Ordinal))];
                if (moved.Count > 0)
                {
                    Enqueue(async () =>
                    {
                        foreach (Document document in moved) await RefreshEditorAsync(document.Id, document);
                    });
                }
            }
            done(ok);
        });
    }

    /// <summary>
    /// The preview a new one replaced: its editor is flushed outside the host queue, as <see cref="Close"/> does, so this
    /// never waits behind the new tab's read. An edit that landed (or a pin, or the tab shown again meanwhile) keeps it as
    /// a normal tab; else it closes the usual way without going to Reopen Closed Tab. Either way it leaves
    /// <see cref="TabStore.PreviewsBeingReplaced"/>.
    /// </summary>
    private async void FinishReplacing(Guid id)
    {
        string tabId = TabId(id);
        try
        {
            foreach (EditorEdit edit in await Host.FlushAsync(tabId)) Store.Apply(edit);
        }
        finally
        {
            Store.PreviewsBeingReplaced.Remove(id);
        }
        if (Store.Find(id) is not { } document) return;
        if (!document.Preview || document.Pinned || Store.Unsaved.Contains(id) || Store.ActiveId == id)
        {
            Store.MakePermanent(id);
            AppLog.Info($"preview kept tabId={id}");
        }
        else
        {
            AppLog.Info($"preview replaced tabId={id}");
            PerformClose(id, remember: false);
        }
    }

    /// <summary>The active tab's editor takes the keyboard: now when it shows its content, else once it is ready.</summary>
    private void FocusWhenReady(Guid id)
    {
        if (id != Store.ActiveId || !IsWindowActive()) return;
        if (IsContentReady) _ = Host.FocusAsync();
        else if (_pendingTab == id) _focusOnReady = true;
    }

    /// <summary>Open Folder… (Ctrl+Shift+O, the Explorer's "⋯" menu and empty state): the folder dialog; the chosen folder
    /// opens in the Explorer. One dialog at a time.</summary>
    public async void ChooseFolder()
    {
        CancelRename();
        if (PickFolder is null) return;
        if (_folderDialogOpen)
        {
            AppLog.Info("open folder dialog already open");
            return;
        }
        _folderDialogOpen = true;
        AppLog.Info("open folder dialog shown");
        string? path;
        try
        {
            path = await PickFolder();
        }
        finally
        {
            _folderDialogOpen = false;
        }
        if (path is null)
        {
            AppLog.Info("open folder cancelled");
            return;
        }
        Explorer.OpenFolder(path);
    }

    /// <summary>The Explorer's delete confirmation: the window's dialog, answered on the UI thread (no dialog: not deleted).</summary>
    private async void AnswerDelete(string path, bool isDirectory, Action<bool> answer)
    {
        bool confirmed = false;
        try
        {
            if (ConfirmDelete is { } ask) confirmed = await ask(path, isDirectory);
        }
        catch (Exception error)
        {
            AppLog.Info($"delete dialog failed: {error.GetType().Name}");
        }
        answer(confirmed);
    }

    /// <summary>Ctrl+1 to Ctrl+8 select that tab, Ctrl+9 the last one.</summary>
    public void SelectNumber(int number)
    {
        IReadOnlyList<Document> tabs = Store.Tabs;
        int index = number == 9 ? tabs.Count - 1 : number - 1;
        if (index >= 0 && index < tabs.Count) Select(tabs[index].Id);
    }

    /// <summary>Ctrl+Tab (<paramref name="offset"/> 1) and Ctrl+Shift+Tab (-1), wrapping around.</summary>
    public void SelectAdjacent(int offset)
    {
        IReadOnlyList<Document> tabs = Store.Tabs;
        if (tabs.Count < 2 || Store.ActiveId is not { } active || Store.IndexOf(active) is not { } index) return;
        Select(tabs[(index + offset + tabs.Count) % tabs.Count].Id);
    }

    /// <summary>A tab dragged in the tab row to <paramref name="index"/>; the store keeps it inside its group.</summary>
    public void MoveTab(Guid id, int index)
    {
        int? from = Store.IndexOf(id);
        if (Store.Move(id, index)) AppLog.Info($"tab moved from={from} to={Store.IndexOf(id)} tabId={id}");
        else NotifyChanged();
    }

    /// <summary>
    /// Closes the tab. A real file's tab first takes its editor's unsent edit and, when it has unsaved changes, asks Save
    /// / Don't Save / Cancel; the others close at once. A pinned tab is never closed (beep).
    /// </summary>
    public async void Close(Guid id)
    {
        CancelRename();
        if (Store.Find(id) is not { } document) return;
        if (document.Pinned)
        {
            AppLog.Info($"close refused pinned tabId={id}");
            ShellActions.Beep();
            return;
        }
        if (document is not { Kind: DocumentKind.File, State: DocumentState.Ok })
        {
            PerformClose(id);
            return;
        }
        foreach (EditorEdit edit in await Host.FlushAsync(TabId(id))) Store.Apply(edit);
        await Store.SettledAsync();
        if (Store.Find(id) is null) return;
        if (Store.Unsaved.Contains(id)) await ConfirmCloseAsync(id);
        else PerformClose(id);
    }

    /// <summary>"Save changes?" for a real file's tab with unsaved changes: Save writes the file, then closes (only when
    /// the write worked); Don't Save closes and drops the changes; Cancel keeps the tab.</summary>
    private async Task ConfirmCloseAsync(Guid id)
    {
        if (AskSaveChanges is null || Store.Find(id) is not { } document || !_confirmingClose.Add(id)) return;
        AppLog.Info($"close confirm shown tabId={id}");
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
                AppLog.Info($"close cancelled tabId={id}");
                break;
        }
    }

    /// <summary>
    /// Removes the tab at once, then takes its unsent edit (flush), so it is written before the store trashes or deletes
    /// an untitled tab's file, and closes its editor. The Settings tab has no editor: it is just removed.
    /// <paramref name="remember"/> false (a replaced preview) keeps it out of Reopen Closed Tab.
    /// </summary>
    private void PerformClose(Guid id, bool remember = true)
    {
        if (Store.Find(id) is not { } document) return;
        Guid? previous = Store.ActiveId;
        Store.Close(id);
        if (document.Kind == DocumentKind.Settings)
        {
            Store.FinishClose(id, remember);
        }
        else
        {
            string tabId = TabId(id);
            Enqueue(async () =>
            {
                foreach (EditorEdit edit in await Host.FlushAsync(tabId)) Store.Apply(edit);
                Store.FinishClose(id, remember);
                await Host.CloseAsync(tabId);
            });
        }
        if (Store.ActiveId != previous) ActiveTabChanged();
    }

    /// <summary>
    /// Quit: takes every live tab's unsent edit, finishes the closes still waiting, saves the session and completes once
    /// every write ran. Never asks: drafts bring unsaved edits back. Not behind the host queue, so a slow open never holds
    /// the quit.
    /// </summary>
    public async Task FlushForQuitAsync()
    {
        foreach (EditorEdit edit in await Host.FlushAsync()) Store.Apply(edit);
        Store.FinishPendingCloses();
        Store.SaveNow();
        await Store.SettledAsync();
    }

    public void CloseActive()
    {
        if (Store.ActiveId is { } id) Close(id);
    }

    /// <summary>Ctrl+S: the save dialog for an untitled tab or a missing file's tab (saved as a new file); a real file's
    /// tab writes its file.</summary>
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

    /// <summary>
    /// Writes a real file's tab to its file (Ctrl+S, Save in the close dialog), after taking its editor's last edit; a
    /// beep when it cannot be written. <c>done(true)</c> when the disk holds the text (also when nothing was unsaved).
    /// </summary>
    public void SaveFile(Guid id, Action<bool>? done = null)
    {
        CancelRename();
        string tabId = TabId(id);
        Enqueue(async () =>
        {
            foreach (EditorEdit edit in await Host.FlushAsync(tabId)) Store.Apply(edit);
            bool ok = false;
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
                AppLog.Info($"save failed tabId={id}");
                ShellActions.Beep();
            }
            done?.Invoke(ok);
        });
    }

    /// <summary>Ctrl+Shift+T: the last closed tab back, after every close queued before it, so the tab just closed is the
    /// one that comes back, with its last edit. A beep when none is left.</summary>
    public void ReopenClosedTab()
    {
        CancelRename();
        Enqueue(() =>
        {
            Guid? previous = Store.ActiveId;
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

    /// <summary>Shows the tab and closes every other one that is not pinned, each through <see cref="Close"/> (one
    /// "Save changes?" dialog per tab with unsaved changes).</summary>
    public void CloseOthers(Guid id)
    {
        List<Guid> others = [.. Store.Tabs.Where(tab => tab.Id != id && !tab.Pinned).Select(tab => tab.Id)];
        if (others.Count == 0 || Store.Find(id) is null) return;
        Select(id);
        AppLog.Info($"close others tabId={id} count={others.Count}");
        foreach (Guid other in others) Close(other);
    }

    // ---- Tab menu -----------------------------------------------------------------------------------------------

    /// <summary>Pin Tab / Unpin Tab: pinned tabs sit first and cannot be closed.</summary>
    public void SetPinned(Guid id, bool pinned) => Store.SetPinned(id, pinned);

    /// <summary>Rename…: the tab's title turns into a text field (<see cref="CommitRename"/> / <see cref="CancelRename"/>).</summary>
    public void BeginRename(Guid id)
    {
        if (Store.Find(id) is not ({ Kind: DocumentKind.Scratch } or { Kind: DocumentKind.File, State: DocumentState.Ok })) return;
        RenamingId = id;
        AppLog.Info($"rename started tabId={id}");
        NotifyChanged();
    }

    /// <summary>Ends a rename without a change (Esc, the field losing the keyboard, another tab action). True when one ran.</summary>
    public bool CancelRename()
    {
        if (RenamingId is not { } id) return false;
        RenamingId = null;
        AppLog.Info($"rename cancelled tabId={id}");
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
                        AppLog.Info($"rename refused tabId={id}");
                        ShellActions.Beep();
                        return;
                    }
                    Enqueue(() => RefreshEditorAsync(id, document));
                });
                break;
        }
    }

    /// <summary>The keyboard goes back to the editor after a rename, when the panel is active and the tab shows one.</summary>
    private void FocusEditorAfterRename()
    {
        if (!IsContentReady || IsSettingsActive || !IsWindowActive()) return;
        _ = Host.FocusAsync();
    }

    /// <summary>Save… (an untitled tab) and Save As… (any tab with an editor): the save dialog, named after the tab.</summary>
    public async void SaveAs(Guid id)
    {
        CancelRename();
        if (PickSavePath is null || Store.Find(id) is not { } document || TabStore.EditorKind(document) is not { } kind) return;
        if (_saveDialogOpen)
        {
            AppLog.Info($"save dialog already open tabId={id}");
            return;
        }
        _saveDialogOpen = true;
        AppLog.Info($"save dialog shown tabId={id}");
        string? path;
        try
        {
            path = await PickSavePath(document, kind);
        }
        finally
        {
            _saveDialogOpen = false;
        }
        if (path is null)
        {
            AppLog.Info($"save cancelled tabId={id}");
            return;
        }
        Save(id, path);
    }

    /// <summary>The save dialog's OK: the editor's last edit is taken first, then the text is written to
    /// <paramref name="path"/> and the tab becomes that file's. Refused (beep) when another tab has that file open.</summary>
    private void Save(Guid id, string path)
    {
        if (Store.TabOpeningFile(path, id) is { } other)
        {
            AppLog.Info($"save refused tabId={id} openIn={other}");
            ShellActions.Beep();
            return;
        }
        string tabId = TabId(id);
        Enqueue(async () =>
        {
            foreach (EditorEdit edit in await Host.FlushAsync(tabId)) Store.Apply(edit);
            if (Store.Find(id) is not { } before) return;
            string text = await Store.TextAsync(id);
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

    /// <summary>
    /// The tab got another file (Rename, Save, Save As): when its editor kind changed, or a code tab's file name (the
    /// language comes from it), the page's editor is closed after its last edit was taken, and the tab opens again with
    /// the new options when it is the active one. Runs inside the host queue.
    /// </summary>
    private async Task RefreshEditorAsync(Guid id, Document before)
    {
        if (Store.Find(id) is not { } after) return;
        EditorTabKind? kind = TabStore.EditorKind(after);
        bool renamed = !string.Equals(Path.GetFileName(before.Path), Path.GetFileName(after.Path), StringComparison.Ordinal);
        if (kind == TabStore.EditorKind(before) && !(kind == EditorTabKind.Code && renamed)) return;
        string tabId = TabId(id);
        foreach (EditorEdit edit in await Host.FlushAsync(tabId)) Store.Apply(edit);
        await Host.CloseAsync(tabId);
        AppLog.Info($"editor reopened tabId={tabId} kind={kind?.ToString() ?? "none"}");
        if (Store.ActiveId == id) ActiveTabChanged();
    }

    /// <summary>Copy Path: the file's absolute path.</summary>
    public void CopyPath(Guid id)
    {
        if (Store.Find(id)?.Path is not { } path) return;
        ShellActions.CopyText(path);
        AppLog.Info($"copied path tabId={id}");
    }

    /// <summary>Copy Relative Path: from the file's git repository root, else "~\…", else absolute. The <c>.git</c> lookup
    /// runs off the UI thread (an unreachable share can take long), and never throws.</summary>
    public async void CopyRelativePath(Guid id)
    {
        if (Store.Find(id)?.Path is not { } path) return;
        ShellActions.CopyText(await DisplayPathAsync(path));
        AppLog.Info($"copied relative path tabId={id}");
    }

    /// <summary>Show in Explorer: an Explorer window with the file selected.</summary>
    public void ShowInExplorer(Guid id)
    {
        if (Store.Find(id)?.Path is { } path) ShellActions.ShowInExplorer(path);
    }

    /// <summary>The path as the toolbar and Copy Relative Path show it, without touching the disk: "~\…" or absolute.</summary>
    public static string QuickDisplayPath(string path) => RelativePath.Display(path, Home, _ => false);

    /// <summary>The path relative to its git repository's root (else "~\…", else absolute), looked up off the UI thread.</summary>
    public static async Task<string> DisplayPathAsync(string path)
    {
        try
        {
            return await Task.Run(() => RelativePath.Display(path, Home, Exists));
        }
        catch (Exception)
        {
            return QuickDisplayPath(path);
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

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // ---- Toolbar ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Switches the active Markdown tab's view, after taking its unsent edit. The store changes at once; the page follows,
    /// then the new editor gets the keyboard, so typing goes on without a click in the text.
    /// </summary>
    public void SetMode(EditorMode mode)
    {
        if (Store.ActiveId is not { } id || ActiveMode is not { } current || current == mode) return;
        Store.SetMode(id, mode);
        string tabId = TabId(id);
        Enqueue(async () =>
        {
            foreach (EditorEdit edit in await Host.FlushAsync(tabId)) Store.Apply(edit);
            bool switched = await Host.SetModeAsync(tabId, mode);
            if (switched && Store.ActiveId == id && IsWindowActive()) await Host.FocusAsync();
        });
    }

    /// <summary>The active Markdown tab's headings, read from its live editor (empty while it has none).</summary>
    public async Task<List<EditorHeading>> HeadingsAsync()
    {
        if (ActiveMode is null || Store.ActiveId is not { } id) return [];
        return await Host.HeadingsAsync(TabId(id));
    }

    /// <summary>Puts the caret at the active tab's <paramref name="index"/>-th heading and scrolls to it.</summary>
    public async void JumpToHeading(int index)
    {
        if (Store.ActiveId is not { } id) return;
        bool moved = await Host.ScrollToHeadingAsync(TabId(id), index);
        AppLog.Info($"toc jump tabId={id} index={index} ok={moved}");
    }

    /// <summary>Wrap applies to Source mode and code tabs (WYSIWYG code blocks have their own toggle). True when it
    /// toggled. Saved as the "Wrap long lines" setting.</summary>
    public bool ToggleWrap()
    {
        if (ActiveMode == EditorMode.Wysiwyg || IsSettingsActive) return false;
        SetWrap(!Wrap);
        return true;
    }

    /// <summary>Sets "Wrap long lines" (the toolbar's toggle and the Settings tab's switch): saved, sent to the editor, the toolbar follows.</summary>
    public void SetWrap(bool on)
    {
        if (Wrap == on) return;
        Wrap = on;
        AppLog.Info($"wrap {(Wrap ? "on" : "off")}");
        _settings.Update(settings => settings with { WordWrap = Wrap });
        _ = Host.SetWrapAsync(Wrap);
        NotifyChanged();
    }

    /// <summary>The theme changed: the page follows (the window's own chrome follows its root element).</summary>
    public void ThemeChanged() => Enqueue(async () => await Host.SetThemeAsync(PageTheme()));

    /// <summary>Whether the panel stays open on a click outside it (the toolbar's pin; Phase 6 acts on it).</summary>
    public bool PanelPinned => _settings.Current.PanelPinned;

    public void TogglePanelPinned()
    {
        _settings.Update(settings => settings with { PanelPinned = !settings.PanelPinned });
        NotifyChanged();
    }

    // ---- Shortcuts ----------------------------------------------------------------------------------------------

    /// <summary>
    /// A tab shortcut (from the window, or forwarded by the page while the editor has the keyboard): Ctrl+T, Ctrl+Shift+T,
    /// Ctrl+W, Ctrl+S, Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+1-9, Alt+Z, Ctrl+Shift+E (toggle the sidebar; on Search: the
    /// Explorer), Ctrl+Shift+F (the sidebar on Search, the query focused with its text selected), Ctrl+Shift+O (Open
    /// Folder…). <paramref name="key"/> is <c>t</c>, <c>w</c>, <c>s</c>, <c>tab</c>, <c>z</c>, <c>e</c>, <c>f</c>,
    /// <c>o</c> or a digit. True when it was one.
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

    /// <summary>Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+T, Ctrl+Shift+T, Ctrl+W, Ctrl+S or Ctrl+1-9 (not Alt+Z): swallowed while a
    /// tab is renamed.</summary>
    public static bool IsTabShortcut(string key, bool ctrl, bool shift, bool alt) => key switch
    {
        "tab" or "t" => ctrl && !alt,
        "w" or "s" or [>= '1' and <= '9'] => ctrl && !shift && !alt,
        _ => false,
    };

    /// <summary>A shortcut the page took before the editor. While renaming, the window has the keyboard, not the page.
    /// The page is untrusted: close, new-tab, save, sidebar, search and folder keys faster than a person types are ignored.</summary>
    private void PageKey(EditorKey key)
    {
        if (RenamingId is not null) return;
        if (key.Key is "t" or "w" or "s" or "e" or "o" or "f")
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastPageKey.TryGetValue(key.Key, out long last) && Stopwatch.GetElapsedTime(last, now) < PageKeyInterval)
            {
                AppLog.Info($"page key ignored (too fast) key={key.Key}");
                return;
            }
            _lastPageKey[key.Key] = now;
        }
        HandleShortcut(key.Key, key.Ctrl, key.Shift, key.Alt);
    }

    // ---- External changes ---------------------------------------------------------------------------------------

    /// <summary>
    /// Another app changed the tab's file. The store takes the text at once (synchronously, in the event), so an edit the
    /// page posts from now on is dropped (the external change wins); the page gets it after any host step already
    /// queued, so an open that read the old text cannot land over it.
    /// </summary>
    private void Reload(Guid id, string text)
    {
        int rev = Store.BeginReplace(id, text);
        string tabId = TabId(id);
        Enqueue(async () =>
        {
            try
            {
                await Host.ReplaceAsync(tabId, text, rev);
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

    // ---- Switching ----------------------------------------------------------------------------------------------

    /// <summary>The placeholder for the active tab appeared (the click→placeholder timing).</summary>
    public void PlaceholderDidAppear(Guid? id)
    {
        if (id != Store.ActiveId || _placeholderShownAt is not null) return;
        _placeholderShownAt = Stopwatch.GetTimestamp();
    }

    /// <summary>A click (or shortcut, menu) changed the active tab: the placeholder shows in this frame. <paramref name="focus"/>
    /// false (an Explorer preview): the editor does not take the keyboard once ready. The Explorer reveals the new active
    /// file (only here, never on every store change, so folders the user collapsed stay collapsed).</summary>
    private void ActiveTabChanged(bool focus = true)
    {
        // A search match waiting for the previous tab never lands later (OpenSearchMatch sets its reveal after this).
        _pendingReveal = null;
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

    /// <summary>Shows the pending tab: <c>activate</c> it, else <c>open</c> it with the store's text once that is read.
    /// Does nothing while the page loads (PageLoaded calls it again).</summary>
    private void SyncEditor()
    {
        Enqueue(async () =>
        {
            if (_pendingTab is not { } id || id != Store.ActiveId || !Host.IsPageLoaded) return;
            if (await Host.ActivateAsync(TabId(id)))
            {
                if (_pendingTab == id) ContentReady(id, live: true, milliseconds: null);
                return;
            }
            if (_pendingTab != id) return;
            EditorTabOptions? options = await OpenOptionsAsync(id);
            if (_pendingTab != id) return;
            if (options is null)
            {
                FinishWithoutEditor(id);
                return;
            }
            // `ready` arrives before this returns.
            await Host.OpenAsync(TabId(id), options);
        });
    }

    /// <summary>What <c>open</c> loads the tab with, once its text is read; null when the tab gets no editor.</summary>
    private async Task<EditorTabOptions?> OpenOptionsAsync(Guid id)
    {
        string text = await Store.TextAsync(id);
        if (Store.Find(id) is not { } document || TabStore.EditorKind(document) is not { } kind) return null;
        string filename = document.Path is { } path ? Path.GetFileName(path) : "Untitled.md";
        EditorMode mode = document.Mode == EditorMode.Source ? EditorMode.Source : EditorMode.Wysiwyg;
        return new EditorTabOptions(text, kind, filename, mode, Wrap, Store.Rev(id));
    }

    /// <summary>Runs host steps one after another on the UI thread; a failed step is logged and the next one runs.</summary>
    private void Enqueue(Func<Task> operation)
    {
        Task previous = _tail;
        _tail = RunAfterAsync(previous, operation);
    }

    private static async Task RunAfterAsync(Task previous, Func<Task> operation)
    {
        await previous;
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            AppLog.Info($"host step failed: {error.GetType().Name}");
        }
    }

    // ---- Host events --------------------------------------------------------------------------------------------

    /// <summary>The page loaded (first load, or again after a crash): its theme first (the page starts light), then the
    /// tabs that were live re-open, the active one last (each open shows its tab).</summary>
    private void PageLoaded(IReadOnlyList<string> reopen)
    {
        string? active = Store.ActiveId is { } activeId ? TabId(activeId) : null;
        Enqueue(async () =>
        {
            await Host.SetThemeAsync(PageTheme());
            foreach (string tabId in reopen)
            {
                if (string.Equals(tabId, active, StringComparison.Ordinal) || !Guid.TryParse(tabId, out Guid id)) continue;
                if (await OpenOptionsAsync(id) is { } options) await Host.OpenAsync(tabId, options);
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

    private void TabReady(string tabId, int milliseconds)
    {
        if (!Guid.TryParse(tabId, out Guid id) || id != _pendingTab || id != Store.ActiveId) return;
        ContentReady(id, live: false, milliseconds);
    }

    private void ContentReady(Guid id, bool live, int? milliseconds)
    {
        long now = Stopwatch.GetTimestamp();
        string toPlaceholder = Milliseconds(_switchStartedAt, _placeholderShownAt);
        string toContent = Milliseconds(_placeholderShownAt, now);
        string kind = Store.Find(id) is { } document && TabStore.EditorKind(document) is { } editorKind
            ? editorKind.ToString().ToLowerInvariant()
            : "none";
        AppLog.Detail(live
            ? $"tab ready tabId={id} kind={kind} live click→placeholder {toPlaceholder} placeholder→content {toContent}"
            : $"tab ready tabId={id} kind={kind} ms={milliseconds ?? -1} click→placeholder {toPlaceholder} " +
              $"placeholder→content {toContent} sinceShow={Milliseconds(_shownAt, now)}");
        IsContentReady = true;
        EndWait();
        if (_focusOnReady)
        {
            _focusOnReady = false;
            _ = Host.FocusAsync();
        }
        // A search match waiting for this tab; one for a tab no longer shown is dropped.
        if (_pendingReveal is { } reveal)
        {
            if (reveal.Id == id) RevealPending();
            else _pendingReveal = null;
        }
    }

    /// <summary>The Settings tab: shown in this frame, so nothing to wait for. The window takes the keyboard from the
    /// hidden editor, so typing never edits the previous tab unseen.</summary>
    private void ShowSettings(Guid id)
    {
        AppLog.Detail($"tab ready tabId={id} kind=settings");
        IsContentReady = false;
        _focusOnReady = false;
        EndWait();
    }

    /// <summary>A tab that never gets an editor: nothing to wait for; the placeholder shows <see cref="UnavailableMessage"/>.</summary>
    private void FinishWithoutEditor(Guid id)
    {
        AppLog.Detail($"tab shown tabId={id} editor=none");
        IsContentReady = false;
        EndWait();
    }

    private void EndWait()
    {
        _pendingTab = null;
        NotifyChanged();
    }

    /// <summary>"12.3 ms", or "-1" when either end is missing (the placeholder never showed).</summary>
    private static string Milliseconds(long? start, long? end) =>
        start is { } from && end is { } to
            ? Stopwatch.GetElapsedTime(from, to).TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms"
            : "-1";

    /// <summary>The page's tab id: the store's id as the macOS app writes it (uppercase).</summary>
    private static string TabId(Guid id) => id.ToString("D").ToUpperInvariant();

    private void NotifyChanged() => Changed?.Invoke();

    /// <summary>TabStore's <c>schedule</c>: a one-shot timer on the UI thread; disposing the handle stops it.</summary>
    private static IDisposable Schedule(DispatcherQueue dispatcher, TimeSpan delay, Action action)
    {
        DispatcherQueueTimer timer = dispatcher.CreateTimer();
        timer.Interval = delay;
        timer.IsRepeating = false;
        timer.Tick += (sender, _) =>
        {
            sender.Stop();
            action();
        };
        timer.Start();
        return new TimerHandle(timer);
    }

    private sealed class TimerHandle(DispatcherQueueTimer timer) : IDisposable
    {
        public void Dispose() => timer.Stop();
    }

    public void Dispose()
    {
        Explorer.Dispose();
        Store.Dispose();
    }
}
