// The Explorer sidebar. Mac: App/Explorer/ExplorerView.swift; Windows: Panel/ExplorerView.xaml.cs. The rows come from
// ExplorerController (FlyPad.Core): a Gtk.ListView over a Gtk.StringList of row keys (paths), updated with one Splice of the
// changed middle on every change, so the scroll position and the row under the pointer survive a refresh.
using System.Diagnostics;
using System.Text;
using FlyPad.Core.Explorer;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

/// <summary>
/// The open folder's header and tree, or an Open Folder button when no folder is open. A click selects the row and opens it
/// (a file as the preview tab) in the click itself, and the tree keeps the keyboard; a double click adds "make permanent"
/// (both handled, never exclusive). Rows drag with a private content type, so only a drag from this tree is a move (files
/// from Files fall through to the panel's own drop, which opens them as tabs). Tree keys (Linux, as VS Code): Enter opens,
/// F2 renames, Delete deletes, arrows navigate, expand and collapse, Ctrl+C/X/V copy, cut and paste, typing filters and
/// Backspace edits the filter. The rename / new name field is an inline entry in its row; it commits on Enter and when it
/// loses the keyboard. Esc goes through <see cref="HandleEscape"/>. UI thread only.
/// </summary>
internal sealed class ExplorerView
{
    /// <summary>The private drag type of a tree row (its path, UTF-8); the macOS and Windows apps use the same identifier.</summary>
    private const string RowType = "com.math2it.flypad.tree-row";
    /// <summary>The key of the new name's row (New File / New Folder); never a path (paths are absolute). No NUL: the key goes
    /// through a Gtk.StringObject, a C string.</summary>
    private const string CreateKey = ":new";
    /// <summary>The indent of one tree level, in px.</summary>
    private const int Indent = 12;
    private const string GroupName = "explorer";
    /// <summary>A focus loss this soon after the name field opened is the menu that began it giving the keyboard back: the field takes it again.</summary>
    private static readonly TimeSpan FieldSettle = TimeSpan.FromMilliseconds(400);

    private readonly ExplorerController _controller;
    private readonly Func<IDisposable> _beginBusy;
    private readonly Gtk.StringList _keys = Gtk.StringList.New([]);
    private readonly Gtk.SingleSelection _selection;
    private readonly Gtk.ListView _list;
    private readonly Gtk.Label _title = Gtk.Label.New("Explorer");
    private readonly Gtk.Box _headerActions = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
    private readonly Gtk.Stack _stack = Gtk.Stack.New();
    private readonly Gtk.Box _treeArea = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Gtk.Box _filterBar = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
    private readonly Gtk.Label _filterText = Gtk.Label.New("");
    private readonly Gtk.Spinner _rootSpinner = Gtk.Spinner.New();
    private readonly Gtk.Label _noMatches = Gtk.Label.New("No matches");
    private readonly Gio.SimpleActionGroup _actions = Gio.SimpleActionGroup.New();
    private readonly Gio.SimpleAction _closeFolder;
    private readonly Gio.SimpleAction _paste;
    private Gtk.PopoverMenu? _menu;
    /// <summary>What the open context menu acts on: a row's path, or null for the folder itself (the empty space).</summary>
    private string? _menuTarget;
    /// <summary>The shown keys, in order (what <see cref="_keys"/> holds).</summary>
    private List<string> _shown = [];
    /// <summary>The row of each shown key.</summary>
    private readonly Dictionary<string, FileTree.Row> _rows = new(StringComparer.Ordinal);
    /// <summary>Every row widget set up by the factory, by its list item's handle.</summary>
    private readonly Dictionary<nint, Cell> _cells = [];
    /// <summary>The path of the row being dragged from this tree; a drop accepts only this one (the payload can be forged).</summary>
    private string? _dragging;
    /// <summary>What the open name field edits (<see cref="FieldKey"/>), once it was focused; null without a field.</summary>
    private string? _editingKey;
    /// <summary>The last error the name field showed (a new one focuses the field again).</summary>
    private string? _editingError;
    private long _fieldOpenedAt;
    /// <summary>Enter or Esc already ended (or is ending) the current name field: losing the keyboard then commits nothing.</summary>
    private bool _fieldEnded;
    /// <summary>Esc, or Enter on a rename, ended the name field: the selected row takes the keyboard once the field closes.</summary>
    private bool _refocusOnClose;
    /// <summary>A tree key or typed text changed the rows or the selection: the selected row takes the keyboard after the sync.</summary>
    private bool _keyMoved;
    /// <summary>The row to scroll into view once the list can scroll (<see cref="ScrollToKey"/>); the newest request wins.</summary>
    private (string Key, Gtk.ListScrollFlags Flags)? _pendingScroll;
    /// <summary>A tick callback is waiting for the list to be mapped and laid out.</summary>
    private bool _scrollWaiting;
    /// <summary>The name field still wants the keyboard (true: select its name too); null when it has it or is closed.</summary>
    private bool? _fieldFocus;
    /// <summary>The folder the last sync showed (a new one drops a pending scroll).</summary>
    private string? _syncedRoot;

    /// <param name="beginBusy">Keeps the panel up while a menu of the view is open.</param>
    public ExplorerView(ExplorerController controller, Func<IDisposable> beginBusy)
    {
        _controller = controller;
        _beginBusy = beginBusy;
        _selection = Gtk.SingleSelection.New(_keys);
        _selection.SetAutoselect(false);
        _selection.SetCanUnselect(true);

        _closeFolder = AddAction("closefolder", () => _controller.CloseFolder());
        _paste = AddAction("paste", () => OnTarget(controller => controller.Paste()));
        AddAction("openfolder", () => OpenFolderRequested?.Invoke());
        AddAction("newfile", () => Later(controller =>
        {
            controller.Selection = _menuTarget;
            controller.BeginCreate(isDirectory: false);
        }));
        AddAction("newfolder", () => Later(controller =>
        {
            controller.Selection = _menuTarget;
            controller.BeginCreate(isDirectory: true);
        }));
        AddAction("reveal", () =>
        {
            if ((_menuTarget ?? _controller.Root) is { } path) ShellActions.ShowInFiles(path);
        });
        AddAction("cut", () => OnTarget(controller => controller.CutSelection()));
        AddAction("copy", () => OnTarget(controller => controller.CopySelection()));
        AddAction("copypath", () =>
        {
            if ((_menuTarget ?? _controller.Root) is { } path) ShellActions.CopyText(path);
        });
        AddAction("copyrelative", () =>
        {
            if (_menuTarget is { } path) ShellActions.CopyText(_controller.RelativePath(path));
        });
        AddAction("rename", () => Later(controller =>
        {
            controller.Selection = _menuTarget;
            controller.BeginRename();
        }));
        AddAction("delete", () => OnTarget(controller => controller.DeleteSelection()));

        Widget = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        Widget.AddCssClass("fp-explorer");
        // The rows' labels expand: without this the sidebar would take the free width from the editor.
        Widget.SetHexpand(false);
        Widget.InsertActionGroup(GroupName, _actions);
        Widget.Append(BuildHeader());
        Widget.Append(Gtk.Separator.New(Gtk.Orientation.Horizontal));

        _stack.AddNamed(BuildEmptyState(), "empty");
        var factory = Gtk.SignalListItemFactory.New();
        factory.OnSetup += (_, args) => Busy.Safe("explorer row setup", () => Setup((Gtk.ListItem)args.Object));
        factory.OnBind += (_, args) => Busy.Safe("explorer row bind", () => Bind((Gtk.ListItem)args.Object));
        factory.OnUnbind += (_, args) => Busy.Safe("explorer row unbind", () => Unbind((Gtk.ListItem)args.Object));
        factory.OnTeardown += (_, args) => Busy.Safe("explorer row teardown", () => Teardown((Gtk.ListItem)args.Object));
        _list = Gtk.ListView.New(_selection, factory);
        _list.AddCssClass("fp-tree");
        // A scroll asked for while the list was hidden runs once it shows.
        _list.OnMap += (_, _) => Busy.Safe("explorer map", () =>
        {
            if (_pendingScroll is { } pending) ScrollToKey(pending.Key, pending.Flags);
        });
        _stack.AddNamed(BuildTreeArea(), "tree");
        _stack.SetVexpand(true);
        // The empty state's width never counts while the tree shows (and the other way round).
        _stack.SetHhomogeneous(false);
        Widget.Append(_stack);

        _controller.Changed += () => Busy.Safe("explorer sync", Sync);
        Sync();
    }

    /// <summary>The view's root widget.</summary>
    public Gtk.Box Widget { get; }

    /// <summary>Open Folder… (the "⋯" menu, the empty state's button): the host shows its folder picker.</summary>
    public event Action? OpenFolderRequested;

    /// <summary>True while the keyboard is in the view (a row, the name field, the header's buttons).</summary>
    public bool HasKeyboardFocus => Widget.GetStateFlags().HasFlag(Gtk.StateFlags.FocusWithin);

    /// <summary>Esc belongs to the Explorer: its name field is open, or its shown tree is filtered (a filter left on the tree
    /// hidden under the Search view does not hold Esc).</summary>
    public bool TakesEscape => _controller.NameField is not null
        || _controller is { Visible: true, View: ExplorerController.SidebarView.Explorer, Filter.Length: > 0 };

    /// <summary>
    /// Esc, in the controller's order: ends the name field (the row takes the keyboard back), else clears the filter. False
    /// when it did neither: the host then hides the panel.
    /// </summary>
    public bool HandleEscape()
    {
        if (_controller.NameField is not null)
        {
            _fieldEnded = true;
            _refocusOnClose = HasKeyboardFocus;
        }
        return _controller.HandleEscape();
    }

    // Header, empty state and tree area

    private Gtk.Box BuildHeader()
    {
        var header = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
        header.AddCssClass("fp-explorer-header");
        _title.AddCssClass("heading");
        _title.SetXalign(0);
        _title.SetEllipsize(Pango.EllipsizeMode.End);
        _title.SetSingleLineMode(true);
        // A long folder name never asks for more width than the sidebar has (the label still fills what it gets).
        _title.SetMaxWidthChars(4);
        _title.SetHexpand(true);
        header.Append(_title);

        _headerActions.Append(HeaderButton("document-new-symbolic", "New File\u2026", () => _controller.BeginCreate(isDirectory: false)));
        _headerActions.Append(HeaderButton("folder-new-symbolic", "New Folder\u2026", () => _controller.BeginCreate(isDirectory: true)));
        _headerActions.Append(HeaderButton("view-refresh-symbolic", "Refresh Explorer", _controller.Refresh));
        _headerActions.Append(HeaderButton("pan-up-symbolic", "Collapse Folders in Explorer", _controller.CollapseAll));
        header.Append(_headerActions);

        var more = Gtk.MenuButton.New();
        more.SetIconName("view-more-symbolic");
        more.SetTooltipText("More Actions");
        more.SetFocusOnClick(false);
        more.AddCssClass("flat");
        more.AddCssClass("fp-tool");
        var model = Gio.Menu.New();
        model.Append("Open Folder\u2026", $"{GroupName}.openfolder");
        model.Append("Close Folder", $"{GroupName}.closefolder");
        var popover = Gtk.PopoverMenu.NewFromModel(model);
        // On the popover itself, as TabMenu does: the lookup through the parents may not reach the group.
        popover.InsertActionGroup(GroupName, _actions);
        Busy.Track(popover, _beginBusy);
        more.SetPopover(popover);
        header.Append(more);
        return header;
    }

    private static Gtk.Button HeaderButton(string icon, string tooltip, Action action)
    {
        var button = Gtk.Button.NewFromIconName(icon);
        button.SetTooltipText(tooltip);
        button.SetFocusOnClick(false);
        button.AddCssClass("flat");
        button.AddCssClass("fp-tool");
        button.OnClicked += (_, _) => Busy.Safe("explorer header button", action);
        return button;
    }

    private Gtk.Box BuildEmptyState()
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        box.AddCssClass("fp-explorer-empty");
        box.SetValign(Gtk.Align.Start);
        var note = Gtk.Label.New("You have not yet opened a folder.");
        note.AddCssClass("dim-label");
        note.SetWrap(true);
        note.SetJustify(Gtk.Justification.Center);
        note.SetMaxWidthChars(12);
        box.Append(note);
        var open = Gtk.Button.NewWithLabel("Open Folder");
        open.SetHalign(Gtk.Align.Center);
        open.AddCssClass("suggested-action");
        open.OnClicked += (_, _) => Busy.Safe("explorer open folder", () => OpenFolderRequested?.Invoke());
        box.Append(open);
        return box;
    }

    private Gtk.Box BuildTreeArea()
    {
        // The filter typed in the tree: a label (the tree keeps the keyboard, so Up and Down walk the matches).
        _filterBar.AddCssClass("fp-filter");
        var icon = Gtk.Image.NewFromIconName("system-search-symbolic");
        icon.AddCssClass("dim-label");
        _filterBar.Append(icon);
        _filterText.SetXalign(0);
        _filterText.SetEllipsize(Pango.EllipsizeMode.End);
        _filterText.SetMaxWidthChars(4);
        _filterText.SetHexpand(true);
        _filterBar.Append(_filterText);
        var clear = Gtk.Button.NewFromIconName("window-close-symbolic");
        clear.SetTooltipText("Clear Filter (Esc)");
        clear.SetFocusOnClick(false);
        clear.AddCssClass("flat");
        clear.AddCssClass("circular");
        clear.AddCssClass("fp-filter-clear");
        clear.OnClicked += (_, _) => Busy.Safe("explorer clear filter", () => _controller.Filter = "");
        _filterBar.Append(clear);
        _filterBar.SetVisible(false);
        _treeArea.Append(_filterBar);

        _rootSpinner.SetHalign(Gtk.Align.Start);
        _rootSpinner.SetMarginStart(8);
        _rootSpinner.SetMarginTop(8);
        _rootSpinner.SetVisible(false);
        _treeArea.Append(_rootSpinner);
        _noMatches.AddCssClass("dim-label");
        _noMatches.SetXalign(0);
        _noMatches.SetMarginStart(10);
        _noMatches.SetMarginTop(8);
        _noMatches.SetMarginBottom(8);
        _noMatches.SetVisible(false);
        _treeArea.Append(_noMatches);

        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroller.SetChild(_list);
        scroller.SetVexpand(true);
        _treeArea.Append(scroller);

        // Keys before the list's own bindings, so its arrows never move a focus or selection the controller does not know.
        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (_, args) =>
        {
            var handled = false;
            Busy.Safe("explorer key", () => handled = TreeKey(args.Keyval, args.State));
            return handled;
        };
        _list.AddController(keys);

        // Right-click: a row's menu, or the folder's on the empty space.
        var menuClick = Gtk.GestureClick.New();
        menuClick.SetButton(3);
        menuClick.OnPressed += (_, args) => Busy.Safe("explorer menu", () => PopupMenu(args.X, args.Y));
        _treeArea.AddController(menuClick);

        // A row dropped on the empty space below the rows moves into the folder itself (a drop on a row is the row's).
        _list.AddController(DropTarget(() => _controller.Root));
        return _treeArea;
    }

    // Sync

    /// <summary>Brings the header, the rows, the selection, the name field and the keyboard up to the controller's state.</summary>
    private void Sync()
    {
        var root = _controller.Root;
        if (!string.Equals(root, _syncedRoot, StringComparison.Ordinal)) _pendingScroll = null;
        _syncedRoot = root;
        _title.SetText(root is null ? "Explorer" : FolderName(root));
        _title.SetTooltipText(root);
        _headerActions.SetVisible(root is not null);
        _closeFolder.SetEnabled(root is not null);
        _stack.SetVisibleChildName(root is null ? "empty" : "tree");

        var rows = _controller.Rows;
        var filter = _controller.Filter;
        _filterBar.SetVisible(filter.Length > 0);
        if (_filterText.GetText() != filter) _filterText.SetText(filter);
        var rootLoading = root is not null && _controller.Loading.Contains(root);
        _rootSpinner.SetVisible(rootLoading);
        if (rootLoading) _rootSpinner.Start();
        else _rootSpinner.Stop();
        _noMatches.SetVisible(!rootLoading && rows.Count == 0 && filter.Length > 0);

        var field = _controller.NameField;
        var fieldClosed = field is null && _editingKey is not null;
        var wanted = Wanted(rows, field, root);
        _rows.Clear();
        foreach (var row in wanted) _rows[row.Path] = row;
        Splice(wanted.ConvertAll(row => row.Path));

        // Keys that stayed are not bound again: their chevron, indent, state and field are refreshed here. Each cell's key is
        // read again from its list item, so a cell whose key was lost (an unbind or bind out of order) never stays blank.
        foreach (var cell in _cells.Values)
        {
            if (cell.Item is not { } item) continue;
            var had = cell.Key is not null;
            cell.Key = ShownKey(item);
            if (cell.Key is not null) Show(cell);
            else if (had) Clear(cell);
        }

        _selection.SetSelected(IndexOf(_controller.Selection));
        if (_controller.ScrollTarget is { } target && IndexOf(target) != Gtk.Constants.INVALID_LIST_POSITION)
        {
            _controller.ScrollTarget = null;
            ScrollToKey(target, Gtk.ListScrollFlags.None);
        }

        SyncField(field);
        if (_keyMoved || (fieldClosed && _refocusOnClose)) FocusSelectedRow();
        _keyMoved = false;
        if (field is null) _refocusOnClose = false;
    }

    /// <summary>The rows to show: the controller's, with the new name's row first in its folder (at the top for the root).</summary>
    private static List<FileTree.Row> Wanted(IReadOnlyList<FileTree.Row> rows, ExplorerController.NameFieldState? field, string? root)
    {
        var wanted = new List<FileTree.Row>(rows.Count + 1);
        wanted.AddRange(rows);
        if (field?.Target is ExplorerController.NameTarget.Create create && root is not null)
        {
            var index = 0;
            var depth = 0;
            if (!string.Equals(create.Folder, root, StringComparison.Ordinal))
            {
                for (var i = 0; i < rows.Count; i++)
                {
                    if (!string.Equals(rows[i].Path, create.Folder, StringComparison.Ordinal)) continue;
                    index = i + 1;
                    depth = rows[i].Depth + 1;
                    break;
                }
            }
            wanted.Insert(index, new FileTree.Row(CreateKey, "", depth, create.IsDirectory, false));
        }
        return wanted;
    }

    /// <summary>Replaces only the changed middle of the keys (common head and tail kept): one expand or collapse is one splice.</summary>
    private void Splice(List<string> keys)
    {
        var head = 0;
        while (head < _shown.Count && head < keys.Count && string.Equals(_shown[head], keys[head], StringComparison.Ordinal)) head++;
        var tail = 0;
        while (tail < _shown.Count - head && tail < keys.Count - head
            && string.Equals(_shown[^(tail + 1)], keys[^(tail + 1)], StringComparison.Ordinal)) tail++;
        var removed = _shown.Count - head - tail;
        var added = keys.GetRange(head, keys.Count - head - tail).ToArray();
        _shown = keys;
        if (removed > 0 || added.Length > 0) _keys.Splice((uint)head, (uint)removed, added);
    }

    private uint IndexOf(string? key)
    {
        if (key is null) return Gtk.Constants.INVALID_LIST_POSITION;
        var index = _shown.FindIndex(shown => string.Equals(shown, key, StringComparison.Ordinal));
        return index < 0 ? Gtk.Constants.INVALID_LIST_POSITION : (uint)index;
    }

    /// <summary>What the name field edits: a row's path, or the create target (never a path).</summary>
    private static string FieldKey(ExplorerController.NameFieldState field) => field.Target switch
    {
        ExplorerController.NameTarget.Create create => $"{CreateKey}\0{create.Folder}\0{create.IsDirectory}",
        ExplorerController.NameTarget.Rename rename => rename.Path,
        _ => "",
    };

    /// <summary>Focuses the name field when it opens and again when it shows a new error.</summary>
    private void SyncField(ExplorerController.NameFieldState? field)
    {
        if (field is null)
        {
            _editingKey = null;
            _editingError = null;
            _fieldFocus = null;
            return;
        }
        var key = FieldKey(field);
        var opened = !string.Equals(_editingKey, key, StringComparison.Ordinal);
        var newError = field.Error is not null && !string.Equals(field.Error, _editingError, StringComparison.Ordinal);
        _editingKey = key;
        _editingError = field.Error;
        if (!opened && !newError) return;
        if (opened) _fieldOpenedAt = Stopwatch.GetTimestamp();
        _fieldEnded = false;
        _refocusOnClose = false;
        // Kept until the field has the keyboard: after the scroll below, or when its row is bound (it may be off-screen).
        _fieldFocus = (_fieldFocus ?? false) || opened;
        var rowKey = field.Target is ExplorerController.NameTarget.Rename rename ? rename.Path : CreateKey;
        if (IndexOf(rowKey) != Gtk.Constants.INVALID_LIST_POSITION) ScrollToKey(rowKey, Gtk.ListScrollFlags.None);
        else PostFieldFocus();
    }

    /// <summary>After the list's layout pass (the row's widget is bound only once the list realized it), the name field
    /// takes the keyboard if it still wants it.</summary>
    private void PostFieldFocus()
    {
        if (_fieldFocus is null) return;
        Ui.Post(() => Busy.Safe("explorer name focus", () =>
        {
            if (_fieldFocus is { } select && FocusField(select)) _fieldFocus = null;
        }));
    }

    /// <param name="select">Select the name (without a file's extension, as VS Code); else the field keeps what was typed and its selection.</param>
    /// <returns>False when the field's row has no widget (not bound yet).</returns>
    private bool FocusField(bool select)
    {
        if (_cells.Values.FirstOrDefault(IsEditing) is not { } cell || _controller.NameField is not { } field) return false;
        cell.Entry.GrabFocus();
        if (!select) return true;
        var text = cell.Entry.GetText();
        var isFile = field.Target is ExplorerController.NameTarget.Rename && RowOf(cell) is { IsDirectory: false };
        var stem = isFile ? Path.GetFileNameWithoutExtension(text).Length : text.Length;
        cell.Entry.SelectRegion(0, stem > 0 ? stem : text.Length);
        return true;
    }

    /// <summary>The selected row takes the keyboard (scrolled into view), else the first row, else the list itself.</summary>
    private void FocusSelectedRow() => Ui.Post(() => Busy.Safe("explorer row focus", () =>
    {
        if (_controller.NameField is not null || _controller.Root is null) return;
        var index = IndexOf(_controller.Selection);
        if (index == Gtk.Constants.INVALID_LIST_POSITION && _shown.Count > 0) index = 0;
        // The list first: its scroll-to-focus moves the keyboard to the row within it.
        _list.GrabFocus();
        if (index != Gtk.Constants.INVALID_LIST_POSITION) ScrollToKey(_shown[(int)index], Gtk.ListScrollFlags.Focus);
    }));

    /// <summary>
    /// Scrolls <paramref name="key"/>'s row into view once the list is mapped and has a height (the newest request wins).
    /// A ScrollTo on a hidden or not yet laid out list breaks its viewport (it then makes only one row), as when a session
    /// restores into a hidden panel. A hidden list waits for its map signal; a mapped one with no height yet waits a few
    /// frames in a tick callback. The scroll itself is posted, so it comes after the frame's layout of a splice (before it,
    /// a row at the end is out of range).
    /// </summary>
    private void ScrollToKey(string key, Gtk.ListScrollFlags flags)
    {
        _pendingScroll = (key, flags);
        if (_scrollWaiting || !_list.GetMapped()) return;
        _scrollWaiting = true;
        _list.AddTickCallback((_, _) =>
        {
            var mapped = false;
            var ready = false;
            Busy.Safe("explorer scroll wait", () =>
            {
                mapped = _list.GetMapped();
                ready = ScrollReady();
            });
            // Hidden again: the map signal asks again (no tick every frame while hidden).
            if (mapped && !ready) return true;
            _scrollWaiting = false;
            if (ready) Ui.Post(() => Busy.Safe("explorer scroll", ApplyPendingScroll));
            return false;
        });
    }

    private bool ScrollReady() => _list.GetMapped() && _list.GetHeight() > 0;

    private void ApplyPendingScroll()
    {
        if (_pendingScroll is not { } pending) return;
        // Hidden again meanwhile: wait for the next show.
        if (!ScrollReady())
        {
            ScrollToKey(pending.Key, pending.Flags);
            return;
        }
        _pendingScroll = null;
        if (IndexOf(pending.Key) is var index && index != Gtk.Constants.INVALID_LIST_POSITION) _list.ScrollTo(index, pending.Flags, null);
        PostFieldFocus();
    }

    // Rows

    /// <summary>One recycled row widget: chevron, icon, name label or inline name entry, spinner, and the field's error under it.
    /// Its controllers are connected once, here.</summary>
    private sealed class Cell
    {
        public readonly Gtk.Box Root = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        public readonly Gtk.Box Box = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        public readonly Gtk.Image Chevron = Gtk.Image.New();
        public readonly Gtk.Image Icon = Gtk.Image.New();
        public readonly Gtk.Stack Title = Gtk.Stack.New();
        public readonly Gtk.Label Label = Gtk.Label.New(null);
        public readonly Gtk.Entry Entry = Gtk.Entry.New();
        public readonly Gtk.Spinner Spinner = Gtk.Spinner.New();
        public readonly Gtk.Label Error = Gtk.Label.New(null);
        /// <summary>The list item this widget belongs to (from setup to teardown).</summary>
        public Gtk.ListItem? Item;
        /// <summary>The bound row's key (read from <see cref="Item"/> on every bind and sync); null while unbound.</summary>
        public string? Key;
        /// <summary>The name field (<see cref="FieldKey"/>) whose text this cell's entry holds; null when it holds none.</summary>
        public string? FieldKey;
        /// <summary>True while code sets the entry's text (not the user typing).</summary>
        public bool Setting;
    }

    private static nint HandleOf(Gtk.ListItem item) => item.Handle.DangerousGetHandle();

    private void Setup(Gtk.ListItem item)
    {
        // Not selectable or activatable: the list's own click handling stays out of the way (the controller owns the selection).
        item.SetSelectable(false);
        item.SetActivatable(false);
        var cell = new Cell();
        cell.Root.AddCssClass("fp-tree-cell");
        cell.Box.AddCssClass("fp-tree-row");
        cell.Chevron.SetPixelSize(12);
        cell.Chevron.AddCssClass("dim-label");
        cell.Icon.SetPixelSize(FileIconImages.Size);
        cell.Label.SetXalign(0);
        cell.Label.SetEllipsize(Pango.EllipsizeMode.Middle);
        cell.Label.SetHexpand(true);
        cell.Entry.SetHexpand(true);
        // A small minimum (the entry's default asks for about 20 characters), so a deep row never widens the sidebar.
        cell.Entry.SetWidthChars(4);
        cell.Entry.AddCssClass("fp-tree-entry");
        cell.Title.AddNamed(cell.Label, "label");
        cell.Title.AddNamed(cell.Entry, "entry");
        cell.Title.SetHexpand(true);
        cell.Title.SetHhomogeneous(false);
        cell.Spinner.SetVisible(false);
        cell.Box.Append(cell.Chevron);
        cell.Box.Append(cell.Icon);
        cell.Box.Append(cell.Title);
        cell.Box.Append(cell.Spinner);
        cell.Error.AddCssClass("error");
        cell.Error.AddCssClass("fp-tree-error");
        cell.Error.SetXalign(0);
        cell.Error.SetWrap(true);
        cell.Error.SetWrapMode(Pango.WrapMode.WordChar);
        cell.Error.SetVisible(false);
        cell.Root.Append(cell.Box);
        cell.Root.Append(cell.Error);

        var click = Gtk.GestureClick.New();
        click.SetButton(1);
        click.OnReleased += (_, args) => Busy.Safe("explorer row click", () =>
        {
            if (RowOf(cell) is not { } row || IsEditing(cell) || string.Equals(row.Path, CreateKey, StringComparison.Ordinal)) return;
            // On release (a press that starts a drag is not a click); the second click of a double click adds "make permanent".
            // A single click keeps the keyboard in the tree (on the selected row); a double click hands it to the editor.
            if (args.NPress == 1)
            {
                // The row's list item takes the keyboard now (the list's own click handling is off): an open name field
                // loses it, which commits it.
                cell.Root.GetParent()?.GrabFocus();
                _controller.Click(row);
            }
            else if (args.NPress == 2)
            {
                _controller.DoubleClick(row);
            }
        });
        cell.Box.AddController(click);

        var drag = Gtk.DragSource.New();
        drag.SetActions(Gdk.DragAction.Move);
        drag.OnPrepare += (_, _) =>
        {
            if (RowOf(cell) is not { } row || IsEditing(cell) || _controller.NameField is not null
                || string.Equals(row.Path, CreateKey, StringComparison.Ordinal))
                return null;
            _dragging = row.Path;
            using var bytes = GLib.Bytes.New(Encoding.UTF8.GetBytes(row.Path));
            return Gdk.ContentProvider.NewForBytes(RowType, bytes);
        };
        drag.OnDragEnd += (_, _) => _dragging = null;
        cell.Box.AddController(drag);

        // On a folder row: into it; on a file row: into the file's folder.
        cell.Box.AddController(DropTarget(() => RowOf(cell) is not { } row || string.Equals(row.Path, CreateKey, StringComparison.Ordinal)
            ? null
            : row.IsDirectory ? row.Path : Path.GetDirectoryName(row.Path)));

        cell.Entry.OnChanged += (entry, _) => Busy.Safe("explorer name text", () =>
        {
            if (!cell.Setting && IsEditing(cell)) _controller.SetNameText(entry.GetText());
        });
        cell.Entry.OnActivate += (entry, _) => Busy.Safe("explorer name commit", () => CommitField(entry.GetText()));
        var keys = Gtk.EventControllerKey.New();
        keys.OnKeyPressed += (_, args) =>
        {
            switch (args.Keyval)
            {
                case 0xff1b: // Escape
                    Busy.Safe("explorer name cancel", () => HandleEscape());
                    return true;
                case 0xff52: // Up
                case 0xff54: // Down
                    // The list's bindings would move the keyboard out of the field.
                    return true;
                default:
                    return false;
            }
        };
        cell.Entry.AddController(keys);
        var focus = Gtk.EventControllerFocus.New();
        focus.OnLeave += (_, _) => Busy.Safe("explorer name focus lost", () => FieldLostFocus(cell));
        cell.Entry.AddController(focus);

        item.SetChild(cell.Root);
        cell.Item = item;
        _cells[HandleOf(item)] = cell;
    }

    private void Bind(Gtk.ListItem item)
    {
        if (!_cells.TryGetValue(HandleOf(item), out var cell))
        {
            Log.Event("explorer row bind without cell");
            return;
        }
        cell.Item = item;
        cell.Key = ShownKey(item);
        if (cell.Key is null) Log.Event("explorer row bind without key");
        Show(cell);
        // The name field's row came into view after the focus request (bound by the scroll).
        if (IsEditing(cell)) PostFieldFocus();
    }

    private void Unbind(Gtk.ListItem item)
    {
        if (!_cells.TryGetValue(HandleOf(item), out var cell)) return;
        // An unbind that comes after the cell was bound to another row leaves that row alone.
        var key = ItemKey(item);
        if (key is not null && cell.Key is not null && !string.Equals(key, cell.Key, StringComparison.Ordinal)) return;
        cell.Key = null;
        Clear(cell);
    }

    private void Teardown(Gtk.ListItem item)
    {
        if (_cells.Remove(HandleOf(item), out var cell)) cell.Item = null;
    }

    /// <summary>The key of the item <paramref name="item"/> holds now; null when it holds none.</summary>
    private static string? ItemKey(Gtk.ListItem item) => (item.GetItem() as Gtk.StringObject)?.GetString();

    /// <summary>The key of the row <paramref name="item"/> shows: its item's, else the shown key at its position; null while unbound.</summary>
    private string? ShownKey(Gtk.ListItem item)
    {
        if (ItemKey(item) is { } key) return key;
        if (item.GetItem() is null) return null;
        var position = item.GetPosition();
        return position < _shown.Count ? _shown[(int)position] : null;
    }

    private FileTree.Row? RowOf(Cell cell) => cell.Key is { } key && _rows.TryGetValue(key, out var row) ? row : null;

    /// <summary>True when the cell's row is the one the name field edits (a rename, or the new name's row).</summary>
    private bool IsEditing(Cell cell)
    {
        if (cell.Key is not { } key) return false;
        return _controller.NameField?.Target switch
        {
            ExplorerController.NameTarget.Create => string.Equals(key, CreateKey, StringComparison.Ordinal),
            ExplorerController.NameTarget.Rename rename => string.Equals(key, rename.Path, StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>A recycled cell shows nothing of its previous row: no name, no field text, no state.</summary>
    private static void Clear(Cell cell)
    {
        cell.Label.SetText("");
        cell.Chevron.SetFromIconName(null);
        cell.Icon.Clear();
        cell.Title.SetVisibleChildName("label");
        ClearField(cell);
        cell.Spinner.Stop();
        cell.Spinner.SetVisible(false);
        cell.Box.RemoveCssClass("cut");
    }

    private static void ClearField(Cell cell)
    {
        if (cell.FieldKey is not null)
        {
            cell.FieldKey = null;
            cell.Setting = true;
            cell.Entry.SetText("");
            cell.Setting = false;
        }
        cell.Error.SetVisible(false);
    }

    /// <summary>Indent, chevron, icon, name, state and the inline field of a bound cell, from its row.</summary>
    private void Show(Cell cell)
    {
        if (RowOf(cell) is not { } row)
        {
            Clear(cell);
            return;
        }
        var isCreate = string.Equals(row.Path, CreateKey, StringComparison.Ordinal);
        cell.Chevron.SetMarginStart(row.Depth * Indent);
        // Files keep the chevron's place empty, so names line up.
        cell.Chevron.SetFromIconName(row.IsDirectory && !isCreate ? (row.Expanded ? "pan-down-symbolic" : "pan-end-symbolic") : null);
        FileIconImages.Apply(cell.Icon, isCreate ? "" : row.Name, row.IsDirectory, row.Expanded && !isCreate);
        if (cell.Label.GetText() != row.Name) cell.Label.SetText(row.Name);
        var loading = !isCreate && _controller.Loading.Contains(row.Path);
        if (loading != cell.Spinner.GetVisible())
        {
            cell.Spinner.SetVisible(loading);
            if (loading) cell.Spinner.Start();
            else cell.Spinner.Stop();
        }
        if (_controller.Clipboard is { IsCut: true } clipboard && string.Equals(clipboard.Path, row.Path, StringComparison.Ordinal))
            cell.Box.AddCssClass("cut");
        else
            cell.Box.RemoveCssClass("cut");

        var editing = IsEditing(cell);
        cell.Title.SetVisibleChildName(editing ? "entry" : "label");
        if (!editing || _controller.NameField is not { } field)
        {
            ClearField(cell);
            return;
        }
        // The field's text is set once per cell (later it is what was typed); a cell that takes the field over after a scroll
        // gets the text typed so far.
        var key = FieldKey(field);
        if (!string.Equals(cell.FieldKey, key, StringComparison.Ordinal))
        {
            cell.FieldKey = key;
            cell.Setting = true;
            cell.Entry.SetText(field.Text);
            cell.Setting = false;
        }
        cell.Error.SetVisible(field.Error is not null);
        if (field.Error is not null && cell.Error.GetText() != field.Error) cell.Error.SetText(field.Error);
    }

    // The name field

    /// <summary>Enter: commits the field. The row takes the keyboard back once it closes, except after a new file (its tab takes it).</summary>
    private void CommitField(string text)
    {
        if (_controller.NameField is not { } field) return;
        _fieldEnded = true;
        _refocusOnClose = field.Target is not ExplorerController.NameTarget.Create { IsDirectory: false };
        _controller.SetNameText(text);
        _controller.CommitNameField();
        // A name refused at once keeps the field open (its error focuses it again).
        if (_controller.NameField?.Error is not null)
        {
            _fieldEnded = false;
            _refocusOnClose = false;
        }
    }

    /// <summary>The name field losing the keyboard commits it (as VS Code); a name refused at once just closes the field.</summary>
    private void FieldLostFocus(Cell cell)
    {
        if (_fieldEnded || !IsEditing(cell) || _controller.NameField is null) return;
        if (Stopwatch.GetElapsedTime(_fieldOpenedAt) < FieldSettle)
        {
            Ui.Post(() => Busy.Safe("explorer name refocus", () =>
            {
                if (IsEditing(cell) && !_fieldEnded) cell.Entry.GrabFocus();
            }));
            return;
        }
        _fieldEnded = true;
        _controller.SetNameText(cell.Entry.GetText());
        _controller.CommitNameField();
        if (_controller.NameField?.Error is not null) _controller.CancelNameField();
    }

    // Keys

    /// <summary>
    /// A key in the tree (not in the name field): the tree keys go to the controller and are handled; typed text adds to the
    /// filter. False for the rest (and for Esc and Backspace when the controller did nothing with them).
    /// </summary>
    private bool TreeKey(uint keyval, Gdk.ModifierType state)
    {
        if (_controller.NameField is not null || _controller.Root is null) return false;
        var ctrl = state.HasFlag(Gdk.ModifierType.ControlMask);
        var shift = state.HasFlag(Gdk.ModifierType.ShiftMask);
        var alt = state.HasFlag(Gdk.ModifierType.AltMask);
        var super = state.HasFlag(Gdk.ModifierType.SuperMask) || state.HasFlag(Gdk.ModifierType.MetaMask);
        var plain = !ctrl && !shift && !alt && !super;
        var ctrlOnly = ctrl && !shift && !alt && !super;
        if (plain && keyval == 0xff1b) // Escape
        {
            if (!HandleEscape()) return false;
            MarkKeyMoved();
            return true;
        }
        ExplorerCommand? command = keyval switch
        {
            0xff52 when plain => ExplorerCommand.Up,
            0xff54 when plain => ExplorerCommand.Down,
            0xff51 when plain => ExplorerCommand.Left,
            0xff53 when plain => ExplorerCommand.Right,
            0xff0d or 0xff8d when plain => ExplorerCommand.Open, // Return, KP_Enter
            0xffbf when plain => ExplorerCommand.Rename, // F2
            0xffff when plain => ExplorerCommand.Delete,
            0xff08 when plain => ExplorerCommand.Backspace,
            0x63 or 0x43 when ctrlOnly => ExplorerCommand.Copy, // c, C
            0x78 or 0x58 when ctrlOnly => ExplorerCommand.Cut, // x, X
            0x76 or 0x56 when ctrlOnly => ExplorerCommand.Paste, // v, V
            _ => null,
        };
        if (command is { } tree)
        {
            // Backspace with no filter is not the tree's.
            if (!_controller.Handle(tree)) return false;
            if (tree is not (ExplorerCommand.Rename or ExplorerCommand.Open or ExplorerCommand.Delete)) MarkKeyMoved();
            return true;
        }
        // Text (not a Ctrl, Alt or Super shortcut; AltGr is no Alt here) adds to the filter.
        if (ctrl || alt || super) return false;
        var code = Gdk.Functions.KeyvalToUnicode(keyval);
        if (code == 0 || code > 0x10FFFF || char.IsControl((char)Math.Min(code, 0xFFFF))) return false;
        _controller.Type(char.ConvertFromUtf32((int)code));
        MarkKeyMoved();
        return true;
    }

    /// <summary>The next sync comes from a tree key: the selected row takes the keyboard.</summary>
    private void MarkKeyMoved()
    {
        _keyMoved = true;
        ClearKeyMovedLater();
    }

    /// <summary>A key that changed nothing raises no change: the mark is dropped after the change it posted (both
    /// go through <see cref="Ui.Post"/>, in order).</summary>
    private void ClearKeyMovedLater() => Ui.Post(() => _keyMoved = false);

    // The context menu

    private Gio.SimpleAction AddAction(string name, Action run)
    {
        var action = Gio.SimpleAction.New(name, null);
        action.OnActivate += (_, _) => Busy.Safe($"explorer menu {name}", run);
        _actions.AddAction(action);
        return action;
    }

    /// <summary>The row (or empty space) at (<paramref name="x"/>, <paramref name="y"/>) in the tree area gets its menu.</summary>
    private void PopupMenu(double x, double y)
    {
        if (_controller.Root is null || _controller.NameField is not null) return;
        var cell = _treeArea.Pick(x, y, Gtk.PickFlags.Default) is { } hit ? CellOf(hit) : null;
        if (cell is not null && (RowOf(cell) is not { } row || string.Equals(row.Path, CreateKey, StringComparison.Ordinal))) return;
        _menuTarget = cell is null ? null : RowOf(cell)!.Path;
        _paste.SetEnabled(_controller.Clipboard is not null);

        var menu = Gio.Menu.New();
        var create = Gio.Menu.New();
        create.Append("New File\u2026", $"{GroupName}.newfile");
        create.Append("New Folder\u2026", $"{GroupName}.newfolder");
        create.Append("Reveal in Files", $"{GroupName}.reveal");
        menu.AppendSection(null, create);
        var clipboard = Gio.Menu.New();
        if (_menuTarget is not null)
        {
            clipboard.Append("Cut", $"{GroupName}.cut");
            clipboard.Append("Copy", $"{GroupName}.copy");
        }
        clipboard.Append("Paste", $"{GroupName}.paste");
        menu.AppendSection(null, clipboard);
        var paths = Gio.Menu.New();
        paths.Append("Copy Path", $"{GroupName}.copypath");
        if (_menuTarget is not null) paths.Append("Copy Relative Path", $"{GroupName}.copyrelative");
        menu.AppendSection(null, paths);
        if (_menuTarget is not null)
        {
            var edit = Gio.Menu.New();
            edit.Append("Rename\u2026", $"{GroupName}.rename");
            edit.Append("Delete", $"{GroupName}.delete");
            menu.AppendSection(null, edit);
        }

        if (_menu is null)
        {
            _menu = Gtk.PopoverMenu.NewFromModel(null);
            _menu.SetHasArrow(false);
            _menu.SetHalign(Gtk.Align.Start);
            _menu.InsertActionGroup(GroupName, _actions);
            // Parented to the tree area, which never goes away (a recycled row would).
            _menu.SetParent(_treeArea);
            Busy.Track(_menu, _beginBusy);
        }
        else
        {
            _menu.Popdown();
        }
        _menu.SetMenuModel(menu);
        _menu.SetPointingTo(new Gdk.Rectangle { X = (int)x, Y = (int)y, Width = 1, Height = 1 });
        _menu.Popup();
    }

    private Cell? CellOf(Gtk.Widget widget)
    {
        foreach (var cell in _cells.Values)
        {
            if (cell.Key is not null && (widget.Handle.DangerousGetHandle() == cell.Root.Handle.DangerousGetHandle() || widget.IsAncestor(cell.Root)))
                return cell;
        }
        return null;
    }

    /// <summary>Selects the menu's target (a row, or nothing for the folder), then runs the action on the selection.</summary>
    private void OnTarget(Action<ExplorerController> action)
    {
        _controller.Selection = _menuTarget;
        action(_controller);
    }

    /// <summary>After the menu closed (it gives the keyboard back as it closes), so a name field keeps the keyboard.</summary>
    private void Later(Action<ExplorerController> action) => Ui.Post(() => Busy.Safe("explorer menu later", () => action(_controller)));

    // Drag and drop

    /// <summary>
    /// A drop target for a tree row: <paramref name="folder"/> says where it moves (null: nowhere). Only a drag that started
    /// in this tree (a local drag) is a move, and its path is the one remembered at its start.
    /// </summary>
    private Gtk.DropTargetAsync DropTarget(Func<string?> folder)
    {
        var drop = Gtk.DropTargetAsync.New(Gdk.ContentFormats.New([RowType]), Gdk.DragAction.Move);
        drop.OnDrop += (_, args) =>
        {
            var moved = false;
            Busy.Safe("explorer drop", () =>
            {
                if (args.Drop.GetDrag() is null || _dragging is not { } path || folder() is not { } target) return;
                moved = _controller.Drop(path, target);
                Log.Event(moved ? "explorer drop accepted" : "explorer drop refused");
            });
            args.Drop.Finish(moved ? Gdk.DragAction.Move : Gdk.DragAction.None);
            return true;
        };
        return drop;
    }

    // Helpers

    /// <summary>The folder's name; "/" shows itself.</summary>
    private static string FolderName(string root)
    {
        var name = Path.GetFileName(root);
        return name.Length > 0 ? name : root;
    }
}

/// <summary>
/// The colored file-type icons of the Explorer and the Search views: the icon name from the bundled map
/// (<see cref="FileIcons"/>), drawn from its pre-rendered 32 px PNG (<c>file-icons/png/&lt;name&gt;@2x.png</c> next to the
/// binary), so it stays sharp at scale 2. One texture per icon name, decoded once and shared by every row; a map or PNG that
/// does not load falls back to the theme's symbolic icons (logged once). UI thread only.
/// </summary>
internal static class FileIconImages
{
    /// <summary>The icon's size in a row, in logical px.</summary>
    public const int Size = 16;

    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "file-icons");
    /// <summary>The decoded texture per icon name; null when its PNG did not load (not tried again).</summary>
    private static readonly Dictionary<string, Gdk.Texture?> Textures = new(StringComparer.Ordinal);
    private static FileIcons? _icons;
    private static bool _mapTried;

    /// <summary>Shows the icon of an entry called <paramref name="name"/> in <paramref name="image"/>.</summary>
    public static void Apply(Gtk.Image image, string name, bool isDirectory, bool expanded)
    {
        if (Icons() is { } icons && Texture(icons.IconName(name, isDirectory, expanded)) is { } texture)
            image.SetFromPaintable(texture);
        else
            image.SetFromIconName(isDirectory ? "folder-symbolic" : "text-x-generic-symbolic");
    }

    private static FileIcons? Icons()
    {
        if (_mapTried) return _icons;
        _mapTried = true;
        try
        {
            _icons = new FileIcons(File.ReadAllText(Path.Combine(Folder, "map.json")));
        }
        catch (Exception error)
        {
            Log.Event("file icons map failed", ("error", error.GetType().Name));
        }
        return _icons;
    }

    private static Gdk.Texture? Texture(string icon)
    {
        if (Textures.TryGetValue(icon, out var cached)) return cached;
        Gdk.Texture? texture = null;
        try
        {
            texture = Gdk.Texture.NewFromFilename(Path.Combine(Folder, "png", icon + "@2x.png"));
        }
        catch (Exception error)
        {
            Log.Event("file icon failed", ("icon", icon), ("error", error.GetType().Name));
        }
        Textures[icon] = texture;
        return texture;
    }
}
