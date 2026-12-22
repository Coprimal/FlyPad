// The Explorer sidebar. Mac: App/Explorer/ExplorerView.swift. The rows come from ExplorerController (FlyPad.Core) and are
// kept in one ObservableCollection, updated in place on every change, so the row under the pointer survives a tap.
using System.Collections.ObjectModel;
using System.ComponentModel;
using FlyPad.Core.Explorer;
using FlyPad.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;

namespace FlyPad.Panel;

/// <summary>
/// The open folder's header and tree, or an Open Folder button when no folder is open. A tap selects the row and opens it
/// (a file as the preview tab) in the tap itself; a double tap adds "make permanent" (both handled, never exclusive). Rows
/// drag with a private data format, so only a drag from this tree is a move; files dropped from File Explorer go out
/// through <see cref="FilesDropped"/> (opened as tabs, never moved). Tree keys (Windows, as VS Code): Enter opens, F2
/// renames, Delete deletes, arrows navigate, expand and collapse, Ctrl+C/X/V copy, cut and paste, typing filters and
/// Backspace edits the filter. Esc goes through <see cref="HandleEscape"/>. UI thread only.
/// </summary>
public sealed partial class ExplorerView : UserControl
{
    /// <summary>The private drag format of a tree row (its path); the macOS app declares the same identifier.</summary>
    private const string RowFormat = "com.math2it.flypad.tree-row";
    /// <summary>The key of the new name's row (New File / New Folder); never a path (no path holds a NUL).</summary>
    private const string CreateKey = "\0new";

    private readonly ObservableCollection<ExplorerRowItem> _items = [];
    private ExplorerController? _controller;
    /// <summary>What the open name field edits (a row's path, or the create target), once the field was focused; null without a field.</summary>
    private string? _editingKey;
    /// <summary>The last error the name field showed (a new one focuses the field again).</summary>
    private string? _editingError;
    /// <summary>Enter or Esc already ended (or is ending) the current name field: losing the focus then commits nothing.</summary>
    private bool _fieldEnded;
    /// <summary>A tree key or typed text changed the rows or the selection: the selected row takes the keyboard after the sync.</summary>
    private bool _keyMoved;
    /// <summary>Esc, or Enter on a rename, ended the name field: the selected row takes the keyboard once the field closes.</summary>
    private bool _refocusOnClose;

    public ExplorerView()
    {
        InitializeComponent();
        List.ItemsSource = _items;
        // Handled events too: a list item may mark its taps handled.
        List.AddHandler(TappedEvent, new TappedEventHandler(OnTapped), true);
        List.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler(OnDoubleTapped), true);
        List.AddHandler(ContextRequestedEvent, new TypedEventHandler<UIElement, ContextRequestedEventArgs>(OnContextRequested), true);
        List.AddHandler(CharacterReceivedEvent, new TypedEventHandler<UIElement, CharacterReceivedRoutedEventArgs>(OnCharacterReceived), true);
        List.DragItemsStarting += OnDragItemsStarting;
        // Handled events too: the list's own drag handling must not hide a drop from the tree.
        List.AddHandler(DragOverEvent, new DragEventHandler(OnDragOver), true);
        List.AddHandler(DropEvent, new DragEventHandler(OnDrop), true);
        List.PreviewKeyDown += OnPreviewKeyDown;
        List.LostFocus += OnLostFocus;
        // A scroll target set while the sidebar was hidden is scrolled to once it shows.
        List.Loaded += (_, _) => Sync();
        // The PNG fallback is decoded for the window's scale; a fallback or a new scale gives the rows new images.
        Loaded += (_, _) => TrackScale();
        FileIconImages.Changed += () =>
        {
            foreach (ExplorerRowItem item in _items) item.RefreshIcon();
        };
        SetUpHeader();
        OpenFolderButton.Click += (_, _) => OpenFolderRequested?.Invoke();
        ClearFilterButton.Click += (_, _) =>
        {
            if (_controller is not null) _controller.Filter = "";
        };
        SetHelp(ClearFilterButton, "Clear Filter (Esc)");
    }

    /// <summary>Open Folder… (the "⋯" menu, the empty state's button): the host shows its folder picker.</summary>
    public event Action? OpenFolderRequested;

    /// <summary>Files or folders dropped on the tree from another app (File Explorer): the host opens them as tabs (a folder as the Explorer's folder), never moves them.</summary>
    public event Action<IReadOnlyList<string>>? FilesDropped;

    /// <summary>The Explorer this view draws and acts on; null shows the empty state.</summary>
    public ExplorerController? Controller
    {
        get => _controller;
        set
        {
            if (ReferenceEquals(_controller, value)) return;
            if (_controller is not null) _controller.Changed -= Sync;
            _controller = value;
            if (_controller is not null) _controller.Changed += Sync;
            _editingKey = null;
            _editingError = null;
            Sync();
        }
    }

    /// <summary>True while the keyboard is in the view (a row, the name field, the header's buttons).</summary>
    public bool HasKeyboardFocus => FocusIsIn(this);

    /// <summary>True while the shown tree is filtered: Esc clears the filter first, wherever the keyboard is.</summary>
    public bool HasFilter => _controller is { Visible: true, Filter.Length: > 0 };

    /// <summary>
    /// Esc, in the controller's order: ends the name field (the row takes the keyboard back), else clears the filter. False
    /// when it did neither: the host then hides the panel. The host's key handler sees Esc before this view does.
    /// </summary>
    public bool HandleEscape()
    {
        if (_controller is not { } controller) return false;
        if (controller.NameField is not null)
        {
            _fieldEnded = true;
            _refocusOnClose = HasKeyboardFocus;
        }
        return controller.HandleEscape();
    }

    /// <summary>The icons' scale follows this view's window (its monitor's DPI).</summary>
    private void TrackScale()
    {
        if (XamlRoot is not { } root) return;
        FileIconImages.SetScale(root.RasterizationScale);
        root.Changed -= OnXamlRootChanged;
        root.Changed += OnXamlRootChanged;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FileIconImages.SetScale(sender.RasterizationScale);

    // Header

    private void SetUpHeader()
    {
        SetHelp(NewFileButton, "New File…");
        SetHelp(NewFolderButton, "New Folder…");
        SetHelp(RefreshButton, "Refresh Explorer");
        SetHelp(CollapseAllButton, "Collapse Folders in Explorer");
        SetHelp(MoreActionsButton, "More Actions");
        NewFileButton.Click += (_, _) => _controller?.BeginCreate(isDirectory: false);
        NewFolderButton.Click += (_, _) => _controller?.BeginCreate(isDirectory: true);
        RefreshButton.Click += (_, _) => _controller?.Refresh();
        CollapseAllButton.Click += (_, _) => _controller?.CollapseAll();

        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            menu.Items.Add(Item("Open Folder…", () => OpenFolderRequested?.Invoke()));
            MenuFlyoutItem close = Item("Close Folder", () => _controller?.CloseFolder());
            close.IsEnabled = _controller?.Root is not null;
            menu.Items.Add(close);
        };
        MoreActionsButton.Flyout = menu;
    }

    private static void SetHelp(FrameworkElement element, string text)
    {
        ToolTipService.SetToolTip(element, text);
        AutomationProperties.SetName(element, text);
    }

    private static MenuFlyoutItem Item(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    // Sync

    /// <summary>Brings the header, the rows, the selection, the name field and the scroll position up to the controller's state.</summary>
    private void Sync()
    {
        ExplorerController? controller = _controller;
        string? root = controller?.Root;
        HeaderTitle.Text = root is null ? "Explorer" : FolderName(root);
        ToolTipService.SetToolTip(HeaderTitle, root);
        HeaderActions.Visibility = root is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = root is null ? Visibility.Visible : Visibility.Collapsed;
        TreeArea.Visibility = root is null ? Visibility.Collapsed : Visibility.Visible;

        IReadOnlyList<FileTree.Row> rows = controller?.Rows ?? [];
        string filter = controller?.Filter ?? "";
        FilterBar.Visibility = filter.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FilterText.Text = filter;
        bool rootLoading = root is not null && controller!.Loading.Contains(root);
        RootSpinner.IsActive = rootLoading;
        RootSpinner.Visibility = rootLoading ? Visibility.Visible : Visibility.Collapsed;
        NoMatches.Visibility = !rootLoading && rows.Count == 0 && filter.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        ExplorerController.NameFieldState? field = controller?.NameField;
        bool fieldClosed = field is null && _editingKey is not null;
        // Read before the rows change: a removed row that had the keyboard would hand it to the next tab stop.
        ExplorerRowItem? focusedRow = FocusedRow();
        bool emptyListFocused = XamlRoot is not null && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), List);
        Reconcile(Wanted(rows, field, root));

        string? renaming = (field?.Target as ExplorerController.NameTarget.Rename)?.Path;
        ExplorerController.ClipboardEntry? clipboard = controller?.Clipboard;
        ExplorerRowItem? editing = null;
        foreach (ExplorerRowItem item in _items)
        {
            bool isEditing = item.IsCreate || (renaming is not null && string.Equals(item.Path, renaming, StringComparison.Ordinal));
            item.SetField(isEditing, isEditing ? field?.Error : null);
            item.SetState(
                loading: !item.IsCreate && controller!.Loading.Contains(item.Path),
                cut: clipboard is { IsCut: true } && SamePath(clipboard.Path, item.Path));
            if (isEditing) editing = item;
        }

        // The list's selection follows the controller only (its own changes are not read back).
        List.SelectedItem = Find(controller?.Selection);

        // Scrolled once the list is up (also when the reveal set it while the sidebar was hidden).
        if (controller?.ScrollTarget is { } target && List.IsLoaded)
        {
            if (Find(target) is { } item) List.ScrollIntoView(item);
            controller.ScrollTarget = null;
        }

        SyncField(editing, field);
        // After a key the focused row may be gone (a collapse, a filter): the keyboard stays in the tree, on the selection.
        // Otherwise only when the tree had the keyboard: a reveal or a refresh must not take it from the editor or scroll the list.
        if (_keyMoved) FocusSelectedRow(FocusState.Keyboard);
        else if (fieldClosed && _refocusOnClose) FocusSelectedRow(FocusState.Programmatic);
        // The focused row went away (a filter with no match, a refresh): the keyboard stays in the tree.
        else if (focusedRow is not null && !fieldClosed && !_items.Contains(focusedRow)) FocusSelectedRow(FocusState.Programmatic, onlyIfLost: true);
        // The empty list had the keyboard and has rows again (the filter cleared): a row takes it back.
        else if (emptyListFocused && _items.Count > 0) FocusSelectedRow(FocusState.Programmatic);
        _keyMoved = false;
        if (field is null) _refocusOnClose = false;
    }

    /// <summary>The rows to show: the controller's, with the new name's row first in its folder (at the top for the root).</summary>
    private static List<(FileTree.Row Row, bool IsCreate)> Wanted(IReadOnlyList<FileTree.Row> rows,
        ExplorerController.NameFieldState? field, string? root)
    {
        var wanted = new List<(FileTree.Row Row, bool IsCreate)>(rows.Count + 1);
        foreach (FileTree.Row row in rows) wanted.Add((row, false));
        if (field?.Target is ExplorerController.NameTarget.Create create && root is not null)
        {
            int index = 0;
            int depth = 0;
            if (!SamePath(create.Folder, root))
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (!SamePath(rows[i].Path, create.Folder)) continue;
                    index = i + 1;
                    depth = rows[i].Depth + 1;
                    break;
                }
            }
            wanted.Insert(index, (new FileTree.Row(CreateKey, "", depth, create.IsDirectory, false), true));
        }
        return wanted;
    }

    /// <summary>Updates the items in place: rows no longer shown go first (a collapse removes one block), then new ones are inserted where they show.</summary>
    private void Reconcile(List<(FileTree.Row Row, bool IsCreate)> wanted)
    {
        var shown = new HashSet<string>(wanted.Select(entry => entry.Row.Path), StringComparer.Ordinal);
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!shown.Contains(_items[i].Path)) _items.RemoveAt(i);
        }
        for (int i = 0; i < wanted.Count; i++)
        {
            (FileTree.Row row, bool isCreate) = wanted[i];
            if (i < _items.Count && string.Equals(_items[i].Path, row.Path, StringComparison.Ordinal))
            {
                _items[i].Update(row);
                continue;
            }
            int found = -1;
            for (int j = i + 1; j < _items.Count; j++)
            {
                if (string.Equals(_items[j].Path, row.Path, StringComparison.Ordinal))
                {
                    found = j;
                    break;
                }
            }
            if (found >= 0)
            {
                _items.Move(found, i);
                _items[i].Update(row);
            }
            else
            {
                _items.Insert(i, new ExplorerRowItem(row, isCreate));
            }
        }
        while (_items.Count > wanted.Count) _items.RemoveAt(_items.Count - 1);
    }

    /// <summary>Focuses the name field when it opens (with its text set once) and again when it shows a new error.</summary>
    private void SyncField(ExplorerRowItem? editing, ExplorerController.NameFieldState? field)
    {
        if (editing is null || field is null)
        {
            _editingKey = null;
            _editingError = null;
            return;
        }
        string key = field.Target switch
        {
            ExplorerController.NameTarget.Create create => $"{CreateKey}\0{create.Folder}\0{create.IsDirectory}",
            _ => editing.Path,
        };
        bool opened = !string.Equals(_editingKey, key, StringComparison.Ordinal);
        bool newError = field.Error is not null && !string.Equals(field.Error, _editingError, StringComparison.Ordinal);
        _editingKey = key;
        _editingError = field.Error;
        if (!opened && !newError) return;
        _fieldEnded = false;
        _refocusOnClose = false;
        string? text = opened ? field.Text : null;
        bool isDirectory = editing.Row.IsDirectory;
        List.ScrollIntoView(editing);
        // After the layout pass: the row's container (and its field) exists only once the list realized it.
        DispatcherQueue.TryEnqueue(() => FocusField(editing, text, isDirectory));
    }

    /// <param name="text">The field's text to set (the name being renamed, empty for a new name); null keeps what was typed.</param>
    private void FocusField(ExplorerRowItem item, string? text, bool isDirectory)
    {
        if (!item.IsEditing || List.ContainerFromItem(item) is not ListViewItem container || FindBox(container) is not { } box) return;
        if (box.Tag is null)
        {
            // Containers are recycled: each field is hooked once.
            box.TextChanged += (_, _) =>
            {
                if (box.Visibility == Visibility.Visible) _controller?.SetNameText(box.Text);
            };
            AutomationProperties.SetName(box, "Name");
            box.Tag = true;
        }
        if (text is not null) box.Text = text;
        box.Focus(FocusState.Programmatic);
        // A file's name is selected without its extension, as in VS Code.
        int stem = isDirectory || item.IsCreate ? box.Text.Length : System.IO.Path.GetFileNameWithoutExtension(box.Text).Length;
        box.Select(0, stem > 0 ? stem : box.Text.Length);
    }

    private static TextBox? FindBox(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBox box) return box;
            if (FindBox(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>The shown row at <paramref name="path"/> (Windows paths: case ignored, as a reveal may spell it otherwise).</summary>
    private ExplorerRowItem? Find(string? path) =>
        path is null ? null : _items.FirstOrDefault(item => !item.IsCreate && SamePath(item.Path, path));

    /// <summary>The row an input event came from, and whether it came from inside the row's name field.</summary>
    private (ExplorerRowItem? Row, bool InField) RowAt(object source)
    {
        bool inField = false;
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is TextBox) inField = true;
            if (node is ListViewItem container) return (List.ItemFromContainer(container) as ExplorerRowItem, inField);
            if (ReferenceEquals(node, List)) break;
        }
        return (null, inField);
    }

    /// <summary>The row whose container (or a part of it) has the keyboard; null otherwise.</summary>
    private ExplorerRowItem? FocusedRow()
    {
        if (XamlRoot is null) return null;
        for (var node = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ListViewItem container) return List.ItemFromContainer(container) as ExplorerRowItem;
            if (ReferenceEquals(node, List)) break;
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

    /// <summary>The selected row takes the keyboard (scrolled into view first), else the first shown row, else the empty list itself.</summary>
    /// <param name="onlyIfLost">Only when the keyboard has left the list meanwhile.</param>
    private void FocusSelectedRow(FocusState state, bool onlyIfLost = false)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_controller?.NameField is not null) return;
            if (onlyIfLost && FocusIsIn(List)) return;
            if (List.SelectedItem is { } item)
            {
                List.ScrollIntoView(item);
                List.UpdateLayout();
                if (List.ContainerFromItem(item) is ListViewItem container && container.Focus(state))
                {
                    List.IsTabStop = false;
                    return;
                }
            }
            for (int i = 0; i < _items.Count; i++)
            {
                if (List.ContainerFromIndex(i) is not ListViewItem first) continue;
                if (first.Focus(state))
                {
                    List.IsTabStop = false;
                    return;
                }
                break;
            }
            // An empty list is no tab stop (its rows are), so it would refuse the keyboard: it takes it until a row does.
            List.IsTabStop = true;
            List.Focus(state);
        });
    }

    // Taps and the context menu

    /// <summary>A tap selects the row and opens it in the same frame: a folder opens or closes, a file opens as the preview tab.</summary>
    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        (ExplorerRowItem? row, bool inField) = RowAt(e.OriginalSource);
        if (_controller is null || row is null || row.IsCreate || inField) return;
        _controller.Click(row.Row);
    }

    /// <summary>A double tap comes after the first tap's <see cref="OnTapped"/>, and adds "make permanent" to it.</summary>
    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        (ExplorerRowItem? row, bool inField) = RowAt(e.OriginalSource);
        if (_controller is null || row is null || row.IsCreate || inField) return;
        _controller.DoubleClick(row.Row);
    }

    /// <summary>Right-click, Shift+F10 or the menu key: a row's menu, or the folder's on the empty space. The name field keeps its own.</summary>
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (_controller is not { Root: { } root }) return;
        (ExplorerRowItem? row, bool inField) = RowAt(e.OriginalSource);
        if (inField || row?.IsCreate == true) return;
        e.Handled = true;
        MenuFlyout menu = row is null ? FolderMenu(root) : RowMenu(row.Row);
        if (e.TryGetPosition(List, out Point point)) menu.ShowAt(List, point);
        else menu.ShowAt((row is null ? null : List.ContainerFromItem(row) as FrameworkElement) ?? List);
    }

    /// <summary>A row's menu: each action that works on the selection selects the row first.</summary>
    private MenuFlyout RowMenu(FileTree.Row row)
    {
        string path = row.Path;
        var menu = new MenuFlyout();
        menu.Items.Add(Item("New File…", () => Later(controller =>
        {
            controller.Selection = path;
            controller.BeginCreate(isDirectory: false);
        })));
        menu.Items.Add(Item("New Folder…", () => Later(controller =>
        {
            controller.Selection = path;
            controller.BeginCreate(isDirectory: true);
        })));
        menu.Items.Add(Item("Reveal in File Explorer", () => ShellActions.ShowInExplorer(path)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Cut", () => OnSelection(path, controller => controller.CutSelection())));
        menu.Items.Add(Item("Copy", () => OnSelection(path, controller => controller.CopySelection())));
        menu.Items.Add(PasteItem(() => OnSelection(path, controller => controller.Paste())));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Copy Path", () => ShellActions.CopyText(path)));
        menu.Items.Add(Item("Copy Relative Path", () =>
        {
            if (_controller is { } controller) ShellActions.CopyText(controller.RelativePath(path));
        }));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Rename…", () => Later(controller =>
        {
            controller.Selection = path;
            controller.BeginRename();
        })));
        menu.Items.Add(Item("Delete", () => OnSelection(path, controller => controller.DeleteSelection())));
        return menu;
    }

    /// <summary>The empty space's menu: acts on the folder itself.</summary>
    private MenuFlyout FolderMenu(string root)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item("New File…", () => Later(controller =>
        {
            controller.Selection = null;
            controller.BeginCreate(isDirectory: false);
        })));
        menu.Items.Add(Item("New Folder…", () => Later(controller =>
        {
            controller.Selection = null;
            controller.BeginCreate(isDirectory: true);
        })));
        menu.Items.Add(Item("Reveal in File Explorer", () => ShellActions.ShowInExplorer(root)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(PasteItem(() => OnSelection(null, controller => controller.Paste())));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Copy Path", () => ShellActions.CopyText(root)));
        return menu;
    }

    private MenuFlyoutItem PasteItem(Action action)
    {
        MenuFlyoutItem paste = Item("Paste", action);
        paste.IsEnabled = _controller?.Clipboard is not null;
        return paste;
    }

    private void OnSelection(string? path, Action<ExplorerController> action)
    {
        if (_controller is not { } controller) return;
        controller.Selection = path;
        action(controller);
    }

    /// <summary>After the menu closed (it takes the keyboard back as it closes), so a name field keeps the keyboard.</summary>
    private void Later(Action<ExplorerController> action) =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_controller is { } controller) action(controller);
        });

    // Keys

    /// <summary>
    /// In the name field: Enter commits, Esc cancels, Up/Down stay in the field. Elsewhere in the tree: the tree keys go to
    /// the controller and are handled, so the list's own key handling never moves a selection the controller does not know.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_controller is not { } controller) return;
        if (e.OriginalSource is TextBox box)
        {
            if (controller.NameField is not null) FieldKey(controller, box, e);
            return;
        }
        if (controller.NameField is not null || controller.Root is null) return;
        bool ctrl = IsDown(VirtualKey.Control);
        bool shift = IsDown(VirtualKey.Shift);
        bool alt = e.KeyStatus.IsMenuKeyDown;
        bool plain = !ctrl && !shift && !alt;
        bool ctrlOnly = ctrl && !shift && !alt;
        if (plain && e.Key == VirtualKey.Escape)
        {
            if (!HandleEscape()) return;
            e.Handled = true;
            MarkKeyMoved();
            return;
        }
        ExplorerCommand? command = e.Key switch
        {
            VirtualKey.Up when plain => ExplorerCommand.Up,
            VirtualKey.Down when plain => ExplorerCommand.Down,
            VirtualKey.Left when plain => ExplorerCommand.Left,
            VirtualKey.Right when plain => ExplorerCommand.Right,
            VirtualKey.Enter when plain => ExplorerCommand.Open,
            VirtualKey.F2 when plain => ExplorerCommand.Rename,
            VirtualKey.Delete when plain => ExplorerCommand.Delete,
            VirtualKey.Back when plain => ExplorerCommand.Backspace,
            VirtualKey.C when ctrlOnly => ExplorerCommand.Copy,
            VirtualKey.X when ctrlOnly => ExplorerCommand.Cut,
            VirtualKey.V when ctrlOnly => ExplorerCommand.Paste,
            _ => null,
        };
        if (command is not { } tree) return;
        // Backspace with no filter is not the tree's.
        if (!controller.Handle(tree)) return;
        e.Handled = true;
        if (tree is not (ExplorerCommand.Rename or ExplorerCommand.Open or ExplorerCommand.Delete)) MarkKeyMoved();
    }

    private void FieldKey(ExplorerController controller, TextBox box, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                _fieldEnded = true;
                // The row takes the keyboard back once the field closes, except after a new file: its tab takes it (the controller).
                _refocusOnClose = controller.NameField?.Target is not ExplorerController.NameTarget.Create { IsDirectory: false };
                controller.SetNameText(box.Text);
                controller.CommitNameField();
                // A name refused at once keeps the field open (its error focuses it again).
                if (controller.NameField?.Error is not null)
                {
                    _fieldEnded = false;
                    _refocusOnClose = false;
                }
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                HandleEscape();
                break;
            case VirtualKey.Up:
            case VirtualKey.Down:
                e.Handled = true;
                break;
        }
    }

    /// <summary>Text typed in the tree (not in the name field, not a Ctrl or Alt shortcut; AltGr's Ctrl+Alt is text) adds to the filter.</summary>
    private void OnCharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        if (_controller is not { Root: not null } controller || controller.NameField is not null || RowAt(e.OriginalSource).InField) return;
        char character = e.Character;
        bool ctrl = IsDown(VirtualKey.Control);
        bool alt = e.KeyStatus.IsMenuKeyDown;
        if (char.IsControl(character) || ctrl != alt) return;
        e.Handled = true;
        controller.Type(character.ToString());
        MarkKeyMoved();
    }

    /// <summary>
    /// The next sync comes from a tree key: the selected row takes the keyboard. A key that changed nothing raises no
    /// change, so the mark is dropped after the change it posted (the controller posts on this queue, before Low).
    /// </summary>
    private void MarkKeyMoved()
    {
        _keyMoved = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _keyMoved = false);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // Drag and drop

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (_controller is null || _controller.NameField is not null || e.Items.FirstOrDefault() is not ExplorerRowItem { IsCreate: false } row)
        {
            e.Cancel = true;
            return;
        }
        e.Data.SetData(RowFormat, row.Path);
        e.Data.RequestedOperation = DataPackageOperation.Move;
    }

    /// <summary>A tree row is taken as a move; files from other apps are accepted (as a copy) by the panel's own drag handler.</summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_controller?.Root is null || !e.DataView.Contains(RowFormat)) return;
        e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(RowFormat)) DropRow(e);
        else if (e.DataView.Contains(StandardDataFormats.StorageItems)) DropFiles(e);
    }

    /// <summary>A row dropped on a folder row moves into it; on a file row, into that file's folder; elsewhere, into the root.</summary>
    private async void DropRow(DragEventArgs e)
    {
        if (_controller is not { Root: { } root } controller) return;
        e.Handled = true;
        // The target is read before the wait: the rows may change meanwhile.
        ExplorerRowItem? target = RowUnder(e);
        if (target?.IsCreate == true) target = null;
        string folder = target is null ? root
            : target.Row.IsDirectory ? target.Path
            : FileTree.ParentRow(target.Path, controller.Rows, true)?.Path ?? root;
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            if (await e.DataView.GetDataAsync(RowFormat) is string path && ReferenceEquals(_controller, controller))
            {
                bool moved = controller.Drop(path, folder);
                AppLog.Info($"explorer drop {(moved ? "accepted" : "refused")} from={path} to={folder}");
            }
            else
            {
                AppLog.Info("explorer drop refused: unreadable row");
            }
        }
        catch (Exception ex)
        {
            AppLog.Info($"explorer drop failed: {ex.GetType().Name}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// The row under the drop point, found from its coordinates: the drop's source is often the list itself (or its
    /// scroll viewer), not the row. Null on the empty space, or on the new name's row.
    /// </summary>
    private ExplorerRowItem? RowUnder(DragEventArgs e)
    {
        Point point = e.GetPosition(null);
        foreach (UIElement element in VisualTreeHelper.FindElementsInHostCoordinates(point, List))
        {
            if (element is ListViewItem container)
                return List.ItemFromContainer(container) is ExplorerRowItem { IsCreate: false } row ? row : null;
        }
        return null;
    }

    /// <summary>Files and folders from another app, anywhere on the tree: they go out to the host to open (never a move).</summary>
    private async void DropFiles(DragEventArgs e)
    {
        e.Handled = true;
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            List<string> paths = [.. items.Select(item => item.Path).Where(path => !string.IsNullOrEmpty(path))];
            AppLog.Info($"explorer files dropped count={paths.Count}");
            if (paths.Count > 0) FilesDropped?.Invoke(paths);
        }
        catch (Exception ex)
        {
            AppLog.Info($"explorer files drop failed: {ex.GetType().Name}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    // The name field losing the keyboard

    /// <summary>The name field losing the keyboard commits it (as VS Code); a name refused at once just closes the field.</summary>
    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (_fieldEnded || e.OriginalSource is not TextBox box || _controller?.NameField is null) return;
        _fieldEnded = true;
        _controller.SetNameText(box.Text);
        _controller.CommitNameField();
        if (_controller.NameField?.Error is not null) _controller.CancelNameField();
    }

    // Helpers

    /// <summary>The folder's name; a drive root ("C:\") shows itself.</summary>
    private static string FolderName(string root)
    {
        string name = System.IO.Path.GetFileName(root);
        return name.Length > 0 ? name : root;
    }

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>One shown row of the Explorer tree (or the new name's row), as the list's item template binds it.</summary>
public sealed partial class ExplorerRowItem : INotifyPropertyChanged
{
    private const string ChevronRight = "\uE76C";
    private const string ChevronDown = "\uE70D";
    /// <summary>The indent of one tree level, in DIPs.</summary>
    private const double LevelIndent = 12;

    internal ExplorerRowItem(FileTree.Row row, bool isCreate)
    {
        Row = row;
        IsCreate = isCreate;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public FileTree.Row Row { get; private set; }

    /// <summary>The row's path; the new name's row has a key that is no path.</summary>
    public string Path => Row.Path;

    public string Name => Row.Name;

    /// <summary>The new name's row (New File / New Folder): only its name field shows.</summary>
    public bool IsCreate { get; }

    /// <summary>The row's padding: its depth's indent on the left.</summary>
    public Thickness Indent => new(4 + Row.Depth * LevelIndent, 0, 6, 0);

    public string ChevronGlyph => Row.Expanded ? ChevronDown : ChevronRight;

    /// <summary>Files keep the chevron's column empty, so names line up.</summary>
    public Visibility ChevronVisibility => Row.IsDirectory && !IsCreate ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The entry's colored icon (an open folder's when expanded); the new name's row shows a plain file or folder.</summary>
    public ImageSource Icon => FileIconImages.Image(Name, Row.IsDirectory, Row.Expanded);

    public bool IsEditing { get; private set; }

    public Visibility LabelVisibility => IsEditing ? Visibility.Collapsed : Visibility.Visible;

    public Visibility FieldVisibility => IsEditing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Why the name field's last commit was refused; null otherwise.</summary>
    public string? Error { get; private set; }

    public Visibility ErrorVisibility => Error is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The folder's listing has taken longer than the controller's spinner delay.</summary>
    public bool IsLoading { get; private set; }

    public Visibility LoadingVisibility => IsLoading ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A cut row (FlyPad's clipboard) is dimmed.</summary>
    public double RowOpacity { get; private set; } = 1;

    internal void Update(FileTree.Row row)
    {
        if (row == Row) return;
        FileTree.Row old = Row;
        Row = row;
        if (!string.Equals(old.Name, row.Name, StringComparison.Ordinal)) Raise(nameof(Name));
        if (old.Depth != row.Depth) Raise(nameof(Indent));
        if (old.Expanded != row.Expanded) Raise(nameof(ChevronGlyph));
        if (old.IsDirectory != row.IsDirectory) Raise(nameof(ChevronVisibility));
        if (!string.Equals(old.Name, row.Name, StringComparison.Ordinal) || old.IsDirectory != row.IsDirectory
            || old.Expanded != row.Expanded) Raise(nameof(Icon));
    }

    /// <summary>The shared images changed (an SVG fell back to its PNG, or the scale changed).</summary>
    internal void RefreshIcon() => Raise(nameof(Icon));

    internal void SetField(bool isEditing, string? error)
    {
        if (isEditing != IsEditing)
        {
            IsEditing = isEditing;
            Raise(nameof(IsEditing));
            Raise(nameof(LabelVisibility));
            Raise(nameof(FieldVisibility));
        }
        if (!string.Equals(error, Error, StringComparison.Ordinal))
        {
            Error = error;
            Raise(nameof(Error));
            Raise(nameof(ErrorVisibility));
        }
    }

    internal void SetState(bool loading, bool cut)
    {
        if (loading != IsLoading)
        {
            IsLoading = loading;
            Raise(nameof(IsLoading));
            Raise(nameof(LoadingVisibility));
        }
        double opacity = cut ? 0.5 : 1;
        if (opacity != RowOpacity)
        {
            RowOpacity = opacity;
            Raise(nameof(RowOpacity));
        }
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>
/// The colored file-type icons (assets/file-icons, copied to Assets\file-icons next to FlyPad.exe): the lookup from
/// map.json (<see cref="FileIcons"/>) and one shared image per icon name, never one per row. Each icon is its SVG
/// (<see cref="SvgImageSource"/>); an SVG that fails to open falls back silently to its 32 px PNG decoded at 16 DIPs for
/// the window's scale. The environment variable <c>FLYPAD_FILE_ICONS=png</c> uses the PNGs from the start. The log says
/// which source each run uses ("file icons source=…") and every fallback. UI thread only.
/// </summary>
internal static class FileIconImages
{
    /// <summary>"png": every icon is its PNG (the SvgImageSource fallback, chosen up front); anything else: SVG first.</summary>
    private const string SourceVariable = "FLYPAD_FILE_ICONS";
    /// <summary>The icon size, in DIPs.</summary>
    private const int Size = 16;

    private static readonly string Folder = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "file-icons");
    private static readonly Dictionary<string, ImageSource> Images = new(StringComparer.Ordinal);
    /// <summary>The icons whose SVG failed to open: their PNG from then on.</summary>
    private static readonly HashSet<string> FailedSvgs = new(StringComparer.Ordinal);
    private static readonly bool PngOnly =
        string.Equals(Environment.GetEnvironmentVariable(SourceVariable), "png", StringComparison.OrdinalIgnoreCase);
    private static FileIcons? _lookup;
    private static double _scale = 1;
    private static bool _logged;

    /// <summary>An SVG fell back to its PNG, or the PNGs were dropped for a new scale: the rows take their image again.</summary>
    public static event Action? Changed;

    /// <summary>The lookup from map.json; the plain file and folder icons when it is missing or invalid.</summary>
    public static FileIcons Lookup => _lookup ??= LoadLookup();

    /// <summary>The shared image of an entry called <paramref name="name"/>.</summary>
    public static ImageSource Image(string name, bool isDirectory, bool expanded) =>
        Get(Lookup.IconName(name, isDirectory, expanded));

    /// <summary>The shared image of the icon <paramref name="icon"/> (an icon name of map.json).</summary>
    public static ImageSource Get(string icon)
    {
        if (Images.TryGetValue(icon, out ImageSource? cached)) return cached;
        if (!_logged)
        {
            _logged = true;
            AppLog.Info($"file icons source={(PngOnly ? "png" : "svg")}");
        }
        ImageSource image = PngOnly || FailedSvgs.Contains(icon) ? Png(icon) : Svg(icon);
        Images[icon] = image;
        return image;
    }

    /// <summary>The window's rasterization scale: the images are made again for a new one (rasterized and decoded at its pixels).</summary>
    public static void SetScale(double scale)
    {
        if (scale <= 0 || Math.Abs(scale - _scale) < 0.01) return;
        _scale = scale;
        if (Images.Count == 0) return;
        Images.Clear();
        Changed?.Invoke();
    }

    /// <summary>The icon's size in pixels at the window's scale.</summary>
    private static int Pixels => (int)Math.Round(Size * _scale);

    private static ImageSource Svg(string icon)
    {
        // The SVGs have only a viewBox: rasterized at the icon's pixel size, so they stay crisp at any scale.
        var svg = new SvgImageSource(new Uri(System.IO.Path.Combine(Folder, "svg", icon + ".svg")))
        {
            RasterizePixelWidth = Pixels,
            RasterizePixelHeight = Pixels,
        };
        svg.OpenFailed += (_, args) =>
        {
            AppLog.Info($"file icons svg failed icon={icon} status={args.Status}: png from now on");
            FailedSvgs.Add(icon);
            Images[icon] = Png(icon);
            Changed?.Invoke();
        };
        return svg;
    }

    private static BitmapImage Png(string icon) =>
        new(new Uri(System.IO.Path.Combine(Folder, "png", icon + "@2x.png"))) { DecodePixelWidth = Pixels };

    private static FileIcons LoadLookup()
    {
        try
        {
            return new FileIcons(File.ReadAllText(System.IO.Path.Combine(Folder, "map.json")));
        }
        catch (Exception error)
        {
            AppLog.Info($"file icons: map.json not loaded: {error.GetType().Name}");
            return new FileIcons("""{"fileNames":{},"fileExtensions":{},"file":"file","folder":"folder","folderExpanded":"folder-open"}""");
        }
    }
}
