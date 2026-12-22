// The sidebar's Search view. Mac: App/Explorer/SearchView.swift; Windows: Panel/SearchView.xaml.cs. It draws SearchController
// (FlyPad.Core) and calls its actions: a Gtk.ListView over a Gtk.StringList of row ids (SearchController.Row.Id, never a
// NUL), updated with one Splice of the changed middle on every change, so the scroll position and the row under the
// pointer survive a batch (and the second click of a double click finds its row again).
using FlyPad.Core.Explorer;
using FlyPad.Core.Search;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

/// <summary>
/// The search fields, the status and the results (file headers and matches), or an Open Folder button when no folder is
/// open. A click on a match selects it and opens it as the preview tab in the click itself, the results keeping the
/// keyboard; a double click adds "make permanent" with the keyboard in the editor (both handled, never exclusive). A click
/// on a file's header collapses or expands it. Results keys: Up and Down move the selection only, Enter opens a permanent
/// tab (a header: collapses or expands). Enter in the query runs the search now; Esc goes to the panel (it hides). File text
/// and names are untrusted: plain text, or markup built only from escaped segments. UI thread only.
/// </summary>
internal sealed class SearchView
{
    /// <summary>At most this many UTF-16 units of the line show before the match (so it shows in a narrow sidebar).</summary>
    private const int MaxLead = 8;
    /// <summary>The query field's focus is tried this many times, <see cref="FocusRetry"/> apart, while the view is laid out.</summary>
    private const int FocusAttempts = 10;
    /// <summary>A match row's indent (under its header's chevron and icon), in px.</summary>
    private const int MatchIndent = 28;
    private static readonly TimeSpan FocusRetry = TimeSpan.FromMilliseconds(50);
    /// <summary>The match's highlight: the editor's find-match yellow (macOS SearchView.highlight). Constant markup.</summary>
    private const string HighlightOpen = "<span background=\"#ffc800\" bgalpha=\"40%\">";

    private readonly ExplorerController _explorer;
    private readonly SearchController _search;
    private readonly Gtk.Window _window;
    private readonly Gtk.StringList _keys = Gtk.StringList.New([]);
    private readonly Gtk.SingleSelection _selection;
    private readonly Gtk.ListView _list;
    private readonly Gtk.Stack _stack = Gtk.Stack.New();
    private readonly Gtk.Entry _query = Gtk.Entry.New();
    private readonly Gtk.Entry _include = Gtk.Entry.New();
    private readonly Gtk.Entry _exclude = Gtk.Entry.New();
    private readonly Gtk.ToggleButton _matchCase = Gtk.ToggleButton.New();
    private readonly Gtk.ToggleButton _wholeWord = Gtk.ToggleButton.New();
    private readonly Gtk.ToggleButton _regex = Gtk.ToggleButton.New();
    private readonly Gtk.ToggleButton _ignore = Gtk.ToggleButton.New();
    private readonly Gtk.Box _status = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
    private readonly Gtk.Label _summary = Gtk.Label.New(null);
    private readonly Gtk.Label _limited = Gtk.Label.New(null);
    private readonly Gtk.Label _error = Gtk.Label.New(null);
    private readonly Gtk.Spinner _spinner = Gtk.Spinner.New();
    /// <summary>The shown ids, in order (what <see cref="_keys"/> holds).</summary>
    private List<string> _shown = [];
    /// <summary>The row and the position of each shown id.</summary>
    private readonly Dictionary<string, SearchController.Row> _rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _indexes = new(StringComparer.Ordinal);
    /// <summary>Every row widget set up by the factory, by its list item's handle.</summary>
    private readonly Dictionary<nint, Cell> _cells = [];
    /// <summary>The view sets the fields itself: their change signals are not the user's.</summary>
    private bool _syncing;
    /// <summary>A results key changed the selection or the rows: the selected row takes the keyboard after the sync.</summary>
    private bool _keyMoved;
    /// <summary>The newest query focus request; an older one's retries stop.</summary>
    private int _focusRequest;
    private IDisposable? _focusTimer;

    /// <param name="window">The panel window (its focus widget tells whether the query field got the keyboard).</param>
    public SearchView(ExplorerController explorer, SearchController search, Gtk.Window window)
    {
        _explorer = explorer;
        _search = search;
        _window = window;
        _selection = Gtk.SingleSelection.New(_keys);
        _selection.SetAutoselect(false);
        _selection.SetCanUnselect(true);

        Widget = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        Widget.AddCssClass("fp-search");
        // The rows' labels expand: without this the sidebar would take the free width from the editor.
        Widget.SetHexpand(false);

        _stack.AddNamed(BuildEmptyState(), "empty");
        var factory = Gtk.SignalListItemFactory.New();
        factory.OnSetup += (_, args) => Busy.Safe("search row setup", () => Setup((Gtk.ListItem)args.Object));
        factory.OnBind += (_, args) => Busy.Safe("search row bind", () => Bind((Gtk.ListItem)args.Object));
        factory.OnUnbind += (_, args) => Busy.Safe("search row unbind", () => Unbind((Gtk.ListItem)args.Object));
        factory.OnTeardown += (_, args) => Busy.Safe("search row teardown", () => Teardown((Gtk.ListItem)args.Object));
        _list = Gtk.ListView.New(_selection, factory);
        _list.AddCssClass("fp-tree");
        _list.AddCssClass("fp-search-results");
        _stack.AddNamed(BuildSearchArea(), "search");
        _stack.SetVexpand(true);
        // The empty state's width never counts while the search shows (and the other way round).
        _stack.SetHhomogeneous(false);
        Widget.Append(_stack);

        explorer.Changed += () => Busy.Safe("search root", () => SyncRoot());
        search.Changed += () => Busy.Safe("search sync", Sync);
        Sync();
    }

    /// <summary>The view's root widget.</summary>
    public Gtk.Box Widget { get; }

    /// <summary>Open Folder (the empty state's button): the host shows its folder picker.</summary>
    public event Action? OpenFolderRequested;

    /// <summary>True while the keyboard is in the query field (the window's focus widget is it or inside it).</summary>
    public bool QueryHasFocus => _window.GetFocus() is { } focus && (Same(focus, _query) || focus.IsAncestor(_query));

    /// <summary>The query field's selected range in characters ("start-end"), "-" when none.</summary>
    public string QuerySelection => _query.GetSelectionBounds(out var start, out var end) ? $"{start}-{end}" : "-";

    // Building

    private Gtk.Box BuildEmptyState()
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        box.AddCssClass("fp-explorer-empty");
        box.SetValign(Gtk.Align.Start);
        var note = Gtk.Label.New("Open a folder to search in its files.");
        note.AddCssClass("dim-label");
        note.SetWrap(true);
        note.SetJustify(Gtk.Justification.Center);
        note.SetMaxWidthChars(12);
        box.Append(note);
        var open = Gtk.Button.NewWithLabel("Open Folder");
        open.SetHalign(Gtk.Align.Center);
        open.AddCssClass("suggested-action");
        open.OnClicked += (_, _) => Busy.Safe("search open folder", () => OpenFolderRequested?.Invoke());
        box.Append(open);
        return box;
    }

    private Gtk.Box BuildSearchArea()
    {
        var area = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        area.Append(BuildFields());
        area.Append(BuildStatus());

        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroller.SetChild(_list);
        scroller.SetVexpand(true);
        area.Append(scroller);

        // Keys before the list's own bindings, so its arrows never move a focus or selection the controller does not know.
        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (_, args) =>
        {
            var handled = false;
            Busy.Safe("search key", () => handled = ResultsKey(args.Keyval, args.State));
            return handled;
        };
        _list.AddController(keys);
        return area;
    }

    private Gtk.Box BuildFields()
    {
        var fields = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        fields.AddCssClass("fp-search-fields");

        var queryRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
        SetUpEntry(_query, "Search", "search query", text => _search.Query = text);
        _query.OnActivate += (_, _) => Busy.Safe("search refresh", _search.Refresh);
        queryRow.Append(_query);
        queryRow.Append(Option(_matchCase, "Match Case", "Aa", value => _search.MatchCase = value));
        queryRow.Append(Option(_wholeWord, "Match Whole Word", "<u>ab</u>", value => _search.WholeWord = value));
        queryRow.Append(Option(_regex, "Use Regular Expression", ".*", value => _search.UseRegex = value));
        fields.Append(queryRow);

        SetUpEntry(_include, "files to include", "search include", text => _search.Include = text);
        fields.Append(_include);

        var excludeRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
        SetUpEntry(_exclude, "files to exclude", "search exclude", text => _search.Exclude = text);
        excludeRow.Append(_exclude);
        _ignore.SetIconName("view-conceal-symbolic");
        excludeRow.Append(Option(_ignore, "Use Exclude Settings and Ignore Files", null, value => _search.UseIgnore = value));
        fields.Append(excludeRow);
        return fields;
    }

    /// <summary>A field that never asks for more width than the sidebar has; what the user types goes to <paramref name="set"/>.</summary>
    private void SetUpEntry(Gtk.Entry entry, string placeholder, string what, Action<string> set)
    {
        entry.SetPlaceholderText(placeholder);
        entry.SetTooltipText(placeholder);
        entry.SetHexpand(true);
        // A small minimum and natural width (the entry's defaults ask for about 150 px), so the fields never widen the sidebar.
        entry.SetWidthChars(4);
        entry.SetMaxWidthChars(4);
        entry.AddCssClass("fp-search-entry");
        entry.OnChanged += (_, _) => Busy.Safe(what, () =>
        {
            if (!_syncing) set(entry.GetText());
        });
    }

    /// <param name="markup">The button's label: constant markup (never user text); null keeps its icon.</param>
    private Gtk.ToggleButton Option(Gtk.ToggleButton button, string tooltip, string? markup, Action<bool> set)
    {
        if (markup is not null)
        {
            var label = Gtk.Label.New(null);
            label.SetMarkup(markup);
            button.SetChild(label);
        }
        button.SetTooltipText(tooltip);
        button.SetFocusOnClick(false);
        button.SetValign(Gtk.Align.Center);
        button.AddCssClass("flat");
        button.AddCssClass("fp-search-option");
        button.OnToggled += (_, _) => Busy.Safe("search option", () =>
        {
            if (!_syncing) set(button.GetActive());
        });
        return button;
    }

    private Gtk.Box BuildStatus()
    {
        _status.AddCssClass("fp-search-status");
        var lines = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
        lines.SetHexpand(true);
        foreach (var label in new[] { _summary, _limited, _error })
        {
            label.SetXalign(0);
            label.SetWrap(true);
            label.SetWrapMode(Pango.WrapMode.WordChar);
            label.SetMaxWidthChars(12);
            label.SetVisible(false);
            lines.Append(label);
        }
        _summary.AddCssClass("dim-label");
        _limited.AddCssClass("dim-label");
        _error.AddCssClass("error");
        _status.Append(lines);
        _spinner.SetValign(Gtk.Align.Start);
        _spinner.SetVisible(false);
        _status.Append(_spinner);
        return _status;
    }

    // Sync

    /// <summary>The search when a folder is open (true), else the empty state.</summary>
    private bool SyncRoot()
    {
        var hasRoot = _explorer.Root is not null;
        _stack.SetVisibleChildName(hasRoot ? "search" : "empty");
        return hasRoot;
    }

    /// <summary>Brings the fields, the status, the rows, the selection and the query's focus up to the controller's state.</summary>
    private void Sync()
    {
        var hasRoot = SyncRoot();
        _syncing = true;
        try
        {
            SetText(_query, _search.Query);
            SetText(_include, _search.Include);
            SetText(_exclude, _search.Exclude);
            _matchCase.SetActive(_search.MatchCase);
            _wholeWord.SetActive(_search.WholeWord);
            _regex.SetActive(_search.UseRegex);
            _ignore.SetActive(_search.UseIgnore);
        }
        finally
        {
            _syncing = false;
        }
        SyncStatus();

        var rows = _search.Rows;
        _rows.Clear();
        _indexes.Clear();
        var ids = new List<string>(rows.Count);
        foreach (var row in rows)
        {
            _rows[row.Id] = row;
            _indexes[row.Id] = ids.Count;
            ids.Add(row.Id);
        }
        Splice(ids);
        // Ids that stayed are not bound again, and a new search reuses them ("0:<path>" with other text): every bound cell
        // shows its row again (cheap when it did not change). Its key is read again from its list item.
        foreach (var cell in _cells.Values)
        {
            if (cell.Item is not { } item) continue;
            cell.Key = ShownKey(item);
            Show(cell);
        }

        // The list's selection follows the controller only (its own click handling is off).
        _selection.SetSelected(IndexOf(_search.Selection));
        if (_keyMoved) FocusSelectedRow();
        _keyMoved = false;

        // Ctrl+Shift+F, also when it asked while this view was hidden: once the view is up.
        if (_search.QueryFocusRequested)
        {
            _search.QueryFocusRequested = false;
            if (hasRoot) FocusQuery();
        }
    }

    private static void SetText(Gtk.Entry entry, string text)
    {
        if (entry.GetText() != text) entry.SetText(text);
    }

    /// <summary>The summary (or "No results found."), the "results limited" note, the error, and the spinner while a search runs.</summary>
    private void SyncStatus()
    {
        var lines = _search.Status;
        var notes = lines.Where(line => !line.IsError).Select(line => line.Text).ToList();
        SetStatus(_summary, notes.Count > 0 ? notes[0] : null);
        SetStatus(_limited, notes.Count > 1 ? notes[1] : null);
        SetStatus(_error, lines.FirstOrDefault(line => line.IsError)?.Text);
        var running = _search.Running;
        if (running != _spinner.GetVisible())
        {
            _spinner.SetVisible(running);
            if (running) _spinner.Start();
            else _spinner.Stop();
        }
        _status.SetVisible(lines.Count > 0 || running);
    }

    private static void SetStatus(Gtk.Label label, string? text)
    {
        label.SetVisible(text is not null);
        if (text is not null && label.GetText() != text) label.SetText(text);
    }

    /// <summary>Replaces only the changed middle of the ids (common head and tail kept): a batch is one splice at the end.</summary>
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

    private uint IndexOf(string? id) =>
        id is not null && _indexes.TryGetValue(id, out var index) ? (uint)index : Gtk.Constants.INVALID_LIST_POSITION;

    // Focus

    /// <summary>
    /// The query field takes the keyboard with its whole text selected (also when it already had it, or the web view had
    /// it), after this update: a view just shown is mapped and laid out first, so a refused focus is tried again a few
    /// times. Each attempt is logged.
    /// </summary>
    private void FocusQuery()
    {
        _focusTimer?.Dispose();
        _focusTimer = null;
        var request = ++_focusRequest;
        Ui.Post(() => Busy.Safe("search focus query", () => TryFocusQuery(request, 1)));
    }

    private void TryFocusQuery(int request, int attempt)
    {
        if (request != _focusRequest) return;
        var ok = _explorer.Root is not null && _query.GetMapped() && _query.GrabFocus() && QueryHasFocus;
        // On every attempt: a grab on a field that already has the keyboard does not select its text again.
        if (ok) _query.SelectRegion(0, -1);
        Log.Event("search focus query", ("ok", ok ? "true" : "false"), ("attempt", attempt), ("selected", ok ? QuerySelection : "-"));
        if (ok || attempt >= FocusAttempts) return;
        _focusTimer = Ui.After(FocusRetry, () =>
        {
            _focusTimer = null;
            Busy.Safe("search focus query", () => TryFocusQuery(request, attempt + 1));
        });
    }

    /// <summary>The selected row takes the keyboard, scrolled into view (once the list is mapped and laid out).</summary>
    private void FocusSelectedRow() => Ui.Post(() => Busy.Safe("search row focus", () =>
    {
        var index = IndexOf(_search.Selection);
        _list.GrabFocus();
        if (index == Gtk.Constants.INVALID_LIST_POSITION || !_list.GetMapped() || _list.GetHeight() <= 0) return;
        _list.ScrollTo(index, Gtk.ListScrollFlags.Focus, null);
    }));

    // Keys

    /// <summary>Up and Down move the selection (no preview), Enter opens it. False for every other key.</summary>
    private bool ResultsKey(uint keyval, Gdk.ModifierType state)
    {
        var modified = state.HasFlag(Gdk.ModifierType.ControlMask) || state.HasFlag(Gdk.ModifierType.ShiftMask)
            || state.HasFlag(Gdk.ModifierType.AltMask) || state.HasFlag(Gdk.ModifierType.SuperMask)
            || state.HasFlag(Gdk.ModifierType.MetaMask);
        if (modified) return false;
        switch (keyval)
        {
            case 0xff52: // Up
                _search.MoveSelection(-1);
                MarkKeyMoved();
                return true;
            case 0xff54: // Down
                _search.MoveSelection(1);
                MarkKeyMoved();
                return true;
            case 0xff0d or 0xff8d: // Return, KP_Enter
                // A header collapses or expands (the keyboard stays on it); a match's tab takes the keyboard. Marked after the
                // action, so the mark's clear is posted after the change.
                var header = _search.Selection is { } selected && _rows.TryGetValue(selected, out var row) && row is SearchController.Row.Header;
                _search.OpenSelection();
                if (header) MarkKeyMoved();
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The next sync comes from a results key: the selected row takes the keyboard. A key that changed nothing raises no
    /// change, so the mark is dropped after the change it posted (both go through <see cref="Ui.Post"/>, in order: call
    /// this after the controller action).
    /// </summary>
    private void MarkKeyMoved()
    {
        _keyMoved = true;
        Ui.Post(() => _keyMoved = false);
    }

    // Rows

    /// <summary>One recycled row widget: a file's header (chevron, icon, name, folder, count) or a match's text. Its click
    /// controller is connected once, here.</summary>
    private sealed class Cell
    {
        public readonly Gtk.Box Root = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        public readonly Gtk.Box Header = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        public readonly Gtk.Image Chevron = Gtk.Image.New();
        public readonly Gtk.Image Icon = Gtk.Image.New();
        public readonly Gtk.Label Name = Gtk.Label.New(null);
        public readonly Gtk.Label Folder = Gtk.Label.New(null);
        public readonly Gtk.Label Count = Gtk.Label.New(null);
        public readonly Gtk.Label Match = Gtk.Label.New(null);
        /// <summary>The list item this widget belongs to (from setup to teardown).</summary>
        public Gtk.ListItem? Item;
        /// <summary>The bound row's id (read from <see cref="Item"/> on every bind and sync); null while unbound.</summary>
        public string? Key;
        /// <summary>What the widgets show now (row and its collapsed state), so an unchanged row is not set again.</summary>
        public SearchController.Row? Shown;
        public bool ShownCollapsed;
    }

    private static nint HandleOf(Gtk.ListItem item) => item.Handle.DangerousGetHandle();

    private void Setup(Gtk.ListItem item)
    {
        // Not selectable or activatable: the list's own click handling stays out of the way (the controller owns the selection).
        item.SetSelectable(false);
        item.SetActivatable(false);
        var cell = new Cell();
        cell.Root.AddCssClass("fp-tree-row");
        cell.Chevron.SetPixelSize(12);
        cell.Chevron.AddCssClass("dim-label");
        cell.Icon.SetPixelSize(FileIconImages.Size);
        cell.Name.SetXalign(0);
        cell.Name.SetEllipsize(Pango.EllipsizeMode.End);
        cell.Name.SetSingleLineMode(true);
        cell.Folder.SetXalign(0);
        cell.Folder.SetEllipsize(Pango.EllipsizeMode.Start);
        cell.Folder.SetSingleLineMode(true);
        cell.Folder.SetHexpand(true);
        cell.Folder.AddCssClass("dim-label");
        cell.Folder.AddCssClass("fp-search-folder");
        cell.Count.AddCssClass("fp-search-count");
        cell.Count.SetValign(Gtk.Align.Center);
        cell.Header.Append(cell.Chevron);
        cell.Header.Append(cell.Icon);
        cell.Header.Append(cell.Name);
        cell.Header.Append(cell.Folder);
        cell.Header.Append(cell.Count);
        cell.Header.SetHexpand(true);
        cell.Match.SetXalign(0);
        cell.Match.SetEllipsize(Pango.EllipsizeMode.End);
        cell.Match.SetSingleLineMode(true);
        cell.Match.SetHexpand(true);
        cell.Match.SetMarginStart(MatchIndent);
        cell.Root.Append(cell.Header);
        cell.Root.Append(cell.Match);
        Clear(cell);

        var click = Gtk.GestureClick.New();
        click.SetButton(1);
        click.OnReleased += (_, args) => Busy.Safe("search row click", () =>
        {
            if (RowOf(cell) is not { } row) return;
            // On release; the second click of a double click adds "make permanent" (the editor takes the keyboard).
            if (args.NPress == 1)
            {
                // The row's list item takes the keyboard now (the list's own click handling is off), and the row shows
                // selected in this frame, with the preview tab and its placeholder.
                cell.Root.GetParent()?.GrabFocus();
                _selection.SetSelected(IndexOf(row.Id));
                _search.Click(row);
            }
            else if (args.NPress == 2)
            {
                _search.DoubleClick(row);
            }
        });
        cell.Root.AddController(click);

        item.SetChild(cell.Root);
        cell.Item = item;
        _cells[HandleOf(item)] = cell;
    }

    private void Bind(Gtk.ListItem item)
    {
        if (!_cells.TryGetValue(HandleOf(item), out var cell))
        {
            Log.Event("search row bind without cell");
            return;
        }
        cell.Item = item;
        cell.Key = ShownKey(item);
        Show(cell);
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

    /// <summary>The id of the item <paramref name="item"/> holds now; null when it holds none.</summary>
    private static string? ItemKey(Gtk.ListItem item) => (item.GetItem() as Gtk.StringObject)?.GetString();

    /// <summary>The id of the row <paramref name="item"/> shows: its item's, else the shown id at its position; null while unbound.</summary>
    private string? ShownKey(Gtk.ListItem item)
    {
        if (ItemKey(item) is { } key) return key;
        if (item.GetItem() is null) return null;
        var position = item.GetPosition();
        return position < _shown.Count ? _shown[(int)position] : null;
    }

    private SearchController.Row? RowOf(Cell cell) => cell.Key is { } key && _rows.TryGetValue(key, out var row) ? row : null;

    /// <summary>A recycled cell shows nothing of its previous row.</summary>
    private static void Clear(Cell cell)
    {
        cell.Shown = null;
        cell.Header.SetVisible(false);
        cell.Match.SetVisible(false);
        cell.Name.SetText("");
        cell.Folder.SetText("");
        cell.Count.SetText("");
        cell.Match.SetText("");
        cell.Chevron.Clear();
        cell.Icon.Clear();
        cell.Root.SetTooltipText(null);
    }

    /// <summary>A bound cell's header or match, from its row (nothing when it shows that row already).</summary>
    private void Show(Cell cell)
    {
        if (RowOf(cell) is not { } row)
        {
            Clear(cell);
            return;
        }
        var collapsed = _search.Collapsed.Contains(row.File.Path);
        if (Equals(cell.Shown, row) && cell.ShownCollapsed == collapsed) return;
        cell.Shown = row;
        cell.ShownCollapsed = collapsed;
        var relative = row.File.RelativePath;
        switch (row)
        {
            case SearchController.Row.Header header:
            {
                var slash = relative.LastIndexOf('/');
                var name = slash >= 0 ? relative[(slash + 1)..] : relative;
                cell.Header.SetVisible(true);
                cell.Match.SetVisible(false);
                cell.Match.SetText("");
                cell.Chevron.SetFromIconName(collapsed ? "pan-end-symbolic" : "pan-down-symbolic");
                FileIconImages.Apply(cell.Icon, name, isDirectory: false, expanded: false);
                // Plain text: a file name may hold any character.
                cell.Name.SetText(name);
                cell.Folder.SetText(slash >= 0 ? relative[..slash] : "");
                cell.Count.SetText(header.Result.Matches.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
                cell.Root.SetTooltipText(relative);
                break;
            }
            case SearchController.Row.Match match when match.Index >= 0 && match.Index < match.Result.Matches.Count:
            {
                var found = match.Result.Matches[match.Index];
                cell.Header.SetVisible(false);
                cell.Match.SetVisible(true);
                cell.Match.SetMarkup(MatchMarkup(found));
                cell.Root.SetTooltipText($"{relative}:{found.Line}");
                break;
            }
            default:
                Clear(cell);
                break;
        }
    }

    /// <summary>The match's preview as Pango markup: only the escaped text around the match and the constant highlight span.</summary>
    internal static string MatchMarkup(TextSearch.LineMatch match)
    {
        var (before, hit, after) = PreviewParts(match);
        var markup = Escape(before);
        if (hit.Length > 0) markup += HighlightOpen + Escape(hit) + "</span>";
        return markup + Escape(after);
    }

    private static string Escape(string text) => text.Length == 0 ? "" : GLib.Functions.MarkupEscapeText(text, -1);

    /// <summary>
    /// The match's preview split around the match (macOS SearchView.preview, Windows SearchView.PreviewParts): control
    /// characters (a stray "\r", tabs, NUL) become spaces one for one, so the highlight's UTF-16 range still fits; leading
    /// spaces are dropped and a long start is cut to "…" (at a word's start when one is in reach, never inside a surrogate
    /// pair), so at most <see cref="MaxLead"/> units show before the match.
    /// </summary>
    internal static (string Before, string Hit, string After) PreviewParts(TextSearch.LineMatch match)
    {
        var chars = match.Preview.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i])) chars[i] = ' ';
        }
        var text = new string(chars);
        var from = Math.Clamp(match.HighlightFrom, 0, text.Length);
        var to = Math.Clamp(match.HighlightTo, from, text.Length);
        var start = 0;
        while (start < from && text[start] == ' ') start++;
        var lead = "";
        if (from - start > MaxLead)
        {
            start = from - MaxLead;
            var space = -1;
            for (var i = start; i < from; i++)
            {
                if (text[i] != ' ') continue;
                space = i;
                break;
            }
            if (space >= 0) start = space + 1;
            else if (char.IsLowSurrogate(text[start])) start++;
            lead = "\u2026";
        }
        return (lead + text[start..from], text[from..to], text[to..]);
    }

    private static bool Same(Gtk.Widget a, Gtk.Widget b) => a.Handle.DangerousGetHandle() == b.Handle.DangerousGetHandle();
}
