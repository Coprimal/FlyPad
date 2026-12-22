// The Explorer sidebar's state and actions: the open folder's tree, the selection, the inline name field, the filter,
// FlyPad's own clipboard, and the sidebar's visibility, width and view (Explorer or Search). The app's view draws it and
// calls its actions; opening, renaming and moving go through the app's editor model (the delegates).
using FlyPad.Core.Documents;
using FlyPad.Core.Search;

namespace FlyPad.Core.Explorer;

/// <summary>A tree key as a platform-neutral command; the app maps its keys onto these (Windows/Linux: Enter opens, F2 renames, Delete deletes).</summary>
public enum ExplorerCommand
{
    Up,
    Down,
    /// <summary>An open folder closes, else its folder is selected.</summary>
    Left,
    /// <summary>A closed folder opens, an open one selects its first child.</summary>
    Right,
    Open,
    Rename,
    Delete,
    Copy,
    Cut,
    Paste,
    /// <summary>Removes the filter's last character.</summary>
    Backspace,
    /// <summary>Ends the name field, else clears the filter; not handled otherwise (the app hides the panel).</summary>
    Escape,
}

/// <summary>
/// One open folder (or none) in the Explorer sidebar. Tree paths keep the root's spelling (full, no trailing separator);
/// only comparisons with a tab's file resolve symlinks. Folders are listed off the UI thread, one after another in the
/// order asked (<see cref="ExplorerIO"/>'s serial queue), so a folder's parent is always merged before it; a listing whose
/// folder is no longer the root or a folder in its loaded parent is dropped, and a listing from an earlier folder (before
/// Close or Open Folder) too. Created after the TabStore's restore: its creation reads the saved sidebar
/// (<see cref="TabStore.Explorer"/>), so the app reads <see cref="Visible"/> and <see cref="Width"/> right after it for the
/// panel's first frame (<see cref="SidebarChanged"/> is not raised for the restore). One file operation that moves or
/// deletes runs at a time (the watch suspensions do not nest): another one meanwhile is refused.
/// <para>Every member is called on the UI thread, and every callback and event comes there (through <c>post</c>).</para>
/// </summary>
public sealed class ExplorerController : IDisposable
{
    /// <summary>The sidebar's width range and default, in points.</summary>
    public const double DefaultWidth = 200;
    public const double MinWidth = 160;
    public const double MaxWidth = 400;

    /// <summary>A folder's spinner shows only when its listing takes longer than this.</summary>
    public static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>What the inline name field does: rename a row, or create a file or folder in a folder.</summary>
    public abstract record NameTarget
    {
        private NameTarget() { }

        public sealed record Rename(string Path) : NameTarget;

        public sealed record Create(string Folder, bool IsDirectory) : NameTarget;
    }

    /// <summary>The inline name field. <see cref="Error"/>: why the last commit was refused (the field stays open).</summary>
    public sealed record NameFieldState(NameTarget Target, string Text, string? Error);

    /// <summary>FlyPad's own clipboard (Copy / Cut in the tree); the system clipboard is left alone.</summary>
    public sealed record ClipboardEntry(string Path, bool IsCut);

    /// <summary>What the sidebar shows under its switcher: the folder's tree or the search.</summary>
    public enum SidebarView { Explorer, Search }

    private static readonly bool Windows = OperatingSystem.IsWindows();

    private readonly TabStore _store;
    private readonly Action<Action> _post;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly Action<string, bool> _openPreview;
    private readonly Action<string, bool> _openPermanent;
    private readonly Action<string, string, Action<bool>> _relocate;
    private readonly Action<string, bool, Action<bool>> _confirmDelete;
    private readonly ExplorerIO _io;
    private readonly FolderWatcher _watcher;
    private readonly HashSet<string> _loading = new(ExplorerPaths.PathComparer(Windows));
    private readonly HashSet<string> _pendingLoads = new(ExplorerPaths.PathComparer(Windows));
    private HashSet<string> _watchedFolders = new(ExplorerPaths.PathComparer(Windows));
    private string? _selection;
    private string _filter = "";
    private SidebarView _view = SidebarView.Explorer;
    /// <summary>Bumped at every Open and Close: a listing or completion from an earlier folder is dropped.</summary>
    private int _generation;
    /// <summary>
    /// From Open (or restore) until the root and the saved expanded folders are listed: the session is not written
    /// meanwhile (it would drop the expanded folders not listed yet), and a reveal waits.
    /// </summary>
    private bool _opening;
    /// <summary>The file the latest reveal is expanding the parents of.</summary>
    private string? _revealing;
    /// <summary>A rename, move or delete is in flight (from its watch suspension until its completion).</summary>
    private bool _busy;
    /// <summary>The delete confirmation is showing.</summary>
    private bool _confirming;
    private bool _changePosted;

    /// <param name="store">The tabs: only its <see cref="TabStore.Explorer"/> session state, Recheck and watch suspension are used.</param>
    /// <param name="post">Runs an action on the UI thread, after the ones posted before it.</param>
    /// <param name="schedule">Runs an action on the UI thread after a delay; disposing the result cancels it.</param>
    /// <param name="moveToTrash">Moves a file or folder to the Recycle Bin (the platform's trash). May throw.</param>
    /// <param name="openPreview">Opens a file as the preview tab; the flag: the editor takes the keyboard.</param>
    /// <param name="openPermanent">Opens a file as a permanent tab; the flag: the editor takes the keyboard.</param>
    /// <param name="relocate">Renames or moves a file or folder with its tabs (from, to, done(ok) on the UI thread).</param>
    /// <param name="confirmDelete">Asks whether to delete (path, is a folder, answer(true to delete) on the UI thread).</param>
    public ExplorerController(TabStore store, Action<Action> post, Func<TimeSpan, Action, IDisposable> schedule,
        Action<string> moveToTrash, Action<string, bool> openPreview, Action<string, bool> openPermanent,
        Action<string, string, Action<bool>> relocate, Action<string, bool, Action<bool>> confirmDelete)
    {
        _store = store;
        _post = post;
        _schedule = schedule;
        _openPreview = openPreview;
        _openPermanent = openPermanent;
        _relocate = relocate;
        _confirmDelete = confirmDelete;
        _io = new ExplorerIO(post, moveToTrash);
        _watcher = new FolderWatcher(folders => post(() => FoldersChanged(folders)));
        var session = store.Explorer;
        Width = Clamped(session?.Width ?? DefaultWidth);
        Visible = session?.Visible ?? session?.Folder is not null;
        if (session?.Folder is { } folder)
        {
            var root = Normalized(folder);
            Start(root, RestoredExpanded(session.Expanded ?? [], root));
        }
    }

    /// <summary>The open folder; null: the sidebar shows its empty state (Open Folder button).</summary>
    public string? Root { get; private set; }

    public FileTree? Tree { get; private set; }

    /// <summary>The selected row's path.</summary>
    public string? Selection
    {
        get => _selection;
        set
        {
            if (_selection == value) return;
            _selection = value;
            NotifyChanged();
        }
    }

    public NameFieldState? NameField { get; private set; }

    /// <summary>Type-to-filter text; empty: no filter.</summary>
    public string Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value;
            NotifyChanged();
        }
    }

    public ClipboardEntry? Clipboard { get; private set; }

    /// <summary>Whether the sidebar shows (hidden by default).</summary>
    public bool Visible { get; private set; }

    /// <summary>The sidebar's width while shown, in points.</summary>
    public double Width { get; private set; }

    /// <summary>
    /// The sidebar's view; in memory only (not saved). The search runs again whenever its view shows (switched to, or the
    /// sidebar shown on it).
    /// </summary>
    public SidebarView View
    {
        get => _view;
        set
        {
            if (_view == value) return;
            var wasShown = SearchShown;
            _view = value;
            NotifyChanged();
            if (!wasShown && SearchShown) Search?.Refresh();
        }
    }

    /// <summary>The sidebar search in the open folder, once the app created it (it attaches itself); cleared when the folder closes or changes.</summary>
    public SearchController? Search { get; internal set; }

    /// <summary>Folders whose listing has taken longer than <see cref="SpinnerDelay"/> so far (their row shows a spinner).</summary>
    public IReadOnlySet<string> Loading => _loading;

    /// <summary>A row the view scrolls into view (reveal, keyboard moves); the view sets it back to null once scrolled (no <see cref="Changed"/>).</summary>
    public string? ScrollTarget { get; set; }

    /// <summary>The shown rows: the tree's, or the filter's matches.</summary>
    public IReadOnlyList<FileTree.Row> Rows => Tree?.Filter(_filter) ?? [];

    /// <summary>The state changed (raised through <c>post</c>, once for the changes made before it runs).</summary>
    public event Action? Changed;

    /// <summary>The sidebar's visibility changed (toggle, Open Folder, Close Folder): the app re-places its panel. Never for a width change.</summary>
    public event Action? SidebarChanged;

    /// <summary>A file operation was refused or failed: the app beeps.</summary>
    public event Action? Failed;

    // Folder and sidebar

    /// <summary>Open Folder: <paramref name="path"/> becomes the root (unless it already is) and the sidebar shows.</summary>
    public void OpenFolder(string path)
    {
        var folder = Normalized(path);
        var wasShown = SearchShown;
        var changed = !Same(folder, Root);
        if (changed)
        {
            Reset();
            Start(folder, []);
        }
        SetVisible(true);
        Persist();
        NotifyChanged();
        // A Search view that was showing searches the new folder (one that shows now ran in SetVisible).
        if (changed && wasShown) Search?.Refresh();
    }

    /// <summary>Close Folder: the watchers stop, the folder and its expanded folders leave the session, the sidebar hides.</summary>
    public void CloseFolder()
    {
        Reset();
        SetVisible(false);
        Persist();
        NotifyChanged();
    }

    /// <summary>
    /// Ctrl+Shift+E: shown on Search, it switches to the Explorer; else it shows or hides the sidebar (with no folder open,
    /// showing it shows the empty state).
    /// </summary>
    public void ToggleSidebar()
    {
        if (Visible && _view == SidebarView.Search) View = SidebarView.Explorer;
        else SetVisible(!Visible);
    }

    /// <summary>Ctrl+Shift+F (and the switcher): the sidebar shows on Search and its query field takes the keyboard.</summary>
    public void ShowSearch()
    {
        View = SidebarView.Search;
        SetVisible(true);
        Search?.RequestQueryFocus();
    }

    /// <summary>The divider drag, live: the panel frame is left alone.</summary>
    public void SetWidth(double value)
    {
        Width = Clamped(value);
        NotifyChanged();
    }

    /// <summary>The divider drag ended: the width is saved (the app saves its panel size beside it).</summary>
    public void EndResize() => Persist();

    // Tree

    public void Expand(string path)
    {
        if (Tree is not { } tree || Same(path, tree.Root) || tree.Expanded.Contains(path)) return;
        tree.Expanded.Add(path);
        if (!tree.Entries.ContainsKey(path)) Load(path, spinner: true);
        Persist();
        NotifyChanged();
    }

    /// <summary>The selection, when under the folder, moves to the folder.</summary>
    public void Collapse(string path)
    {
        if (Tree is not { } tree || !tree.Expanded.Remove(path)) return;
        if (_selection is { } selection && !Same(selection, path) && Inside(selection, path)) _selection = path;
        Persist();
        NotifyChanged();
    }

    public void Toggle(string path)
    {
        if (Tree?.Expanded.Contains(path) == true) Collapse(path);
        else Expand(path);
    }

    /// <summary>The selection moves to its top-level folder.</summary>
    public void CollapseAll()
    {
        if (Tree is not { } tree || tree.Expanded.Count == 0) return;
        tree.Expanded.Clear();
        if (_selection is { } path && Inside(path, tree.Root))
        {
            while (!Same(Parent(path), tree.Root) && !Same(path, tree.Root)) path = Parent(path);
            _selection = path;
        }
        Persist();
        NotifyChanged();
    }

    /// <summary>Lists every loaded folder again.</summary>
    public void Refresh()
    {
        if (Tree is { } tree) Refresh([.. tree.Entries.Keys]);
    }

    /// <summary>The active tab's file, when it is inside the root, is revealed (<see cref="Reveal"/>).</summary>
    public void RevealActiveTab()
    {
        if (_store.ActiveDocument is { Kind: DocumentKind.File, Path: { } path }) Reveal(path);
    }

    /// <summary>
    /// <paramref name="file"/>'s parents are expanded (listed when not loaded yet, in order), then its row is selected and
    /// scrolled to. Nothing when it is outside the root.
    /// </summary>
    public void Reveal(string file)
    {
        if (Tree is not { } tree || _opening || TreePath(file) is not { } path || Same(path, tree.Root)) return;
        if (Same(_selection, path) && IsShown(path, tree)) return;
        var chain = new List<string>();
        for (var folder = Parent(path); !Same(folder, tree.Root); folder = Parent(folder)) chain.Insert(0, folder);
        _revealing = path;
        tree.Expanded.UnionWith(chain);
        var unloaded = chain.Where(folder => !tree.Entries.ContainsKey(folder)).ToList();
        if (unloaded.Count == 0)
        {
            FinishReveal(path);
            return;
        }
        foreach (var folder in unloaded)
            Load(folder, spinner: true, then: folder == unloaded[^1] ? () => FinishReveal(path) : null);
        NotifyChanged();
    }

    // Clicks and keys

    /// <summary>A single click: the row is selected; a folder opens or closes, a file opens as the preview tab (the tree keeps the keyboard).</summary>
    public void Click(FileTree.Row row)
    {
        Selection = row.Path;
        if (row.IsDirectory) Toggle(row.Path);
        else _openPreview(row.Path, false);
    }

    /// <summary>A double click (added to the single click): a file's tab becomes permanent and the editor takes the keyboard.</summary>
    public void DoubleClick(FileTree.Row row)
    {
        if (!row.IsDirectory) _openPermanent(row.Path, true);
    }

    /// <summary>
    /// A tree key. False when it was not handled: Escape with neither a name field nor a filter (the app hides the panel),
    /// Backspace with no filter, and every other command while the name field is open.
    /// </summary>
    public bool Handle(ExplorerCommand command)
    {
        if (command == ExplorerCommand.Escape) return HandleEscape();
        if (NameField is not null) return false;
        switch (command)
        {
            case ExplorerCommand.Up: MoveSelection(-1); break;
            case ExplorerCommand.Down: MoveSelection(1); break;
            case ExplorerCommand.Left: CollapseOrAscend(); break;
            case ExplorerCommand.Right: ExpandOrDescend(); break;
            case ExplorerCommand.Open: OpenSelection(); break;
            case ExplorerCommand.Rename: BeginRename(); break;
            case ExplorerCommand.Delete: DeleteSelection(); break;
            case ExplorerCommand.Copy: CopySelection(); break;
            case ExplorerCommand.Cut: CutSelection(); break;
            case ExplorerCommand.Paste: Paste(); break;
            case ExplorerCommand.Backspace:
                if (_filter.Length == 0) return false;
                Filter = _filter[..^1];
                break;
        }
        return true;
    }

    /// <summary>Down (<paramref name="offset"/> 1) and Up (-1); with nothing selected, the first or the last row.</summary>
    public void MoveSelection(int offset)
    {
        var rows = Rows;
        if (rows.Count == 0) return;
        var current = IndexOf(_selection, rows);
        var index = current >= 0 ? Math.Clamp(current + offset, 0, rows.Count - 1) : offset > 0 ? 0 : rows.Count - 1;
        Select(rows[index].Path);
    }

    /// <summary>Right: a closed folder opens; an open one selects its first child.</summary>
    public void ExpandOrDescend()
    {
        var rows = Rows;
        if (IndexOf(_selection, rows) is not (>= 0 and var index) || !rows[index].IsDirectory) return;
        var row = rows[index];
        if (!row.Expanded) Expand(row.Path);
        else if (FileTree.FirstChild(row.Path, rows, Windows) is { } child) Select(child.Path);
    }

    /// <summary>Left: an open folder closes (not while filtering, where it shows its matches); else its folder is selected.</summary>
    public void CollapseOrAscend()
    {
        var rows = Rows;
        if (IndexOf(_selection, rows) is not (>= 0 and var index)) return;
        var row = rows[index];
        if (row.IsDirectory && row.Expanded && _filter.Length == 0) Collapse(row.Path);
        else if (FileTree.ParentRow(row.Path, rows, Windows) is { } parent) Select(parent.Path);
    }

    /// <summary>Open: a file opens as a permanent tab with the keyboard in the editor; a folder opens or closes.</summary>
    public void OpenSelection()
    {
        var rows = Rows;
        if (IndexOf(_selection, rows) is not (>= 0 and var index)) return;
        var row = rows[index];
        if (row.IsDirectory) Toggle(row.Path);
        else _openPermanent(row.Path, true);
    }

    /// <summary>Typing in the tree adds to the filter.</summary>
    public void Type(string text) => Filter = _filter + text;

    /// <summary>Esc: ends the name field, else clears the filter. False when it did neither (the app then hides the panel).</summary>
    public bool HandleEscape()
    {
        if (CancelNameField()) return true;
        if (_filter.Length == 0) return false;
        Filter = "";
        return true;
    }

    // Name field

    /// <summary>Rename: the selected row's name turns into a field.</summary>
    public void BeginRename()
    {
        if (_selection is not { } path || Tree is not { } tree || Same(path, tree.Root) || !Inside(path, tree.Root)) return;
        NameField = new NameFieldState(new NameTarget.Rename(path), Name(path), null);
        NotifyChanged();
    }

    /// <summary>New File / New Folder: a name field in the selected folder (the selected file's folder, else the root), which opens.</summary>
    public void BeginCreate(bool isDirectory)
    {
        if (Root is null) return;
        var folder = TargetFolder();
        Expand(folder);
        NameField = new NameFieldState(new NameTarget.Create(folder, isDirectory), "", null);
        NotifyChanged();
    }

    /// <summary>Ends the name field without a change. True when one was open.</summary>
    public bool CancelNameField()
    {
        if (NameField is null) return false;
        NameField = null;
        NotifyChanged();
        return true;
    }

    /// <summary>The name field's text as typed; clears its error.</summary>
    public void SetNameText(string text)
    {
        if (NameField is not { } field) return;
        NameField = field with { Text = text, Error = null };
        // The field shows its own text: only the error going away changes what is drawn.
        if (field.Error is not null) NotifyChanged();
    }

    /// <summary>
    /// Enter in the name field: renames, or creates the file or folder. A refused name keeps the field open with the reason;
    /// a new file opens as a permanent tab with the keyboard in the editor.
    /// </summary>
    public void CommitNameField()
    {
        if (NameField is not { } field) return;
        if (ExplorerPaths.ValidName(field.Text, Windows) is not { } name)
        {
            var trimmed = field.Text.Trim();
            ShowError(trimmed.Length == 0 ? "A file or folder name must be provided."
                : $"The name \"{trimmed}\" is not valid as a file or folder name.", field.Target);
            return;
        }
        switch (field.Target)
        {
            case NameTarget.Rename rename: CommitRename(rename.Path, name); break;
            case NameTarget.Create create: CommitCreate(name, create.Folder, create.IsDirectory); break;
        }
    }

    // File operations

    /// <summary>
    /// Delete: after the confirmation, the selected entry goes to the trash; open tabs under it are checked again (they show
    /// Missing, never closed).
    /// </summary>
    public void DeleteSelection()
    {
        if (_selection is not { } path || Tree is not { } tree || Same(path, tree.Root) || !Inside(path, tree.Root) || _confirming)
            return;
        if (_busy)
        {
            Failed?.Invoke();
            return;
        }
        var isDirectory = Rows.FirstOrDefault(row => Same(row.Path, path))?.IsDirectory ?? false;
        _confirming = true;
        _confirmDelete(path, isDirectory, confirmed =>
        {
            _confirming = false;
            if (confirmed) Trash(path);
        });
    }

    /// <summary>Copy in the tree.</summary>
    public void CopySelection() => SetClipboard(isCut: false);

    /// <summary>Cut in the tree.</summary>
    public void CutSelection() => SetClipboard(isCut: true);

    /// <summary>
    /// Paste in the tree: into the selected folder (the selected file's folder, else the root). A cut entry moves there
    /// (<see cref="ExplorerPaths.MoveCheck"/>); a copied one is copied (keeping its name when free, else a copy name).
    /// </summary>
    public void Paste()
    {
        if (Clipboard is not { } clipboard || Root is not { } root) return;
        if (!ExplorerPaths.IsMovableSource(clipboard.Path, root, Windows))
        {
            Failed?.Invoke();
            return;
        }
        var folder = TargetFolder();
        if (clipboard.IsCut)
        {
            Move(clipboard.Path, folder, ok =>
            {
                if (ok && Clipboard?.IsCut == true)
                {
                    Clipboard = null;
                    NotifyChanged();
                }
            });
            return;
        }
        var generation = _generation;
        _io.Copy(clipboard.Path, folder, root, result =>
        {
            if (generation != _generation || Tree is not { } tree) return;
            if (result.Path is not { } path)
            {
                Failed?.Invoke();
                return;
            }
            if (!Same(folder, tree.Root)) tree.Expanded.Add(folder);
            Refresh([folder], () => Select(path));
            Persist();
            NotifyChanged();
        });
    }

    /// <summary>
    /// A tree row dropped on <paramref name="folder"/> (a folder row, or the root): moves it there. False when refused. The
    /// dragged path comes from data any app can write: it must be a plain absolute path of a row shown in the tree, and
    /// <paramref name="folder"/> the root or a folder row shown in it.
    /// </summary>
    public bool Drop(string path, string folder)
    {
        var rows = Rows;
        if (Root is not { } root || !ExplorerPaths.IsMovableSource(path, root, Windows)
            || rows.FirstOrDefault(row => Same(row.Path, path)) is not { } source)
            return false;
        var target = Same(folder, root) ? root : rows.FirstOrDefault(row => row.IsDirectory && Same(row.Path, folder))?.Path;
        return target is not null && Move(source.Path, target);
    }

    /// <summary><paramref name="path"/> relative to the root, with the platform's separators (Copy Relative Path); the path itself outside it.</summary>
    public string RelativePath(string path)
    {
        if (Root is not { } root || Same(path, root) || !Inside(path, root)) return path;
        var relative = path[ExplorerPaths.FolderPrefix(root, Windows).Length..];
        return Windows ? relative.Replace('/', '\\') : relative;
    }

    public void Dispose()
    {
        _generation++;
        _watcher.Dispose();
        Search?.Cancel();
    }

    // Helpers

    private void SetVisible(bool value)
    {
        if (value == Visible) return;
        var wasShown = SearchShown;
        Visible = value;
        Persist();
        NotifyChanged();
        SidebarChanged?.Invoke();
        if (!wasShown && SearchShown) Search?.Refresh();
    }

    /// <summary>The sidebar shows the Search view.</summary>
    private bool SearchShown => Visible && _view == SidebarView.Search;

    /// <summary>
    /// Opens <paramref name="folder"/> as the root with <paramref name="expanded"/> (absolute) folders expanded: the root and
    /// those folders are listed, shallowest first, then the session is written and the active tab revealed.
    /// </summary>
    private void Start(string folder, IReadOnlyList<string> expanded)
    {
        Root = folder;
        Tree = new FileTree(folder, Windows);
        Tree.Expanded.UnionWith(expanded);
        _opening = true;
        List<string> folders = [folder, .. ByDepth(Tree.Expanded)];
        foreach (var path in folders)
            Load(path, spinner: path == folder, then: path == folders[^1] ? FinishOpening : null);
        NotifyChanged();
    }

    private void FinishOpening()
    {
        _opening = false;
        Persist();
        RevealActiveTab();
    }

    /// <summary>No folder any more (state only: the caller writes the session and sets the visibility).</summary>
    private void Reset()
    {
        _generation++;
        Root = null;
        Tree = null;
        _selection = null;
        NameField = null;
        _filter = "";
        Clipboard = null;
        _loading.Clear();
        _pendingLoads.Clear();
        _opening = false;
        _revealing = null;
        ScrollTarget = null;
        WatchLoaded();
        Search?.Clear();
    }

    /// <summary>Lists <paramref name="folders"/> again, shallowest first. <paramref name="then"/> runs after the last one.</summary>
    private void Refresh(IReadOnlyCollection<string> folders, Action? then = null)
    {
        if (Root is null) return;
        var sorted = ByDepth(folders);
        foreach (var folder in sorted) Load(folder, then: folder == sorted[^1] ? then : null);
    }

    /// <summary>The folder watcher saw these folders change: the loaded ones among them are listed again.</summary>
    private void FoldersChanged(IReadOnlyCollection<string> folders)
    {
        if (Tree is not { } tree) return;
        var loaded = folders.Where(tree.Entries.ContainsKey).ToList();
        if (loaded.Count > 0) Refresh(loaded);
    }

    private void Load(string folder, bool spinner = false, Action? then = null)
    {
        var generation = _generation;
        if (spinner)
        {
            _pendingLoads.Add(folder);
            _schedule(SpinnerDelay, () =>
            {
                if (generation == _generation && _pendingLoads.Contains(folder) && _loading.Add(folder)) NotifyChanged();
            });
        }
        _io.List(folder, entries =>
        {
            if (generation != _generation) return;
            Merge(entries, folder);
            then?.Invoke();
        });
    }

    /// <summary>
    /// Merges a listing (null: it failed). The root failing to list (missing, unreadable) closes it, the sidebar keeping its
    /// visibility (the empty state). Another folder that failed, or is no longer a folder in its loaded parent, leaves the
    /// expanded folders.
    /// </summary>
    private void Merge(IReadOnlyList<FileTree.Entry>? entries, string folder)
    {
        _pendingLoads.Remove(folder);
        _loading.Remove(folder);
        if (Tree is not { } tree) return;
        var expandedBefore = tree.Expanded.ToHashSet(ExplorerPaths.PathComparer(Windows));
        if (Same(folder, tree.Root))
        {
            if (entries is null)
            {
                Reset();
                Persist();
                NotifyChanged();
                return;
            }
            tree.Merge(entries, folder);
        }
        else if (entries is not null && IsListed(folder, tree))
        {
            tree.Merge(entries, folder);
        }
        else
        {
            tree.Expanded.Remove(folder);
        }
        if (!tree.Expanded.SetEquals(expandedBefore)) Persist();
        WatchLoaded();
        NotifyChanged();
    }

    /// <summary>The folder watcher watches the loaded folders (the root and the expanded folders listed).</summary>
    private void WatchLoaded()
    {
        var folders = Tree?.Entries.Keys.ToHashSet(ExplorerPaths.PathComparer(Windows)) ?? new(ExplorerPaths.PathComparer(Windows));
        if (folders.SetEquals(_watchedFolders)) return;
        _watchedFolders = folders;
        _watcher.Watch(folders);
    }

    private void FinishReveal(string path)
    {
        if (!Same(_revealing, path)) return;
        _revealing = null;
        Persist();
        if (Tree is { } tree && IsShown(path, tree)) Select(path);
        NotifyChanged();
    }

    private void Select(string path)
    {
        _selection = path;
        ScrollTarget = path;
        NotifyChanged();
    }

    private void SetClipboard(bool isCut)
    {
        if (_selection is not { } path || Tree is not { } tree || Same(path, tree.Root) || !Inside(path, tree.Root)) return;
        Clipboard = new ClipboardEntry(path, isCut);
        NotifyChanged();
    }

    private void CommitRename(string path, string name)
    {
        var target = new NameTarget.Rename(path);
        var parent = Parent(path);
        var to = Child(parent, name);
        if (to == path)
        {
            CancelNameField();
            return;
        }
        // A change of case only is no clash.
        if (!name.Equals(Name(path), StringComparison.OrdinalIgnoreCase) && Names(parent).Contains(name))
        {
            ShowError(Taken(name), target);
            return;
        }
        var failure = $"\"{Name(path)}\" could not be renamed to \"{name}\".";
        var started = StartRelocate(path, to, ok =>
        {
            if (!ok)
            {
                ShowError(failure, target);
                return;
            }
            if (NameField?.Target == target) NameField = null;
            Moved(path, to);
        });
        // Another move or delete is in flight.
        if (!started) ShowError(failure, target);
    }

    private void CommitCreate(string name, string folder, bool isDirectory)
    {
        var target = new NameTarget.Create(folder, isDirectory);
        // Hidden entries (.git…) are not in the tree: the exclusive create refuses those (Exists).
        if (Names(folder).Contains(name))
        {
            ShowError(Taken(name), target);
            return;
        }
        var generation = _generation;
        void Done(ExplorerIO.Result result)
        {
            if (generation == _generation) Created(result, name, target);
        }
        if (isDirectory) _io.CreateFolder(name, folder, Done);
        else _io.CreateFile(name, folder, Done);
    }

    private void Created(ExplorerIO.Result result, string name, NameTarget.Create target)
    {
        if (result.Path is { } path)
        {
            if (NameField?.Target == target) NameField = null;
            Refresh([target.Folder], () => Select(path));
            if (!target.IsDirectory) _openPermanent(path, true);
            NotifyChanged();
        }
        else
        {
            ShowError(result.Failure == ExplorerIO.Failure.Exists ? Taken(name) : $"\"{name}\" could not be created.", target);
        }
    }

    private void ShowError(string message, NameTarget target)
    {
        if (NameField is not { } field || field.Target != target) return;
        NameField = field with { Error = message };
        NotifyChanged();
    }

    /// <summary>
    /// Moves <paramref name="source"/> into <paramref name="folder"/> (cut and paste, drag and drop) through the app's
    /// relocate. False, with nothing moved, when <see cref="ExplorerPaths.MoveCheck"/> refuses it (<see cref="Failed"/>,
    /// except for a move onto its own folder) or another move or delete is in flight.
    /// </summary>
    private bool Move(string source, string folder, Action<bool>? done = null)
    {
        if (Root is not { } root) return false;
        if (ExplorerPaths.MoveCheck(source, folder, root, Names(folder), Windows) is { } refusal)
        {
            if (refusal != ExplorerPaths.Refusal.SameFolder) Failed?.Invoke();
            return false;
        }
        var to = Child(folder, Name(source));
        return StartRelocate(source, to, ok =>
        {
            if (ok)
            {
                // Into a closed folder: it opens, so the moved entry shows.
                if (Tree is { } tree && !Same(folder, tree.Root)) tree.Expanded.Add(folder);
                Moved(source, to);
            }
            else
            {
                Failed?.Invoke();
            }
            done?.Invoke(ok);
        });
    }

    /// <summary>
    /// Stops the folder watches at <paramref name="from"/> or inside it (a handle there blocks the move on Windows), then
    /// calls the app's relocate. In its completion the watches come back and, unless the folder was closed or changed
    /// meanwhile, <paramref name="done"/> runs; a failed move lists both parents again. False, with nothing started, when
    /// another move or delete is in flight.
    /// </summary>
    private bool StartRelocate(string from, string to, Action<bool> done)
    {
        if (_busy)
        {
            Failed?.Invoke();
            return false;
        }
        _busy = true;
        var generation = _generation;
        After(_watcher.SuspendAsync(from), () => _relocate(from, to, ok =>
        {
            _busy = false;
            _watcher.Resume();
            if (generation != _generation) return;
            done(ok);
            if (!ok) Refresh([Parent(from), Parent(to)]);
            NotifyChanged();
        }));
        return true;
    }

    /// <summary>The confirmed delete: watches under it stop, the trash, the tabs under it checked again, the watches back.</summary>
    private void Trash(string path)
    {
        if (_busy)
        {
            Failed?.Invoke();
            return;
        }
        _busy = true;
        var generation = _generation;
        After(Task.WhenAll(_watcher.SuspendAsync(path), _store.SuspendWatchesAsync(path)), () => _io.Trash(path, ok =>
        {
            if (ok) _store.Recheck(path);
            _store.ResumeWatches();
            _watcher.Resume();
            _busy = false;
            if (!ok)
            {
                Failed?.Invoke();
                return;
            }
            if (generation != _generation) return;
            if (_selection is { } selection && Inside(selection, path)) _selection = null;
            if (Clipboard is { } clipboard && Inside(clipboard.Path, path)) Clipboard = null;
            Refresh([Parent(path)]);
            NotifyChanged();
        }));
    }

    /// <summary>
    /// After a rename or move: the selection, the clipboard and the expanded folders follow it, both parents and the moved
    /// expanded folders are listed again, and the moved entry is selected.
    /// </summary>
    private void Moved(string from, string to)
    {
        if (Tree is not { } tree) return;
        if (_selection is { } selection && ExplorerPaths.Relocated(selection, from, to, Windows) is { } moved) _selection = moved;
        if (Clipboard is { } clipboard && ExplorerPaths.Relocated(clipboard.Path, from, to, Windows) is { } path)
            Clipboard = clipboard with { Path = path };
        var movedExpanded = tree.Expanded.Select(folder => ExplorerPaths.Relocated(folder, from, to, Windows)).OfType<string>().ToList();
        tree.Expanded.RemoveWhere(folder => ExplorerPaths.Relocated(folder, from, to, Windows) is not null);
        tree.Expanded.UnionWith(movedExpanded);
        // Saved once listed: until its parent lists the new name, a moved expanded folder is not shown (not saved).
        Refresh([Parent(from), Parent(to), .. movedExpanded], () =>
        {
            Select(to);
            Persist();
        });
        NotifyChanged();
    }

    /// <summary>
    /// Writes the sidebar's state into the session: each key only when it differs from its default (visible: from "shown
    /// iff a folder is open"); nothing at all when every key is default. The expanded folders saved are the shown ones.
    /// </summary>
    private void Persist()
    {
        if (_opening) return;
        List<string>? expanded = null;
        if (Tree is { } tree)
            expanded = [.. tree.Expanded.Where(folder => IsShown(folder, tree)).Select(SessionPath).OfType<string>().Order(StringComparer.Ordinal)];
        var session = new ExplorerSession
        {
            Folder = Root,
            Expanded = expanded is { Count: > 0 } ? expanded : null,
            Visible = Visible == (Root is not null) ? null : Visible,
            Width = Width == DefaultWidth ? null : Width,
        };
        _store.Explorer = Equals(session, new ExplorerSession()) ? null : session;
    }

    /// <summary><paramref name="file"/> (a tab's path) spelled under the root, or null when outside it (compared through symlinks too).</summary>
    private string? TreePath(string file)
    {
        if (Root is not { } root) return null;
        var normalized = Normalized(file);
        return ExplorerPaths.Relocated(normalized, root, root, Windows)
            ?? ExplorerPaths.Relocated(Resolved(normalized), Resolved(root), root, Windows);
    }

    /// <summary>True when <paramref name="path"/> is in its loaded parent's entries and every folder above it (under the root) is expanded.</summary>
    private static bool IsShown(string path, FileTree tree)
    {
        if (Same(path, tree.Root) || !Inside(path, tree.Root)) return false;
        var parent = Parent(path);
        var name = Name(path);
        if (!tree.Entries.TryGetValue(parent, out var entries) || !entries.Any(entry => SameName(entry.Name, name))) return false;
        return Same(parent, tree.Root) || (tree.Expanded.Contains(parent) && IsShown(parent, tree));
    }

    /// <summary>True when <paramref name="folder"/>'s parent is loaded and lists it as a folder.</summary>
    private static bool IsListed(string folder, FileTree tree)
    {
        var name = Name(folder);
        return tree.Entries.TryGetValue(Parent(folder), out var entries) && entries.Any(entry => entry.IsDirectory && SameName(entry.Name, name));
    }

    /// <summary>The selected folder (the selected file's folder), else the root.</summary>
    private string TargetFolder()
    {
        var rows = Rows;
        if (IndexOf(_selection, rows) is >= 0 and var index)
            return rows[index].IsDirectory ? rows[index].Path : Parent(rows[index].Path);
        return Root ?? "";
    }

    /// <summary>The loaded entries' names in <paramref name="folder"/>, compared ignoring case.</summary>
    private HashSet<string> Names(string folder) =>
        new(Tree is { } tree && tree.Entries.TryGetValue(folder, out var entries) ? entries.Select(entry => entry.Name) : [],
            StringComparer.OrdinalIgnoreCase);

    /// <summary><paramref name="path"/> relative to the root with "/" separators, for the session; null for the root itself or outside it.</summary>
    private string? SessionPath(string path)
    {
        if (Root is not { } root || Same(path, root) || !Inside(path, root)) return null;
        var relative = path[ExplorerPaths.FolderPrefix(root, Windows).Length..];
        return Windows ? relative.Replace('\\', '/') : relative;
    }

    private void After(Task task, Action then) =>
        task.ContinueWith(_ => _post(then), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    private void NotifyChanged()
    {
        if (_changePosted) return;
        _changePosted = true;
        _post(() =>
        {
            _changePosted = false;
            Changed?.Invoke();
        });
    }

    /// <summary>
    /// The saved expanded folders (relative, "/" separators; also "\" on Windows) as absolute paths under
    /// <paramref name="root"/>; ones that are empty or rooted, or have an empty, "." or ".." segment (or a ":" on Windows),
    /// are dropped.
    /// </summary>
    private static List<string> RestoredExpanded(IReadOnlyList<string> saved, string root)
    {
        var result = new List<string>();
        foreach (var relative in saved)
        {
            if (relative.Length == 0 || ExplorerPaths.IsSeparator(relative[0], Windows)) continue;
            var segments = Windows ? relative.Split('/', '\\') : relative.Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment == "." || segment == ".."
                || (Windows && segment.Contains(':', StringComparison.Ordinal))))
                continue;
            var path = ExplorerPaths.FolderPrefix(root, Windows) + string.Join(Windows ? '\\' : '/', segments);
            if (Inside(path, root)) result.Add(path);
        }
        return result;
    }

    private static string Taken(string name) =>
        $"A file or folder \"{name}\" already exists at this location. Please choose a different name.";

    private static double Clamped(double width) =>
        double.IsFinite(width) ? Math.Clamp(width, MinWidth, MaxWidth) : DefaultWidth;

    /// <summary>Full ("." and ".." removed), without a trailing separator (but a root's); symlinks kept.</summary>
    private static string Normalized(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
        {
            return path;
        }
    }

    /// <summary><paramref name="path"/> (a full path) with each symlink on the way replaced by its target; unchanged parts kept.</summary>
    private static string Resolved(string path)
    {
        var current = Path.GetPathRoot(path) ?? "";
        foreach (var name in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, name);
            try
            {
                current = Directory.ResolveLinkTarget(next, returnFinalTarget: true)?.FullName ?? next;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                current = next;
            }
        }
        return current;
    }

    private static List<string> ByDepth(IEnumerable<string> paths) =>
        [.. paths.Distinct(ExplorerPaths.PathComparer(Windows))
            .OrderBy(path => path.Count(c => ExplorerPaths.IsSeparator(c, Windows)))
            .ThenBy(path => path, StringComparer.Ordinal)];

    private static int IndexOf(string? path, IReadOnlyList<FileTree.Row> rows)
    {
        if (path is null) return -1;
        for (var i = 0; i < rows.Count; i++)
            if (Same(rows[i].Path, path)) return i;
        return -1;
    }

    /// <summary>The folder holding <paramref name="path"/>: a root such as "/" or "C:\" for its children.</summary>
    private static string Parent(string path)
    {
        var cut = ExplorerPaths.LastSeparator(path, Windows);
        if (cut < 0) return path;
        var parent = path[..cut];
        return parent.Length == 0 || parent.EndsWith(':') ? path[..(cut + 1)] : parent;
    }

    private static string Name(string path) => path[(ExplorerPaths.LastSeparator(path, Windows) + 1)..];

    private static string Child(string folder, string name) => ExplorerPaths.FolderPrefix(folder, Windows) + name;

    private static bool Same(string? a, string? b) =>
        a is null || b is null ? a == b : ExplorerPaths.SamePath(a, b, Windows);

    private static bool Inside(string path, string root) => ExplorerPaths.IsInside(path, root, Windows);

    private static bool SameName(string a, string b) =>
        a.Equals(b, Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
