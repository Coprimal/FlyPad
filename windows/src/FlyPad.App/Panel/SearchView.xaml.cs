// The sidebar's Search view. Mac: App/Explorer/SearchView.swift. It draws SearchController (FlyPad.Core) and calls its
// actions; the results are kept in one ObservableCollection, updated in place on every change, so the row under the
// pointer survives a tap (and the second tap of a double tap finds it again).
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using FlyPad.Core.Explorer;
using FlyPad.Core.Search;
using FlyPad.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;

namespace FlyPad.Panel;

/// <summary>
/// The search fields, the status and the results (file headers and matches), or an Open Folder button when no folder is
/// open. A tap on a match selects it and opens it as the preview tab in the tap itself, the results keeping the keyboard;
/// a double tap adds "make permanent" with the keyboard in the editor (both handled, never exclusive). A tap on a file's
/// header collapses or expands it. Results keys: Up and Down move, Enter opens a permanent tab (a header: collapses or
/// expands). Enter in the query runs the search now. File text in the rows is plain text (Runs), never markup. UI thread only.
/// </summary>
public sealed partial class SearchView : UserControl
{
    /// <summary>At most this many UTF-16 units of the line show before the match (so it shows in a narrow sidebar).</summary>
    private const int MaxLead = 8;
    /// <summary>More rows than this into an empty list come as a new collection (one reset, not one insert each).</summary>
    private const int BulkRows = 200;
    /// <summary>The query field's focus is tried this many times, 50 ms apart, while the view is still being laid out.</summary>
    private const int FocusAttempts = 10;

    /// <summary>The editor's find-match yellow (macOS SearchView.highlight).</summary>
    private static readonly Windows.UI.Color HighlightColor = Windows.UI.Color.FromArgb(102, 255, 200, 0);

    private readonly SolidColorBrush _highlight = new(HighlightColor);
    private ObservableCollection<SearchRowItem> _items = [];
    private ExplorerController? _explorer;
    private SearchController? _search;
    /// <summary>The view sets the fields' text itself: their TextChanged is not the user's.</summary>
    private bool _syncingFields;
    /// <summary>A results key changed the selection or the rows: the selected row takes the keyboard after the sync.</summary>
    private bool _keyMoved;
    /// <summary>The pending focus of the query field (Ctrl+Shift+F): a newer request replaces it.</summary>
    private DispatcherQueueTimer? _focusRetry;

    public SearchView()
    {
        InitializeComponent();
        Results.ItemsSource = _items;
        Results.ContainerContentChanging += OnContainerContentChanging;
        // Handled events too: a list item may mark its taps handled.
        Results.AddHandler(TappedEvent, new TappedEventHandler(OnTapped), true);
        Results.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler(OnDoubleTapped), true);
        Results.PreviewKeyDown += OnResultsKeyDown;
        OpenFolderButton.Click += (_, _) => OpenFolderRequested?.Invoke();
        SetUpFields();
        // The PNG fallback is decoded for the window's scale (the Explorer's view tracks its changes too).
        Loaded += (_, _) =>
        {
            if (XamlRoot is { } root) FileIconImages.SetScale(root.RasterizationScale);
        };
        FileIconImages.Changed += () =>
        {
            foreach (SearchRowItem item in _items) item.RefreshIcon();
        };
    }

    /// <summary>Open Folder (the empty state's button): the host shows its folder picker.</summary>
    public event Action? OpenFolderRequested;

    /// <summary>Draws <paramref name="search"/> in <paramref name="explorer"/>'s open folder (no folder: the empty state). Once.</summary>
    public void Attach(ExplorerController explorer, SearchController search)
    {
        if (_search is not null) return;
        _explorer = explorer;
        _search = search;
        explorer.Changed += SyncRoot;
        search.Changed += Sync;
        _syncingFields = true;
        QueryBox.Text = search.Query;
        IncludeBox.Text = search.Include;
        ExcludeBox.Text = search.Exclude;
        _syncingFields = false;
        Sync();
    }

    // Fields

    private void SetUpFields()
    {
        AutomationProperties.SetName(QueryBox, "Search");
        AutomationProperties.SetName(IncludeBox, "files to include");
        AutomationProperties.SetName(ExcludeBox, "files to exclude");
        SetHelp(MatchCaseButton, "Match Case");
        SetHelp(WholeWordButton, "Match Whole Word");
        SetHelp(RegexButton, "Use Regular Expression");
        SetHelp(IgnoreButton, "Use Exclude Settings and Ignore Files");
        QueryBox.TextChanged += (_, _) =>
        {
            if (!_syncingFields && _search is not null) _search.Query = QueryBox.Text;
        };
        IncludeBox.TextChanged += (_, _) =>
        {
            if (!_syncingFields && _search is not null) _search.Include = IncludeBox.Text;
        };
        ExcludeBox.TextChanged += (_, _) =>
        {
            if (!_syncingFields && _search is not null) _search.Exclude = ExcludeBox.Text;
        };
        QueryBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            _search?.Refresh();
        };
        // A toggle button flips itself on a click: the controller takes it, and the sync sets it back from the controller.
        MatchCaseButton.Click += (_, _) =>
        {
            if (_search is not null) _search.MatchCase = MatchCaseButton.IsChecked == true;
            Sync();
        };
        WholeWordButton.Click += (_, _) =>
        {
            if (_search is not null) _search.WholeWord = WholeWordButton.IsChecked == true;
            Sync();
        };
        RegexButton.Click += (_, _) =>
        {
            if (_search is not null) _search.UseRegex = RegexButton.IsChecked == true;
            Sync();
        };
        IgnoreButton.Click += (_, _) =>
        {
            if (_search is not null) _search.UseIgnore = IgnoreButton.IsChecked == true;
            Sync();
        };
    }

    private static void SetHelp(FrameworkElement element, string text)
    {
        ToolTipService.SetToolTip(element, text);
        AutomationProperties.SetName(element, text);
    }

    // Sync

    /// <summary>The folder opened or closed: the empty state or the search.</summary>
    private void SyncRoot() => ShowSearchArea();

    /// <summary>The search when a folder is open (true), else the empty state.</summary>
    private bool ShowSearchArea()
    {
        bool hasRoot = _explorer?.Root is not null;
        EmptyState.Visibility = hasRoot ? Visibility.Collapsed : Visibility.Visible;
        SearchArea.Visibility = hasRoot ? Visibility.Visible : Visibility.Collapsed;
        return hasRoot;
    }

    /// <summary>Brings the toggles, the status, the rows, the selection and the query's focus up to the controller's state.</summary>
    private void Sync()
    {
        if (_search is not { } search) return;
        bool hasRoot = ShowSearchArea();
        MatchCaseButton.IsChecked = search.MatchCase;
        WholeWordButton.IsChecked = search.WholeWord;
        RegexButton.IsChecked = search.UseRegex;
        IgnoreButton.IsChecked = search.UseIgnore;
        SyncStatus(search);

        Reconcile(search.Rows, search.Collapsed);
        // The list's selection follows the controller only (its own changes are not read back).
        Results.SelectedItem = Find(search.Selection);
        if (_keyMoved) FocusSelectedRow();
        _keyMoved = false;

        // Ctrl+Shift+F, also when it asked while this view was hidden: once the view is up.
        if (search.QueryFocusRequested)
        {
            search.QueryFocusRequested = false;
            if (hasRoot) FocusQuery();
        }
    }

    /// <summary>The summary (or "No results found."), the "results limited" note, the error, and the spinner while a search runs.</summary>
    private void SyncStatus(SearchController search)
    {
        IReadOnlyList<SearchController.StatusLine> lines = search.Status;
        List<string> notes = [.. lines.Where(line => !line.IsError).Select(line => line.Text)];
        string? error = lines.FirstOrDefault(line => line.IsError)?.Text;
        SetStatus(SummaryText, notes.Count > 0 ? notes[0] : null);
        SetStatus(LimitedText, notes.Count > 1 ? notes[1] : null);
        SetStatus(ErrorText, error);
        RunningRing.IsActive = search.Running;
        RunningRing.Visibility = search.Running ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetStatus(TextBlock block, string? text)
    {
        block.Text = text ?? "";
        block.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Updates the items in place: rows no longer shown go first (a collapse removes one block, a new search all), then new
    /// ones are inserted where they show. A row whose content changed under the same id (a new search: "0:&lt;path&gt;"
    /// with other text) gets a new item, so its container is filled again.
    /// </summary>
    private void Reconcile(IReadOnlyList<SearchController.Row> rows, IReadOnlySet<string> collapsed)
    {
        if (rows.Count == 0)
        {
            if (_items.Count > 0) _items.Clear();
            return;
        }
        if (_items.Count == 0 && rows.Count > BulkRows)
        {
            _items = new ObservableCollection<SearchRowItem>(rows.Select(row => new SearchRowItem(row, collapsed.Contains(row.File.Path))));
            Results.ItemsSource = _items;
            return;
        }
        var shown = new HashSet<string>(rows.Select(row => row.Id), StringComparer.Ordinal);
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!shown.Contains(_items[i].Id)) _items.RemoveAt(i);
        }
        var existing = new HashSet<string>(_items.Select(item => item.Id), StringComparer.Ordinal);
        for (int i = 0; i < rows.Count; i++)
        {
            SearchController.Row row = rows[i];
            bool isCollapsed = collapsed.Contains(row.File.Path);
            if (i < _items.Count && string.Equals(_items[i].Id, row.Id, StringComparison.Ordinal))
            {
                Update(i, row, isCollapsed);
                continue;
            }
            int found = -1;
            if (existing.Contains(row.Id))
            {
                for (int j = i + 1; j < _items.Count; j++)
                {
                    if (string.Equals(_items[j].Id, row.Id, StringComparison.Ordinal))
                    {
                        found = j;
                        break;
                    }
                }
            }
            if (found >= 0)
            {
                _items.Move(found, i);
                Update(i, row, isCollapsed);
            }
            else
            {
                _items.Insert(i, new SearchRowItem(row, isCollapsed));
            }
        }
        while (_items.Count > rows.Count) _items.RemoveAt(_items.Count - 1);
    }

    private void Update(int index, SearchController.Row row, bool collapsed)
    {
        if (_items[index].Row == row) _items[index].SetCollapsed(collapsed);
        else _items[index] = new SearchRowItem(row, collapsed);
    }

    private SearchRowItem? Find(string? id) =>
        id is null ? null : _items.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    // Rows

    /// <summary>A container shows an item (new or recycled): its tooltip, and a match's text with the match highlighted.</summary>
    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not SearchRowItem item) return;
        ToolTipService.SetToolTip(args.ItemContainer, item.ToolTip);
        AutomationProperties.SetName(args.ItemContainer, item.AccessibleName);
        if (args.ItemContainer.ContentTemplateRoot is not Grid root) return;
        TextBlock? text = root.Children.OfType<TextBlock>().FirstOrDefault(child => child.Name == "MatchText");
        if (text is null) return;
        text.Inlines.Clear();
        text.TextHighlighters.Clear();
        if (item.Row is SearchController.Row.Match match && match.Index >= 0 && match.Index < match.Result.Matches.Count)
            FillMatch(text, match.Result.Matches[match.Index]);
    }

    /// <summary>The match's preview as three plain Runs (before, match, after), the match highlighted.</summary>
    private void FillMatch(TextBlock text, TextSearch.LineMatch match)
    {
        (string before, string hit, string after) = PreviewParts(match);
        text.Inlines.Add(new Run { Text = before });
        text.Inlines.Add(new Run { Text = hit });
        text.Inlines.Add(new Run { Text = after });
        if (hit.Length == 0) return;
        var highlighter = new TextHighlighter { Background = _highlight };
        highlighter.Ranges.Add(new TextRange { StartIndex = before.Length, Length = hit.Length });
        text.TextHighlighters.Add(highlighter);
    }

    /// <summary>
    /// The match's preview split around the match (macOS SearchView.preview): control characters (a stray "\r", tabs)
    /// become spaces one for one, so the highlight's UTF-16 range still fits; leading spaces are dropped and a long start
    /// is cut to "…" (at a word's start when one is in reach, never inside a surrogate pair), so at most
    /// <see cref="MaxLead"/> units show before the match.
    /// </summary>
    internal static (string Before, string Hit, string After) PreviewParts(TextSearch.LineMatch match)
    {
        char[] chars = match.Preview.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i])) chars[i] = ' ';
        }
        var text = new string(chars);
        int from = Math.Clamp(match.HighlightFrom, 0, text.Length);
        int to = Math.Clamp(match.HighlightTo, from, text.Length);
        int start = 0;
        while (start < from && text[start] == ' ') start++;
        string lead = "";
        if (from - start > MaxLead)
        {
            start = from - MaxLead;
            int space = -1;
            for (int i = start; i < from; i++)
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

    // Taps and keys

    /// <summary>A tap selects the row and acts in the same frame (a match's preview tab opens), then the results keep the keyboard.</summary>
    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_search is not { } search || RowAt(e.OriginalSource) is not { } item) return;
        Results.SelectedItem = item;
        search.Click(item.Row);
        // The tab opened without the editor taking the keyboard; the tapped row takes it (also from the web view).
        if (!FocusIsIn(Results) && Results.ContainerFromItem(item) is ListViewItem container) container.Focus(FocusState.Pointer);
    }

    /// <summary>A double tap comes after the first tap's <see cref="OnTapped"/>, and adds "make permanent" (the editor takes the keyboard).</summary>
    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_search is not { } search || RowAt(e.OriginalSource) is not { } item) return;
        search.DoubleClick(item.Row);
    }

    /// <summary>Up and Down move the selection, Enter opens it; handled, so the list's own key handling never moves a selection the controller does not know.</summary>
    private void OnResultsKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_search is not { } search) return;
        if (IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift) || e.KeyStatus.IsMenuKeyDown) return;
        switch (e.Key)
        {
            case VirtualKey.Up:
                search.MoveSelection(-1);
                MarkKeyMoved();
                break;
            case VirtualKey.Down:
                search.MoveSelection(1);
                MarkKeyMoved();
                break;
            case VirtualKey.Enter:
                // A header collapses or expands (the keyboard stays on it); a match's tab takes the keyboard.
                if (Find(search.Selection) is { IsHeader: true }) MarkKeyMoved();
                search.OpenSelection();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>
    /// The next sync comes from a results key: the selected row takes the keyboard. A key that changed nothing raises no
    /// change, so the mark is dropped after the change it posted (the controller posts on this queue, before Low).
    /// </summary>
    private void MarkKeyMoved()
    {
        _keyMoved = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _keyMoved = false);
    }

    /// <summary>The selected row takes the keyboard, scrolled into view first.</summary>
    private void FocusSelectedRow()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Results.SelectedItem is not { } item) return;
            Results.ScrollIntoView(item);
            Results.UpdateLayout();
            if (Results.ContainerFromItem(item) is ListViewItem container) container.Focus(FocusState.Keyboard);
        });
    }

    /// <summary>
    /// The query field takes the keyboard with its whole text selected (also when it already had it, or the web view had
    /// it), after this update: a view just shown is laid out first, so a refused focus is tried again a few times.
    /// </summary>
    private void FocusQuery()
    {
        _focusRetry?.Stop();
        _focusRetry = null;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => TryFocusQuery(1));
    }

    private void TryFocusQuery(int attempt)
    {
        if (SearchArea.Visibility != Visibility.Visible) return;
        bool focused = XamlRoot is not null && QueryBox.Focus(FocusState.Programmatic);
        if (focused)
        {
            QueryBox.SelectAll();
            AppLog.Info($"search focus query ok=true attempt={attempt}");
            return;
        }
        if (attempt >= FocusAttempts)
        {
            AppLog.Info($"search focus query ok=false attempt={attempt}");
            return;
        }
        DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(50);
        timer.IsRepeating = false;
        timer.Tick += (sender, _) =>
        {
            sender.Stop();
            if (!ReferenceEquals(_focusRetry, sender)) return;
            _focusRetry = null;
            TryFocusQuery(attempt + 1);
        };
        _focusRetry = timer;
        timer.Start();
    }

    // Helpers

    /// <summary>The row an input event came from.</summary>
    private SearchRowItem? RowAt(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ListViewItem container) return Results.ItemFromContainer(container) as SearchRowItem;
            if (ReferenceEquals(node, Results)) break;
        }
        return null;
    }

    private bool FocusIsIn(DependencyObject ancestor)
    {
        if (XamlRoot is null) return false;
        for (var node = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ancestor)) return true;
        }
        return false;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}

/// <summary>One row of the search results (a file's header or one of its matches), as the list's item template binds it.</summary>
public sealed partial class SearchRowItem : INotifyPropertyChanged
{
    private const string ChevronRight = "\uE76C";
    private const string ChevronDown = "\uE70D";

    internal SearchRowItem(SearchController.Row row, bool collapsed)
    {
        Row = row;
        Collapsed = collapsed;
        // Shown with Windows separators, as the Explorer's Copy Relative Path.
        string relative = row.File.RelativePath.Replace('/', '\\');
        int slash = relative.Length - 1;
        while (slash >= 0 && relative[slash] != '\\') slash--;
        FileName = slash >= 0 ? relative[(slash + 1)..] : relative;
        Folder = slash >= 0 ? relative[..slash] : "";
        RelativePath = relative;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SearchController.Row Row { get; }

    public string Id => Row.Id;

    public bool IsHeader => Row is SearchController.Row.Header;

    public Visibility HeaderVisibility => IsHeader ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MatchVisibility => IsHeader ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The file's name.</summary>
    public string FileName { get; }

    /// <summary>The file's folder relative to the root, after a gap; empty at the root.</summary>
    public string FolderSuffix => Folder.Length == 0 ? "" : "  " + Folder;

    public string CountText => Row.File.Matches.Count.ToString(CultureInfo.CurrentCulture);

    public ImageSource Icon => FileIconImages.Image(FileName, isDirectory: false, expanded: false);

    public string ChevronGlyph => Collapsed ? ChevronRight : ChevronDown;

    /// <summary>The header was clicked: its file's matches are hidden.</summary>
    public bool Collapsed { get; private set; }

    /// <summary>A header's relative path; a match's "path:line".</summary>
    public string ToolTip => Row is SearchController.Row.Match match && match.Index >= 0 && match.Index < match.Result.Matches.Count
        ? $"{RelativePath}:{match.Result.Matches[match.Index].Line}"
        : RelativePath;

    /// <summary>What a screen reader reads: a header's path and count, a match's line and text (plain).</summary>
    public string AccessibleName => Row is SearchController.Row.Match match && match.Index >= 0 && match.Index < match.Result.Matches.Count
        ? $"{match.Result.Matches[match.Index].Preview.Trim()}, line {match.Result.Matches[match.Index].Line}"
        : $"{RelativePath}, {CountText} {(Row.File.Matches.Count == 1 ? "match" : "matches")}";

    private string Folder { get; }

    private string RelativePath { get; }

    internal void SetCollapsed(bool collapsed)
    {
        if (collapsed == Collapsed) return;
        Collapsed = collapsed;
        Raise(nameof(Collapsed));
        Raise(nameof(ChevronGlyph));
    }

    /// <summary>The shared images changed (an SVG fell back to its PNG, or the scale changed).</summary>
    internal void RefreshIcon() => Raise(nameof(Icon));

    private void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
