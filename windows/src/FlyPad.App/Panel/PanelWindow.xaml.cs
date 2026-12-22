// The panel window: the tab row (WinUI TabView), the Explorer sidebar (ExplorerView), the toolbar and the editor area over
// the window's backdrop. Mac: PanelRootView and TabBarView (App/Panel) and EditorPanel (App/Float). Float/PanelController
// places, shows and hides it the Settings tab (Settings/SettingsView) and the Update button.
using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;
using FlyPad.Core.Explorer;
using FlyPad.Controls;
using FlyPad.Services;
using FlyPad.Settings;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using VirtualKey = Windows.System.VirtualKey;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using WinRT.Interop;

namespace FlyPad.Panel;

/// <summary>
/// The tabs, the toolbar and the editor, rendered from <see cref="PanelEditorModel"/> whenever it or its store changes.
/// A click on a tab selects it in the click itself; in the same frame the editor area shows a placeholder of the same
/// shape (its spinner fades in after 150 ms), and the editor shows once the page answered. UI thread only.
/// </summary>
public sealed partial class PanelWindow : Window
{
    /// <summary>The "Unsaved changes" dot (orange, as macOS's).</summary>
    private static readonly Windows.UI.Color UnsavedColor = Windows.UI.Color.FromArgb(255, 0xF7, 0x63, 0x0C);

    private readonly PanelEditorModel _model;
    private readonly SettingsService _settings;
    private readonly ThemeService _theme;
    private readonly Dictionary<Guid, TabEntry> _tabEntries = [];
    /// <summary>Each file's path as the toolbar shows it, once its <c>.git</c> lookup finished.</summary>
    private readonly Dictionary<string, string> _displayPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pathLookups = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherQueueTimer _spinnerDelay;
    private readonly ScalarTransition _spinnerFade = new();
    /// <summary>The window changes the tab view itself: its events are not the user's.</summary>
    private bool _syncing;
    /// <summary>The tab view is moving a dragged tab (removed, not inserted yet): its selection changes are not clicks.</summary>
    private bool _tabMoving;
    private bool _isActive;
    private bool _editorStarted;
    private bool _settingsShown;
    private bool _closing;
    /// <summary>The wait the placeholder shows (<see cref="PanelEditorModel.WaitGeneration"/>); -1 while it is hidden.</summary>
    private int _placeholderGeneration = -1;
    /// <summary>The tab under a middle-button press.</summary>
    private Guid? _middlePress;
    /// <summary>Where dragged files would open on the tab row; null elsewhere.</summary>
    private int? _dropIndex;
    /// <summary>The "Save changes?" dialogs, one after another (a window shows one ContentDialog at a time).</summary>
    private Task _dialogs = Task.CompletedTask;
    /// <summary>A "Save changes?" dialog is up.</summary>
    private bool _closeDialogOpen;
    /// <summary>The Explorer's "Delete?" dialog is up.</summary>
    private bool _deleteDialogOpen;
    /// <summary>The sidebar divider is being dragged: the sidebar's width when it started, and the pointer's x then.</summary>
    private (double Width, double X)? _dividerDrag;
    /// <summary>How long a show or a hide of the sidebar slides, in ms.</summary>
    private const double SidebarSlideMs = 250;
    /// <summary>The Explorer's visibility the sidebar shows, or slides to.</summary>
    private bool _sidebarShown;
    /// <summary>How much of the sidebar's width shows: 0 hidden, 1 shown, between them while it slides.</summary>
    private double _sidebarReveal;
    /// <summary>The sidebar is sliding: the reveal it started from, and when (a Stopwatch timestamp).</summary>
    private (double From, long Start)? _sidebarSlide;
    /// <summary>The system's "Animation effects" setting (off: the sidebar shows and hides at once).</summary>
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    internal PanelWindow(SettingsService settings, ThemeService theme, UpdateService updates)
    {
        InitializeComponent();
        _settings = settings;
        _theme = theme;
        DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
        _model = new PanelEditorModel(settings, dispatcher)
        {
            HidePanel = RequestHide,
            IsWindowActive = () => _isActive,
            PageTheme = () => _theme.Resolved == Core.Settings.AppearanceMode.Light ? EditorTheme.Light : EditorTheme.Dark,
            AskSaveChanges = AskSaveChangesAsync,
            PickSavePath = PickSavePathAsync,
            PickFolder = PickFolderAsync,
            ConfirmDelete = ConfirmDeleteAsync,
        };
        _spinnerDelay = dispatcher.CreateTimer();
        _spinnerDelay.Interval = TimeSpan.FromMilliseconds(150);
        _spinnerDelay.IsRepeating = false;
        _spinnerDelay.Tick += (_, _) =>
        {
            Spinner.OpacityTransition = _spinnerFade;
            Spinner.Opacity = 1;
        };

        Title = "FlyPad";
        Root.RequestedTheme = theme.Element;
        theme.Changed += () =>
        {
            Root.RequestedTheme = theme.Element;
            _model.ThemeChanged();
        };
        string backdrop = PanelBackdrop.Apply(this, Root);
        SetUpChrome();
        SettingsPage = new SettingsView(settings, updates, _model.SetWrap);
        SettingsPage.UpdateRequested += () => UpdateRequested?.Invoke();
        SettingsHost.Children.Add(SettingsPage);
        EditorArea.Children.Insert(0, _model.Host.WebView);
        SetUpToolbar();
        SetUpTabs();
        SetUpExplorer();

        Root.PreviewKeyDown += OnPreviewKeyDown;
        Root.AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnDragOver), true);
        Root.AddHandler(UIElement.DropEvent, new DragEventHandler(OnDrop), true);
        Root.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler((_, _) => HideDropLine()), true);
        // The tab list takes no outside data on the way up to Root, so the tab row has its own drop events.
        Tabs.TabStripDragOver += (_, e) => { if (AcceptFiles(e)) e.Handled = true; };
        // The tab list's own drag events can hide the line before this runs, so the spot is read from the drop itself.
        Tabs.TabStripDrop += (_, e) => OpenDropped(e, DropIndexAt(e.GetPosition(DropLayer)));
        Activated += (_, e) =>
        {
            _isActive = e.WindowActivationState != WindowActivationState.Deactivated;
            if (!_isActive) ShortcutRecorder.CancelActive();
        };
        AppWindow.Closing += OnClosing;
        _model.Host.WebViewReplaced += old =>
        {
            int index = EditorArea.Children.IndexOf(old);
            if (index >= 0) EditorArea.Children.RemoveAt(index);
            EditorArea.Children.Insert(Math.Max(index, 0), _model.Host.WebView);
            Render();
        };
        _model.Changed += Render;
        Render();
        AppLog.Info($"panel created backdrop={backdrop}");
    }

    // ---- Hooks (PanelController calls these) --------------------------------------------------------------------

    /// <summary>Esc, the page's Esc, or the window's close: PanelController hides the panel (and gives the keyboard back).</summary>
    internal event Action? HideRequested;

    /// <summary>The Settings tab's content (App wires the hotkey recorder to the global hotkey).</summary>
    internal SettingsView SettingsPage { get; }

    /// <summary>Between <see cref="Show"/> and <see cref="Hide"/>.</summary>
    internal bool IsShown => _model.IsPanelShown;

    /// <summary>A dialog is up (save, Open Folder, "Save changes?", "Delete?"): a click outside the panel does not close it.</summary>
    internal bool IsDialogOpen => _model.IsSaveDialogOpen || _model.IsFolderDialogOpen || _closeDialogOpen || _deleteDialogOpen;

    /// <summary>Shows the panel and gives the editor the keyboard once it is ready. Starts the editor at the first show.</summary>
    internal void Show()
    {
        _model.PanelWillShow(focus: true);
        AppWindow.Show();
        Activate();
        StartEditor();
    }

    /// <summary>Hides the panel; its tabs stay as they are.</summary>
    internal void Hide()
    {
        if (!_model.IsPanelShown) return;
        ShortcutRecorder.CancelActive();
        AppWindow.Hide();
        _model.PanelDidHide();
    }

    /// <summary>A new untitled tab (the tray's New Tab).</summary>
    internal void NewTab() => _model.NewTab();

    /// <summary>Opens files (the command line, a second launch) as tabs; the last one is shown. A folder opens in the Explorer.</summary>
    internal void OpenFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0) _model.Open(paths);
    }

    /// <summary>Shows the Settings tab (the tray's Settings…).</summary>
    internal void OpenSettings() => _model.OpenSettings();

    /// <summary>The green Update button next to "+" while an update waits (null hides it).</summary>
    internal void ShowUpdate(string? version)
    {
        UpdateButton.Visibility = version is null ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(UpdateButton, version is null ? null : $"Install FlyPad {version}");
    }

    /// <summary>The Update button (or the Settings tab's "Update to FlyPad X") was clicked: App installs.</summary>
    internal event Action? UpdateRequested;

    /// <summary>Quit: the editors' last edits and every write, then the session (never asks). No dialog opens after it.</summary>
    internal Task FlushForQuitAsync()
    {
        _closing = true;
        return _model.FlushForQuitAsync();
    }

    internal void DisposeModel() => _model.Dispose();

    private async void StartEditor()
    {
        if (_editorStarted) return;
        _editorStarted = true;
        try
        {
            await _model.Host.InitializeAsync();
        }
        catch (Exception error)
        {
            AppLog.Info($"editor not started: {error.GetType().Name}");
        }
    }

    /// <summary>Alt+F4 hides the panel; FlyPad quits from the tray or the button's menu.</summary>
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        RequestHide();
    }

    private void RequestHide()
    {
        if (HideRequested is { } hide) hide();
        else Hide();
    }

    /// <summary>Back on top after a dialog (an owned picker or a ContentDialog), so it is never left under other windows.</summary>
    private void KeepOnTop() =>
        PInvoke.SetWindowPos((HWND)WindowNative.GetWindowHandle(this), HWND.HWND_TOPMOST, 0, 0, 0, 0,
            Windows.Win32.UI.WindowsAndMessaging.SET_WINDOW_POS_FLAGS.SWP_NOMOVE | Windows.Win32.UI.WindowsAndMessaging.SET_WINDOW_POS_FLAGS.SWP_NOSIZE
            | Windows.Win32.UI.WindowsAndMessaging.SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);

    // ---- Window -------------------------------------------------------------------------------------------------

    /// <summary>No title bar: the tab row is the top of the panel and its empty space moves it. Always on top, at the
    /// saved size (the default 520x420 DIPs).</summary>
    private void SetUpChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TabDragArea);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(true, false);
        }
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "FlyPad.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        double scale = PInvoke.GetDpiForWindow((HWND)WindowNative.GetWindowHandle(this)) / 96.0;
        ScreenSize size = _settings.Current.PanelSize ?? EdgeSnap.DefaultPanelSize;
        AppWindow.Resize(new SizeInt32((int)Math.Round(size.Width * scale), (int)Math.Round(size.Height * scale)));
    }

    private void SetUpToolbar()
    {
        SetHelp(SidebarButton, "Toggle Sidebar (Ctrl+Shift+E)");
        SetHelp(TocButton, "Table of Contents");
        SetHelp(WysiwygButton, "WYSIWYG");
        SetHelp(SourceButton, "Markdown Source");
        SetHelp(WrapButton, "Wrap (Alt+Z)");
        SetHelp(PinButton, "Keep the panel open when you click elsewhere");
        SetHelp(MoreButton, "More");
        SetHelp(UpdateButton, "Update");
        foreach (Control control in new Control[] { SidebarButton, TocButton, WysiwygButton, SourceButton, WrapButton, PinButton, MoreButton })
        {
            control.Padding = new Thickness(7, 4, 7, 4);
            control.BorderThickness = new Thickness(0);
        }
        TocButton.Background = MoreButton.Background = new SolidColorBrush(Colors.Transparent);

        SidebarButton.Click += (_, _) =>
        {
            _model.Explorer.ToggleSidebar();
            // A toggle button flips itself on a click: the Explorer says whether it shows.
            RenderSidebar();
        };
        TocButton.Flyout = TableOfContents();
        WysiwygButton.Click += (_, _) => SwitchMode(EditorMode.Wysiwyg);
        SourceButton.Click += (_, _) => SwitchMode(EditorMode.Source);
        WrapButton.Click += (_, _) =>
        {
            _model.ToggleWrap();
            Render();
        };
        PinButton.Click += (_, _) => _model.TogglePanelPinned();
        MoreButton.Flyout = TabMenu(() => _model.Store.ActiveId, withSettings: true);
        UpdateButton.Click += (_, _) => UpdateRequested?.Invoke();
    }

    private void SwitchMode(EditorMode mode)
    {
        _model.SetMode(mode);
        // A toggle button flips itself on a click: the model says which one is on.
        Render();
    }

    private static void SetHelp(FrameworkElement element, string text)
    {
        ToolTipService.SetToolTip(element, text);
        AutomationProperties.SetName(element, text);
    }

    // ---- Render -------------------------------------------------------------------------------------------------

    private void Render()
    {
        RenderTabs();
        RenderSidebar();
        RenderToolbar();
        RenderEditorArea();
    }

    /// <summary>The sidebar and its divider while it shows, at the Explorer's width clamped to the body so the editor keeps
    /// its minimum (<see cref="EdgeSnap.SidebarWidth"/>; the Explorer's width is left alone); nothing (0 wide) while hidden.
    /// A show or a hide slides it (<see cref="StartSidebarSlide"/>); a divider drag or a resize follows at once.
    /// Under its switcher it shows the Explorer's view: the tree or the search.</summary>
    private void RenderSidebar()
    {
        ExplorerController explorer = _model.Explorer;
        if (explorer.Visible != _sidebarShown)
        {
            _sidebarShown = explorer.Visible;
            StartSidebarSlide();
        }
        Visibility visibility = _sidebarReveal > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool search = explorer.View == ExplorerController.SidebarView.Search;
        SidebarPane.Visibility = visibility;
        ExplorerPane.Visibility = search ? Visibility.Collapsed : Visibility.Visible;
        SearchPane.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
        ExplorerViewButton.IsChecked = !search;
        SearchViewButton.IsChecked = search;
        SidebarDivider.Visibility = visibility;
        SidebarGrip.Visibility = explorer.Visible ? Visibility.Visible : Visibility.Collapsed;
        double shown = ShownSidebar;
        double width = shown * _sidebarReveal;
        SidebarColumn.Width = new GridLength(width);
        // While it slides, the sidebar keeps its full width (nothing reflows): its left part lies past the panel's edge.
        SidebarPane.Margin = new Thickness(width - shown, 0, 0, 0);
        DividerColumn.Width = new GridLength(_sidebarReveal > 0 ? 1 : 0);
        SidebarButton.IsChecked = explorer.Visible;
    }

    /// <summary>A show slides the sidebar in from the panel's left edge while the editor gives up its width, a hide slides it
    /// back out: 250 ms, eased out, from where it is. At once while the panel is hidden (no frames come) or with the
    /// system's animations off.</summary>
    private void StartSidebarSlide()
    {
        if (!IsShown || !_uiSettings.AnimationsEnabled)
        {
            StopSidebarSlide();
            _sidebarReveal = _sidebarShown ? 1 : 0;
            return;
        }
        if (_sidebarSlide is null) CompositionTarget.Rendering += OnSidebarSlideFrame;
        _sidebarSlide = (_sidebarReveal, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    private void OnSidebarSlideFrame(object? sender, object e)
    {
        if (_sidebarSlide is not { } slide) return;
        double t = Math.Min(System.Diagnostics.Stopwatch.GetElapsedTime(slide.Start).TotalMilliseconds / SidebarSlideMs, 1);
        double target = _sidebarShown ? 1 : 0;
        // Ease out (cubic): fast at first, settling at the end.
        _sidebarReveal = t >= 1 ? target : slide.From + (target - slide.From) * (1 - Math.Pow(1 - t, 3));
        if (t >= 1) StopSidebarSlide();
        RenderSidebar();
    }

    private void StopSidebarSlide()
    {
        if (_sidebarSlide is null) return;
        _sidebarSlide = null;
        CompositionTarget.Rendering -= OnSidebarSlideFrame;
    }

    private void RenderToolbar()
    {
        Document? active = _model.Store.ActiveDocument;
        if (active?.Path is { } path)
        {
            PathText.Text = _displayPaths.TryGetValue(path, out string? shown) ? shown : PanelEditorModel.QuickDisplayPath(path);
            ToolTipService.SetToolTip(PathText, path);
            PathText.Visibility = Visibility.Visible;
            if (!_displayPaths.ContainsKey(path)) LookUpDisplayPath(path);
        }
        else
        {
            PathText.Text = "";
            ToolTipService.SetToolTip(PathText, null);
            PathText.Visibility = Visibility.Collapsed;
        }

        EditorMode? mode = _model.ActiveMode;
        Visibility markdown = mode is null ? Visibility.Collapsed : Visibility.Visible;
        TocButton.Visibility = markdown;
        ModeSwitch.Visibility = markdown;
        WysiwygButton.IsChecked = mode == EditorMode.Wysiwyg;
        SourceButton.IsChecked = mode == EditorMode.Source;
        WrapButton.IsChecked = _model.Wrap;
        WrapButton.IsEnabled = mode != EditorMode.Wysiwyg && !_model.IsSettingsActive;
        PinButton.IsChecked = _model.PanelPinned;
        PinIcon.Glyph = _model.PanelPinned ? "\uE840" : "\uE718";
        MoreButton.Visibility = active is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The path relative to its git repository, looked up off the UI thread once per path; a result for a tab
    /// that is no longer active is kept for later but not shown.</summary>
    private async void LookUpDisplayPath(string path)
    {
        if (!_pathLookups.Add(path)) return;
        string display = await PanelEditorModel.DisplayPathAsync(path);
        _displayPaths[path] = display;
        if (string.Equals(_model.Store.ActiveDocument?.Path, path, StringComparison.Ordinal)) PathText.Text = display;
    }

    /// <summary>
    /// The editor shows only once the active tab's content is ready (hidden by opacity, never collapsed, so the page
    /// keeps rendering); until then a placeholder of the same place covers it, a new one per wait, its spinner fading in
    /// after 150 ms, or the reason the tab has no editor.
    /// </summary>
    private void RenderEditorArea()
    {
        bool settings = _model.IsSettingsActive;
        bool ready = _model.IsContentReady && !settings;
        _model.Host.WebView.Opacity = ready ? 1 : 0;
        _model.Host.WebView.IsHitTestVisible = ready;
        SettingsHost.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        if (settings && !_settingsShown)
        {
            SettingsPage.Sync();
            // The hidden editor gives up the keyboard, so typing never edits the previous tab unseen.
            Tabs.Focus(FocusState.Programmatic);
        }
        _settingsShown = settings;

        bool waiting = !settings && _model.IsPanelShown && !_model.IsContentReady;
        if (!waiting)
        {
            Placeholder.Visibility = Visibility.Collapsed;
            Spinner.IsActive = false;
            _spinnerDelay.Stop();
            _placeholderGeneration = -1;
            return;
        }
        string? message = _model.UnavailableMessage;
        PlaceholderMessage.Text = message ?? "";
        PlaceholderMessage.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        Spinner.Visibility = message is null ? Visibility.Visible : Visibility.Collapsed;
        if (_placeholderGeneration == _model.WaitGeneration) return;

        _placeholderGeneration = _model.WaitGeneration;
        Placeholder.Visibility = Visibility.Visible;
        _spinnerDelay.Stop();
        Spinner.OpacityTransition = null;
        Spinner.Opacity = 0;
        Spinner.IsActive = message is null;
        if (message is null) _spinnerDelay.Start();
        StampWhenRendered(_model.Store.ActiveId);
    }

    /// <summary>The placeholder is drawn in the next frame: the click→placeholder timing ends there.</summary>
    private void StampWhenRendered(Guid? id)
    {
        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            CompositionTarget.Rendering -= handler;
            _model.PlaceholderDidAppear(id);
        };
        CompositionTarget.Rendering += handler;
    }

    // ---- Explorer -----------------------------------------------------------------------------------------------

    /// <summary>
    /// The sidebar draws the model's Explorer and its search, under the Explorer | Search switcher; their Open Folder… and
    /// files dropped on the tree from other apps come back here. The divider's grab area (over the hairline, a few DIPs to
    /// each side) sets the sidebar's width live, trading width with the editor, which keeps its minimum; the panel's frame
    /// is left alone, and the drag's end saves the width.
    /// </summary>
    private void SetUpExplorer()
    {
        ExplorerPane.Controller = _model.Explorer;
        ExplorerPane.OpenFolderRequested += _model.ChooseFolder;
        ExplorerPane.FilesDropped += paths => _model.Open(paths);
        SearchPane.Attach(_model.Explorer, _model.Search);
        SearchPane.OpenFolderRequested += _model.ChooseFolder;
        SetHelp(ExplorerViewButton, "Explorer (Ctrl+Shift+E)");
        SetHelp(SearchViewButton, "Search (Ctrl+Shift+F)");
        foreach (ToggleButton button in new[] { ExplorerViewButton, SearchViewButton })
        {
            button.Padding = new Thickness(7, 4, 7, 4);
            button.BorderThickness = new Thickness(0);
        }
        // A toggle button flips itself on a click: the Explorer says which view shows.
        ExplorerViewButton.Click += (_, _) =>
        {
            _model.Explorer.View = ExplorerController.SidebarView.Explorer;
            RenderSidebar();
        };
        SearchViewButton.Click += (_, _) =>
        {
            _model.Explorer.ShowSearch();
            RenderSidebar();
        };
        _model.Explorer.Changed += RenderSidebar;
        _model.SidebarChanged += RenderSidebar;
        // The first render shows the restored sidebar as it is: only a later show or hide slides.
        _sidebarShown = _model.Explorer.Visible;
        _sidebarReveal = _sidebarShown ? 1 : 0;

        SidebarGrip = new DividerGrip { Width = 7, Margin = new Thickness(-3, 0, -3, 0), Visibility = Visibility.Collapsed };
        Grid.SetColumn(SidebarGrip, 1);
        BodyArea.Children.Add(SidebarGrip);
        // The panel's frame never follows the sidebar: a resized panel clamps the sidebar again.
        BodyArea.SizeChanged += (_, _) => RenderSidebar();
        SidebarGrip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(SidebarGrip).Properties.IsLeftButtonPressed || !SidebarGrip.CapturePointer(e.Pointer)) return;
            _dividerDrag = (ShownSidebar, e.GetCurrentPoint(BodyArea).Position.X);
            e.Handled = true;
        };
        SidebarGrip.PointerMoved += (_, e) =>
        {
            if (_dividerDrag is not { } drag) return;
            double max = EdgeSnap.SidebarWidth(ExplorerController.MaxWidth, BodyArea.ActualWidth);
            _model.Explorer.SetWidth(Math.Min(drag.Width + e.GetCurrentPoint(BodyArea).Position.X - drag.X, max));
            RenderSidebar();
            e.Handled = true;
        };
        SidebarGrip.PointerReleased += (_, e) =>
        {
            SidebarGrip.ReleasePointerCapture(e.Pointer);
            EndDividerDrag();
        };
        SidebarGrip.PointerCaptureLost += (_, _) => EndDividerDrag();
    }

    /// <summary>The divider's grab area (made by the code: its resize pointer needs a subclass).</summary>
    private DividerGrip SidebarGrip { get; set; } = null!;

    /// <summary>The sidebar's laid-out width while it shows: the Explorer's width, clamped to the body.</summary>
    private double ShownSidebar => EdgeSnap.SidebarWidth(_model.Explorer.Width, BodyArea.ActualWidth);

    private void EndDividerDrag()
    {
        if (_dividerDrag is null) return;
        _dividerDrag = null;
        _model.Explorer.EndResize();
        AppLog.Info($"sidebar resized width={_model.Explorer.Width}");
    }

    // ---- Tabs ---------------------------------------------------------------------------------------------------

    private void SetUpTabs()
    {
        Tabs.AddTabButtonClick += (_, _) => _model.NewTab();
        Tabs.SelectionChanged += (_, _) =>
        {
            // The click itself switches the tab (and shows the placeholder in this frame).
            if (_syncing || _tabMoving) return;
            if (Tabs.SelectedItem is TabViewItem { Tag: Guid id }) _model.Select(id);
        };
        Tabs.TabItemsChanged += OnTabItemsChanged;
    }

    /// <summary>A tab dragged to a new place in the row: removed, then inserted. The store keeps it inside its group
    /// (pinned tabs first), and the row follows the store.</summary>
    private void OnTabItemsChanged(TabView sender, IVectorChangedEventArgs args)
    {
        if (_syncing) return;
        switch (args.CollectionChange)
        {
            case CollectionChange.ItemRemoved:
                _tabMoving = true;
                DispatcherQueue.TryEnqueue(() => _tabMoving = false);
                break;
            case CollectionChange.ItemInserted:
                int index = (int)args.Index;
                if (index < Tabs.TabItems.Count && Tabs.TabItems[index] is TabViewItem { Tag: Guid id })
                    DispatcherQueue.TryEnqueue(() => _model.MoveTab(id, index));
                break;
        }
    }

    /// <summary>The tab view follows the store: tabs in its order, headers updated in place, the active one selected.</summary>
    private void RenderTabs()
    {
        IReadOnlyList<Document> tabs = _model.Store.Tabs;
        _syncing = true;
        try
        {
            HashSet<Guid> open = [.. tabs.Select(tab => tab.Id)];
            foreach (Guid gone in _tabEntries.Keys.Where(id => !open.Contains(id)).ToList())
            {
                Tabs.TabItems.Remove(_tabEntries[gone].Item);
                _tabEntries.Remove(gone);
            }
            for (int i = 0; i < tabs.Count; i++)
            {
                Document document = tabs[i];
                if (!_tabEntries.TryGetValue(document.Id, out TabEntry? entry))
                {
                    entry = NewTabEntry(document.Id);
                    _tabEntries[document.Id] = entry;
                }
                int at = Tabs.TabItems.IndexOf(entry.Item);
                if (at != i)
                {
                    if (at >= 0) Tabs.TabItems.RemoveAt(at);
                    Tabs.TabItems.Insert(i, entry.Item);
                }
                UpdateHeader(entry, document);
            }
            if (_model.Store.ActiveId is { } active && _tabEntries.TryGetValue(active, out TabEntry? current)
                && !ReferenceEquals(Tabs.SelectedItem, current.Item))
                Tabs.SelectedItem = current.Item;
        }
        finally
        {
            _syncing = false;
        }
    }

    private TabEntry NewTabEntry(Guid id)
    {
        // Not closable by the tab view: FlyPad draws its own close button (the unsaved dot takes its place) and closes
        // on a middle click itself, so a pinned tab refuses every close.
        var item = new TabViewItem { IsClosable = false, Tag = id };
        var entry = new TabEntry(item);
        item.ContextFlyout = TabMenu(() => id, withSettings: false);
        // Added to the tap's select (never exclusive): a preview tab becomes a normal one.
        item.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, _) => _model.MakePermanent(id)), true);
        item.PointerEntered += (_, _) => SetHovered(entry, id, true);
        item.PointerExited += (_, _) => SetHovered(entry, id, false);
        item.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(item).Properties.IsMiddleButtonPressed) _middlePress = id;
        }), true);
        item.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(item).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonReleased) return;
            bool same = _middlePress == id;
            _middlePress = null;
            // Press and release on the same tab, as in browsers.
            if (same) _model.Close(id);
        }), true);
        return entry;
    }

    private void SetHovered(TabEntry entry, Guid id, bool hovered)
    {
        entry.Hovered = hovered;
        if (_model.Store.Find(id) is { } document) UpdateHeader(entry, document);
    }

    /// <summary>The tab's header for its state; rebuilt only when the state changed, and kept while it is being renamed
    /// (the field keeps its text and the keyboard).</summary>
    private void UpdateHeader(TabEntry entry, Document document)
    {
        Guid id = document.Id;
        bool missing = document.State is DocumentState.Missing or DocumentState.Unavailable { Reason: UnavailableReason.Missing };
        bool unsaved = _model.Store.Unsaved.Contains(id);
        bool renaming = _model.RenamingId == id;
        var state = new HeaderState(document.Title, id == _model.Store.ActiveId, unsaved, missing, document.Pinned, renaming,
            entry.Hovered, document.Kind == DocumentKind.Scratch ? document.CustomTitle ?? document.Title : document.Title,
            document.Preview);
        if (state == entry.Shown) return;
        bool keepField = renaming && entry.Shown?.Renaming == true;
        entry.Shown = state;
        // "Missing" and "Unsaved changes" have no label (a struck-through name, a dot): screen readers get them here.
        AutomationProperties.SetName(entry.Item,
            missing ? $"{state.Title}, Missing" : unsaved ? $"{state.Title}, Unsaved changes" : state.Title);
        if (keepField) return;
        entry.Item.Header = Header(id, state);
    }

    private FrameworkElement Header(Guid id, HeaderState state)
    {
        var header = new Grid { ColumnSpacing = 4 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(state.Renaming
            ? RenameField(id, state.RenameText)
            : new TextBlock
            {
                Text = state.Title,
                MaxWidth = 160,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextDecorations = state.Missing ? TextDecorations.Strikethrough : TextDecorations.None,
                // A preview tab (an Explorer single click) is italic until it becomes permanent.
                FontStyle = state.Preview ? FontStyle.Italic : FontStyle.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            });
        FrameworkElement mark = Mark(id, state);
        Grid.SetColumn(mark, 1);
        header.Children.Add(mark);
        return header;
    }

    /// <summary>A pinned tab's pin (or its unsaved dot); else the close button, which shows the dot in its place until
    /// the pointer is over the tab.</summary>
    private FrameworkElement Mark(Guid id, HeaderState state)
    {
        if (state.Pinned && state.Unsaved && !state.Missing)
        {
            FrameworkElement dot = Dot();
            ToolTipService.SetToolTip(dot, "Unsaved changes");
            return dot;
        }
        if (state.Pinned)
        {
            var pin = new FontIcon { Glyph = "\uE840", FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
            SetHelp(pin, "Pinned Tab");
            return pin;
        }
        bool showDot = state.Unsaved && !state.Missing && !state.Hovered;
        var close = new Button
        {
            Width = 20,
            Height = 20,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Content = showDot ? Dot() : new FontIcon { Glyph = "\uE711", FontSize = 10 },
            Opacity = state.Hovered || state.Active || showDot ? 1 : 0,
        };
        ToolTipService.SetToolTip(close, showDot ? "Unsaved changes" : "Close Tab (Ctrl+W)");
        AutomationProperties.SetName(close, $"Close {state.Title}");
        close.Click += (_, _) => _model.Close(id);
        return close;
    }

    private static FrameworkElement Dot() => new Microsoft.UI.Xaml.Shapes.Ellipse
    {
        Width = 8,
        Height = 8,
        Margin = new Thickness(4),
        VerticalAlignment = VerticalAlignment.Center,
        Fill = new SolidColorBrush(UnsavedColor),
    };

    /// <summary>Rename…: the title's text field, focused with its text selected once it is up (after the menu that
    /// started it closed). Enter commits; Esc or the field losing the keyboard cancels.</summary>
    private TextBox RenameField(Guid id, string text)
    {
        var field = new TextBox { Text = text, Width = 160, MinHeight = 0, Padding = new Thickness(6, 2, 6, 2) };
        AutomationProperties.SetName(field, "Name");
        bool focused = false;
        field.Loaded += (_, _) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            field.Focus(FocusState.Programmatic);
            field.SelectAll();
        });
        field.GotFocus += (_, _) => focused = true;
        field.LostFocus += (_, _) =>
        {
            if (focused && _model.RenamingId == id) _model.CancelRename();
        };
        field.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                _model.CommitRename(id, field.Text);
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                _model.CancelRename();
            }
        };
        return field;
    }

    // ---- Menus --------------------------------------------------------------------------------------------------

    /// <summary>A tab's actions, built when the menu opens: its right-click menu, and the toolbar's More menu for the
    /// active tab (with Settings). Items that do not apply are left out.</summary>
    private MenuFlyout TabMenu(Func<Guid?> target, bool withSettings)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            if (target() is { } id && _model.Store.Find(id) is { } document) AddTabItems(menu.Items, document);
            if (withSettings)
            {
                if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(Item("Settings", _model.OpenSettings));
            }
        };
        return menu;
    }

    private void AddTabItems(IList<MenuFlyoutItemBase> items, Document document)
    {
        Guid id = document.Id;
        bool isFile = document.Kind == DocumentKind.File;
        bool fileOk = document is { Kind: DocumentKind.File, State: DocumentState.Ok };
        bool isScratch = document.Kind == DocumentKind.Scratch;
        bool hasEditor = TabStore.EditorKind(document) is not null;
        if (isScratch || fileOk)
        {
            // After the menu closed, so the field keeps the keyboard.
            items.Add(Item("Rename…", () => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _model.BeginRename(id))));
            items.Add(new MenuFlyoutSeparator());
        }
        if (isScratch) items.Add(Item("Save…", () => _model.SaveAs(id)));
        if (hasEditor)
        {
            items.Add(Item("Save As…", () => _model.SaveAs(id)));
            items.Add(new MenuFlyoutSeparator());
        }
        items.Add(Item(document.Pinned ? "Unpin Tab" : "Pin Tab", () => _model.SetPinned(id, !document.Pinned)));
        if (isFile)
        {
            items.Add(new MenuFlyoutSeparator());
            items.Add(Item("Copy Path", () => _model.CopyPath(id)));
            items.Add(Item("Copy Relative Path", () => _model.CopyRelativePath(id)));
            if (fileOk) items.Add(Item("Show in Explorer", () => _model.ShowInExplorer(id)));
        }
        items.Add(new MenuFlyoutSeparator());
        MenuFlyoutItem close = Item("Close", () => _model.Close(id));
        close.IsEnabled = !document.Pinned;
        items.Add(close);
        MenuFlyoutItem closeOthers = Item("Close Others", () => _model.CloseOthers(id));
        closeOthers.IsEnabled = _model.CanCloseOthers(id);
        items.Add(closeOthers);
    }

    private static MenuFlyoutItem Item(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>The table of contents: the active Markdown tab's headings (read from its editor when it opens), indented
    /// by level; a click puts the caret at that heading and scrolls to it.</summary>
    private Flyout TableOfContents()
    {
        var rows = new StackPanel { MinWidth = 220, MaxWidth = 320 };
        var flyout = new Flyout { Content = new ScrollViewer { Content = rows, MaxHeight = 360 } };
        int generation = 0;
        flyout.Opening += async (_, _) =>
        {
            int mine = ++generation;
            rows.Children.Clear();
            rows.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16, Margin = new Thickness(12) });
            List<EditorHeading> headings = await _model.HeadingsAsync();
            if (mine != generation) return;
            rows.Children.Clear();
            if (headings.Count == 0)
            {
                rows.Children.Add(new TextBlock
                {
                    Text = "No headings",
                    Margin = new Thickness(12),
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                });
                return;
            }
            int top = headings.Min(heading => heading.Level);
            for (int i = 0; i < headings.Count; i++)
            {
                int index = i;
                EditorHeading heading = headings[i];
                var row = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(8 + (heading.Level - top) * 12, 4, 8, 4),
                    Content = new TextBlock
                    {
                        // Plain text: the page's heading text is untrusted.
                        Text = heading.Text.Length == 0 ? "Untitled heading" : heading.Text,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        FontWeight = heading.Level == 1 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    },
                };
                row.Click += (_, _) =>
                {
                    flyout.Hide();
                    _model.JumpToHeading(index);
                };
                rows.Children.Add(row);
            }
        };
        return flyout;
    }

    // ---- Dialogs ------------------------------------------------------------------------------------------------

    /// <summary>"Save changes?" for one tab, after any dialog already up or waiting.</summary>
    private Task<CloseAnswer> AskSaveChangesAsync(Document document)
    {
        Task<CloseAnswer> next = AskAfterAsync(_dialogs, document);
        _dialogs = next;
        return next;
    }

    private async Task<CloseAnswer> AskAfterAsync(Task previous, Document document)
    {
        try
        {
            await previous;
        }
        catch (Exception)
        {
            // The earlier dialog's failure is its own.
        }
        if (_closing || Root.XamlRoot is null) return CloseAnswer.Cancel;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
            Title = $"Do you want to save the changes you made to \"{document.Title}\"?",
            Content = "Your changes will be lost if you don't save them.",
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Don't Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            dialog.Style = dialogStyle;
        _closeDialogOpen = true;
        try
        {
            return await dialog.ShowAsync() switch
            {
                ContentDialogResult.Primary => CloseAnswer.Save,
                ContentDialogResult.Secondary => CloseAnswer.DontSave,
                _ => CloseAnswer.Cancel,
            };
        }
        catch (Exception error)
        {
            // The window closed under it: the tab stays.
            AppLog.Info($"close dialog failed: {error.GetType().Name}");
            return CloseAnswer.Cancel;
        }
        finally
        {
            _closeDialogOpen = false;
            KeepOnTop();
        }
    }

    /// <summary>The Explorer's "Delete?" for an entry, after any dialog already up or waiting: true to move it to the
    /// Recycle Bin.</summary>
    private Task<bool> ConfirmDeleteAsync(string path, bool isDirectory)
    {
        Task<bool> next = ConfirmDeleteAfterAsync(_dialogs, path, isDirectory);
        _dialogs = next;
        return next;
    }

    private async Task<bool> ConfirmDeleteAfterAsync(Task previous, string path, bool isDirectory)
    {
        try
        {
            await previous;
        }
        catch (Exception)
        {
            // The earlier dialog's failure is its own.
        }
        if (_closing || Root.XamlRoot is null) return false;
        string name = Path.GetFileName(path);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
            Title = isDirectory
                ? $"Are you sure you want to delete \"{name}\" and its contents?"
                : $"Are you sure you want to delete \"{name}\"?",
            Content = "You can restore it from the Recycle Bin.",
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            dialog.Style = dialogStyle;
        _deleteDialogOpen = true;
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception error)
        {
            // The window closed under it: nothing is deleted.
            AppLog.Info($"delete dialog failed: {error.GetType().Name}");
            return false;
        }
        finally
        {
            _deleteDialogOpen = false;
            KeepOnTop();
        }
    }

    /// <summary>Open Folder…: the folder dialog; the folder's path, or null when cancelled.</summary>
    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        // The folder picker wants at least one file type, though it lists only folders.
        picker.FileTypeFilter.Add("*");
        try
        {
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            StorageFolder? folder = await picker.PickSingleFolderAsync();
            return string.IsNullOrEmpty(folder?.Path) ? null : folder.Path;
        }
        catch (Exception error)
        {
            AppLog.Info($"open folder dialog failed: {error.GetType().Name}");
            return null;
        }
        finally
        {
            KeepOnTop();
        }
    }

    /// <summary>The save dialog, named after the tab: Markdown tabs save as .md (or .markdown), other files keep their
    /// extension. A real file's Save As opens in its folder.</summary>
    private async Task<string?> PickSavePathAsync(Document document, EditorTabKind kind)
    {
        string suggested = SuggestedFilename(document);
        string extension = Path.GetExtension(suggested);
        var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(suggested) };
        if (kind == EditorTabKind.Markdown)
        {
            picker.FileTypeChoices.Add("Markdown",
                string.Equals(extension, ".markdown", StringComparison.OrdinalIgnoreCase) ? [".markdown", ".md"] : [".md", ".markdown"]);
        }
        else
        {
            picker.FileTypeChoices.Add(extension.Length > 1 ? $"{extension[1..].ToUpperInvariant()} file" : "Text",
                [extension.Length > 1 ? extension : ".txt"]);
        }
        try
        {
            if (document is { Path: { } path, State: DocumentState.Ok })
                picker.SuggestedSaveFile = await StorageFile.GetFileFromPathAsync(path);
        }
        catch (Exception)
        {
            // Gone meanwhile: the dialog opens where it last was.
        }
        try
        {
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            StorageFile? file = await picker.PickSaveFileAsync();
            return string.IsNullOrEmpty(file?.Path) ? null : file.Path;
        }
        catch (Exception error)
        {
            AppLog.Info($"save dialog failed: {error.GetType().Name}");
            return null;
        }
        finally
        {
            KeepOnTop();
        }
    }

    /// <summary>A real file's name, else the tab's title without characters a file name cannot hold, plus ".md".</summary>
    private static string SuggestedFilename(Document document)
    {
        if (document.Path is { } path) return Path.GetFileName(path);
        char[] invalid = Path.GetInvalidFileNameChars();
        string title = new string([.. document.Title.Select(c => invalid.Contains(c) ? '-' : c)]).Trim();
        return (title.Length == 0 ? "Untitled" : title) + ".md";
    }

    // ---- Keys ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The tab shortcuts (and Ctrl+Shift+E, Ctrl+Shift+F, Ctrl+Shift+O) while the window (the tree and the search included,
    /// not the editor) has the keyboard; the page forwards them while it has it (bridge-shim.js). Esc, in order: ends a
    /// rename (a tab's, or the Explorer's name field), else clears the Explorer's filter while the tree has the keyboard,
    /// else hides the panel. While a tab is renamed the tab shortcuts are swallowed; every other key goes to the field.
    /// Auto-repeats of Ctrl+T, Ctrl+W, Ctrl+S, Ctrl+Shift+E, Ctrl+Shift+F and Ctrl+Shift+O are swallowed, as the shim drops them.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The hotkey recorder takes every key (Esc cancels it, not the panel).
        if (ShortcutRecorder.IsRecordingActive) return;
        bool ctrl = IsDown(VirtualKey.Control);
        bool shift = IsDown(VirtualKey.Shift);
        bool alt = e.KeyStatus.IsMenuKeyDown;
        string? key = KeyName(e.Key);
        if (_model.RenamingId is not null)
        {
            if (e.Key == VirtualKey.Escape)
            {
                _model.CancelRename();
                e.Handled = true;
            }
            else if (key is not null && PanelEditorModel.IsTabShortcut(key, ctrl, shift, alt))
            {
                e.Handled = true;
            }
            return;
        }
        if (e.Key == VirtualKey.Escape && !ctrl && !shift && !alt)
        {
            // Seen here before the tree: the Explorer takes it first when its name field is open, its tree is filtered, or it has
            // the keyboard, while the sidebar shows the tree (a filter left on the hidden tree does not hold Esc in the search).
            bool treeShown = _model.Explorer.View == ExplorerController.SidebarView.Explorer;
            bool explorerFirst = _model.Explorer.NameField is not null
                || (treeShown && (ExplorerPane.HasFilter || ExplorerPane.HasKeyboardFocus));
            if (!explorerFirst || !ExplorerPane.HandleEscape()) RequestHide();
            e.Handled = true;
            return;
        }
        if (e.KeyStatus.WasKeyDown && ctrl && key is "t" or "w" or "s" or "e" or "o" or "f")
        {
            e.Handled = true;
            return;
        }
        if (key is not null && _model.HandleShortcut(key, ctrl, shift, alt)) e.Handled = true;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>The shortcut name of a key (as the page sends it), or null.</summary>
    private static string? KeyName(VirtualKey key) => key switch
    {
        VirtualKey.Tab => "tab",
        VirtualKey.T => "t",
        VirtualKey.W => "w",
        VirtualKey.S => "s",
        VirtualKey.Z => "z",
        VirtualKey.E => "e",
        VirtualKey.O => "o",
        VirtualKey.F => "f",
        >= VirtualKey.Number1 and <= VirtualKey.Number9 => ((char)('1' + (key - VirtualKey.Number1))).ToString(),
        _ => null,
    };

    // ---- Dropped files ------------------------------------------------------------------------------------------

    /// <summary>Drags over the tab list are left to <see cref="TabView.TabStripDragOver"/>.</summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!IsOverTabList(e.OriginalSource)) AcceptFiles(e);
    }

    private static bool IsOverTabList(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is TabViewListView) return true;
        }
        return false;
    }

    /// <summary>Files dragged over the panel are taken as a copy; over the tab row a line shows where their tabs open.</summary>
    private bool AcceptFiles(DragEventArgs e)
    {
        // Anything else (a tab being reordered, text into the editor) is left alone.
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return false;
        e.AcceptedOperation = DataPackageOperation.Copy;
        UpdateDropLine(e.GetPosition(DropLayer));
        return true;
    }

    private void UpdateDropLine(Point point)
    {
        if (DropIndexAt(point) is not { } index)
        {
            HideDropLine();
            return;
        }
        // Halfway into the gap before the tab at `index`, or just past the last tab.
        (double X, double Width) last = TabFrame(_model.Store.Tabs[^1]);
        double lineX = index < _model.Store.Tabs.Count ? TabFrame(_model.Store.Tabs[index]).X - 1 : last.X + last.Width + 1;
        Canvas.SetLeft(DropLine, Math.Max(lineX - 1, 0));
        Canvas.SetTop(DropLine, Math.Max((DropLayer.ActualHeight - DropLine.Height) / 2, 0));
        DropLine.Visibility = Visibility.Visible;
        _dropIndex = index;
    }

    /// <summary>Where tabs dropped at <paramref name="point"/> (in <see cref="DropLayer"/>) open, or null off the tab row.</summary>
    private int? DropIndexAt(Point point)
    {
        if (point.Y < 0 || point.Y > DropLayer.ActualHeight || _model.Store.Tabs.Count == 0) return null;
        IReadOnlyList<Document> tabs = _model.Store.Tabs;
        var middles = new double[tabs.Count];
        for (int i = 0; i < tabs.Count; i++)
        {
            if (!_tabEntries.ContainsKey(tabs[i].Id)) return null;
            (double x, double width) = TabFrame(tabs[i]);
            middles[i] = x + width / 2;
        }
        return TabOrder.InsertionIndex(point.X, middles, tabs);
    }

    private (double X, double Width) TabFrame(Document tab)
    {
        TabViewItem item = _tabEntries[tab.Id].Item;
        Point origin = item.TransformToVisual(DropLayer).TransformPoint(new Point(0, 0));
        return (origin.X, item.ActualWidth);
    }

    private void HideDropLine()
    {
        DropLine.Visibility = Visibility.Collapsed;
        _dropIndex = null;
    }

    /// <summary>A drop the Explorer took (a tree row moved, files opened through <see cref="ExplorerView.FilesDropped"/>)
    /// is left to it, or its files would open twice.</summary>
    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Handled && IsInside(e.OriginalSource, ExplorerPane))
        {
            HideDropLine();
            return;
        }
        if (!IsOverTabList(e.OriginalSource)) OpenDropped(e, _dropIndex);
    }

    private static bool IsInside(object source, DependencyObject ancestor)
    {
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ancestor)) return true;
        }
        return false;
    }

    /// <summary>Dropped files open as tabs: where the line was on the tab row, else at the end. A dropped folder opens in the Explorer.</summary>
    private async void OpenDropped(DragEventArgs e, int? index)
    {
        HideDropLine();
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.Handled = true;
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            List<string> paths = [.. items.Where(item => item is StorageFile or StorageFolder).Select(item => item.Path)
                .Where(path => !string.IsNullOrEmpty(path))];
            if (paths.Count == 0) return;
            AppLog.Info($"files dropped count={paths.Count} index={index ?? -1}");
            _model.Open(paths, index);
        }
        catch (Exception error)
        {
            AppLog.Info($"drop failed: {error.GetType().Name}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    // ---- Types --------------------------------------------------------------------------------------------------

    private sealed class TabEntry(TabViewItem item)
    {
        public TabViewItem Item { get; } = item;

        public HeaderState? Shown { get; set; }

        public bool Hovered { get; set; }
    }

    private sealed record HeaderState(
        string Title, bool Active, bool Unsaved, bool Missing, bool Pinned, bool Renaming, bool Hovered, string RenameText,
        bool Preview);
}

/// <summary>The sidebar divider's grab area: transparent, with the left-right resize pointer (a protected property, hence
/// the subclass).</summary>
internal sealed partial class DividerGrip : Grid
{
    public DividerGrip()
    {
        Background = new SolidColorBrush(Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }
}
