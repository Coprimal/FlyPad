// The panel's content: the tab row, then the sidebar (the Explorer | Search switcher over the Explorer or the Search view) |
// divider | (the toolbar and the content card). The card is an overlay over the WebView (which stays
// in place, so it keeps its frames and the page's `ready` still arrives): a native placeholder (its spinner fades in only
// after 150 ms), the Settings page slot and the unavailable/missing message. A click switches the selection and shows the
// placeholder in the same frame; the content shows once loaded. Mac: PanelRootView in App/Panel/PanelRootView.swift.
using FlyPad.Core;
using FlyPad.Core.Explorer;
using FlyPad.Linux.Documents;
using FlyPad.Linux.Editor;
using FlyPad.Linux.Float;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

internal sealed class PanelRoot
{
    private static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(150);
    /// <summary>The sidebar divider's grab area, in px; part of the sidebar's width (the Explorer's width covers both).</summary>
    private const int DividerWidth = 5;

    private readonly PanelWindow _panel;
    private readonly PanelController _controller;
    private readonly DocumentsController _docs;
    private readonly Gtk.Overlay _content = Gtk.Overlay.New();
    private readonly Gtk.Box _body = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
    /// <summary>The sidebar: the switcher over the Explorer or the Search view.</summary>
    private readonly Gtk.Box _sidebar = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Gtk.Stack _sidebarViews = Gtk.Stack.New();
    private readonly Gtk.Button _explorerButton = Gtk.Button.NewFromIconName("folder-symbolic");
    private readonly Gtk.Button _searchButton = Gtk.Button.NewFromIconName("system-search-symbolic");
    private readonly Gtk.Box _divider = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    /// <summary>The sidebar and its divider: they slide in from the panel's left edge while the editor gives up its width
    /// (and back out). Only a show or a hide animates; GTK skips it while unmapped or with gtk-enable-animations off.</summary>
    private readonly Gtk.Revealer _sidebarRevealer = Gtk.Revealer.New();
    /// <summary>The sidebar divider is being dragged: the sidebar's width when it started.</summary>
    private double? _dividerDragWidth;
    private readonly Gtk.Box _placeholder = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Gtk.Spinner _spinner = Gtk.Spinner.New();
    private readonly Gtk.Box _messageCard = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Gtk.Label _message = Gtk.Label.New("");
    private IDisposable? _spinnerTimer;
    private int _generation = -1;
    private bool _placeholderShown;
    private bool _settingsShown;
    private Gdk.FrameClock? _paintClock;
    private GObject.SignalHandler<Gdk.FrameClock>? _paintHandler;
    private int? _paintGeneration;

    public PanelRoot(PanelWindow panel, PanelController controller, DocumentsController docs, SettingsService settings, EditorHost host,
        Action openSettings, Action quit)
    {
        _panel = panel;
        _controller = controller;
        _docs = docs;
        Func<IDisposable> beginBusy = controller.BeginBusy;

        docs.IsWindowActive = () => panel.IsActive;
        docs.AskSaveChanges = document => CloseConfirm.AskAsync(panel.Window, document, beginBusy);
        docs.PickSavePath = (document, kind) => SaveDialog.PickAsync(panel.Window, document, kind, beginBusy);
        docs.ConfirmDelete = (path, isDirectory) => ConfirmDeleteAsync(panel.Window, path, isDirectory, beginBusy);
        docs.PickFolder = () => PickFolderAsync(panel.Window, beginBusy);

        var menu = new TabMenu(docs, beginBusy);
        Tabs = new TabBar(panel.TabRow, docs, controller, settings, menu);
        Toolbar = new Toolbar(docs, menu, beginBusy, openSettings, quit);
        Explorer = new ExplorerView(docs.Explorer, beginBusy);
        Explorer.OpenFolderRequested += docs.ChooseFolder;
        // Esc goes to the Explorer first while its rename or filter is open: its own handlers when it has the keyboard, else
        // the panel's Esc asks it before hiding.
        controller.ExplorerHasEscape = () => Explorer.TakesEscape && Explorer.HasKeyboardFocus;
        controller.ExplorerEscape = () => Explorer.TakesEscape && Explorer.HandleEscape();
        // Passed-through Esc that no inner widget of the Explorer took (its header button had the keyboard): it still acts.
        var explorerKeys = Gtk.EventControllerKey.New();
        explorerKeys.OnKeyPressed += (_, args) =>
        {
            if (args.Keyval != 0xff1b) return false; // GDK_KEY_Escape
            var handled = false;
            Busy.Safe("explorer escape", () => handled = Explorer.TakesEscape && Explorer.HandleEscape());
            return handled;
        };
        Explorer.Widget.AddController(explorerKeys);
        Search = new SearchView(docs.Explorer, docs.Search, panel.Window);
        Search.OpenFolderRequested += docs.ChooseFolder;
        _ = new Shortcuts(panel, docs, controller);
        AttachDrops();

        _placeholder.AddCssClass("fp-surface");
        _spinner.AddCssClass("fp-spinner");
        _spinner.SetHalign(Gtk.Align.Center);
        _spinner.SetValign(Gtk.Align.Center);
        _spinner.SetHexpand(true);
        _spinner.SetVexpand(true);
        _placeholder.Append(_spinner);
        _messageCard.AddCssClass("fp-surface");
        _message.AddCssClass("dim-label");
        _message.SetHalign(Gtk.Align.Center);
        _message.SetValign(Gtk.Align.Center);
        _message.SetHexpand(true);
        _message.SetVexpand(true);
        _message.SetWrap(true);
        _messageCard.Append(_message);
        _messageCard.SetVisible(false);
        // The Settings page (Settings/SettingsPage.cs) is built into this slot by the App.
        SettingsSlot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        SettingsSlot.AddCssClass("fp-surface");
        SettingsSlot.SetFocusable(true);
        SettingsSlot.SetVisible(false);

        _content.SetHexpand(true);
        _content.SetVexpand(true);
        _content.AddOverlay(_placeholder);
        _content.AddOverlay(_messageCard);
        _content.AddOverlay(SettingsSlot);

        var main = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        main.SetHexpand(true);
        // The toolbar in a 0-minimum, bar-less scroller: too narrow for its buttons (the Update button shown), it is cut on
        // the right instead of making GTK grow the window.
        var toolbarScroller = Gtk.ScrolledWindow.New();
        toolbarScroller.SetPolicy(Gtk.PolicyType.External, Gtk.PolicyType.Never);
        toolbarScroller.SetPropagateNaturalWidth(true);
        toolbarScroller.SetChild(Toolbar.Widget);
        main.Append(toolbarScroller);
        var rule = Gtk.Separator.New(Gtk.Orientation.Horizontal);
        main.Append(rule);
        main.Append(_content);
        _body.SetVexpand(true);
        var sidebarAndDivider = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        sidebarAndDivider.Append(BuildSidebar());
        sidebarAndDivider.Append(_divider);
        _sidebarRevealer.SetTransitionType(Gtk.RevealerTransitionType.SlideRight);
        _sidebarRevealer.SetTransitionDuration(250);
        _sidebarRevealer.SetChild(sidebarAndDivider);
        _body.Append(_sidebarRevealer);
        _body.Append(main);
        AttachDivider();
        panel.SetBody(_body);

        host.ViewCreated += view => _content.SetChild(view);
        host.ViewReleasing += _ =>
        {
            // A hidden window keeps the focused view in its focus chain: clear it, or the view (and the WebKit processes)
            // outlive the release.
            panel.Window.SetFocus(null);
            _content.SetChild(null);
        };
        docs.Changed += Update;
        docs.Explorer.Changed += () => Busy.Safe("sidebar render", RenderSidebar);
        // Shown or hidden (toggle, Open Folder, Close Folder): the sidebar takes its width from the editor, the panel's frame
        // stays. A new panel width clamps the sidebar again, before the window takes it.
        docs.SidebarChanged += () => Busy.Safe("sidebar changed", RenderSidebar);
        panel.WidthChanging += () => Busy.Safe("sidebar clamp", RenderSidebar);
        Update();
        RenderSidebar();
    }

    public TabBar Tabs { get; }

    public Toolbar Toolbar { get; }

    /// <summary>The Explorer sidebar's tree view, left of the toolbar and the editor.</summary>
    public ExplorerView Explorer { get; }

    /// <summary>The sidebar's Search view (in place of the tree while the switcher is on Search).</summary>
    public SearchView Search { get; }

    /// <summary>The panel window (the debug hooks log its frame).</summary>
    public PanelWindow Panel => _panel;

    /// <summary>The sidebar's laid-out width in px (its divider left out); 0 while hidden.</summary>
    public int SidebarAllocatedWidth => _sidebarRevealer.GetRevealChild() ? _sidebar.GetWidth() : 0;

    /// <summary>The Explorer | Search switcher over a stack of the two views. Its width is set by <see cref="RenderSidebar"/>
    /// only: the stack counts only the shown view's width, and nothing inside expands it.</summary>
    private Gtk.Box BuildSidebar()
    {
        _sidebar.AddCssClass("fp-sidebar");
        _sidebar.SetHexpand(false);
        var switcher = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
        switcher.AddCssClass("fp-switcher");
        SwitcherButton(_explorerButton, "Explorer (Ctrl+Shift+E)",
            () => _docs.Explorer.View = ExplorerController.SidebarView.Explorer);
        SwitcherButton(_searchButton, "Search (Ctrl+Shift+F)", _docs.Explorer.ShowSearch);
        switcher.Append(_explorerButton);
        switcher.Append(_searchButton);
        _sidebar.Append(switcher);
        _sidebar.Append(Gtk.Separator.New(Gtk.Orientation.Horizontal));
        _sidebarViews.AddNamed(Explorer.Widget, "explorer");
        _sidebarViews.AddNamed(Search.Widget, "search");
        _sidebarViews.SetHhomogeneous(false);
        _sidebarViews.SetVexpand(true);
        _sidebar.Append(_sidebarViews);
        return _sidebar;
    }

    private void SwitcherButton(Gtk.Button button, string tooltip, Action action)
    {
        button.SetTooltipText(tooltip);
        button.SetFocusOnClick(false);
        button.AddCssClass("flat");
        button.AddCssClass("fp-tool");
        // The view switches in the click's frame (the Explorer's change comes later, through post).
        button.OnClicked += (_, _) => Busy.Safe("sidebar switcher", () =>
        {
            action();
            RenderSidebar();
        });
    }

    /// <summary>The sidebar and its divider while it shows, at the Explorer's width clamped to the panel's so the editor keeps
    /// its minimum (the Explorer's width is left alone); neither while hidden (they slide in or out). The panel window's
    /// width, not the body's allocation, so the request never feeds back into the window's size. Under the switcher: the
    /// tree or the search.</summary>
    private void RenderSidebar()
    {
        var explorer = _docs.Explorer;
        var search = explorer.View == ExplorerController.SidebarView.Search;
        _sidebarRevealer.SetRevealChild(explorer.Visible);
        _sidebar.SetSizeRequest(Math.Max(0, (int)Math.Round(ShownWidth()) - DividerWidth), -1);
        _sidebarViews.SetVisibleChildName(search ? "search" : "explorer");
        Mark(_explorerButton, !search);
        Mark(_searchButton, search);
        Tabs.UpdateSidebar();
    }

    private static void Mark(Gtk.Widget widget, bool on)
    {
        if (on) widget.AddCssClass("fp-on");
        else widget.RemoveCssClass("fp-on");
    }

    /// <summary>The sidebar's laid-out width (its divider included) while it shows.</summary>
    private double ShownWidth() => EdgeSnap.SidebarWidth(_docs.Explorer.Width, _panel.Width);

    /// <summary>
    /// The divider's grab area (the hairline and a few px each side) sets the sidebar's width live, trading width with the
    /// editor (the panel frame is left alone); the editor keeps at least its minimum width. The drag is measured on the body,
    /// which does not move under the pointer as the divider does.
    /// </summary>
    private void AttachDivider()
    {
        _divider.AddCssClass("fp-divider");
        _divider.SetCursorFromName("col-resize");
        _divider.SetSizeRequest(DividerWidth, -1);
        var line = Gtk.Separator.New(Gtk.Orientation.Vertical);
        line.SetHalign(Gtk.Align.Center);
        line.SetVexpand(true);
        _divider.Append(line);

        var drag = Gtk.GestureDrag.New();
        drag.SetButton(1);
        drag.OnDragBegin += (gesture, args) => Busy.Safe("divider drag begin", () =>
        {
            if (!_docs.Explorer.Visible || !_divider.ComputeBounds(_body, out var bounds)
                || args.StartX < bounds.GetX() || args.StartX > bounds.GetX() + bounds.GetWidth())
            {
                gesture.SetState(Gtk.EventSequenceState.Denied);
                return;
            }
            gesture.SetState(Gtk.EventSequenceState.Claimed);
            _dividerDragWidth = ShownWidth();
        });
        drag.OnDragUpdate += (_, args) => Busy.Safe("divider drag", () =>
        {
            if (_dividerDragWidth is not { } start) return;
            var max = EdgeSnap.SidebarWidth(ExplorerController.MaxWidth, _panel.Width);
            _docs.Explorer.SetWidth(Math.Min(start + args.OffsetX, max));
        });
        drag.OnDragEnd += (_, _) => Busy.Safe("divider drag end", EndDividerDrag);
        drag.OnCancel += (_, _) => Busy.Safe("divider drag cancel", EndDividerDrag);
        _body.AddController(drag);
    }

    private void EndDividerDrag()
    {
        if (_dividerDragWidth is null) return;
        _dividerDragWidth = null;
        _docs.Explorer.EndResize();
        Log.Event("sidebar resized", ("width", _docs.Explorer.Width));
    }

    /// <summary>Open Folder...: the GTK folder dialog (the portal's, under GNOME); the chosen folder, or null when cancelled.</summary>
    private static async Task<string?> PickFolderAsync(Gtk.Window parent, Func<IDisposable> beginBusy)
    {
        using var busy = beginBusy();
        var dialog = Gtk.FileDialog.New();
        dialog.SetTitle("Open Folder");
        try
        {
            var folder = await dialog.SelectFolderAsync(parent);
            return folder?.GetPath() is { Length: > 0 } path ? path : null;
        }
        catch (Exception error)
        {
            // Cancelling raises "Dismissed by user".
            Log.Event("open folder dialog closed", ("reason", error.GetType().Name));
            return null;
        }
    }

    /// <summary>The Explorer's "Delete?": true to move the entry to the trash.</summary>
    private static async Task<bool> ConfirmDeleteAsync(Gtk.Widget parent, string path, bool isDirectory, Func<IDisposable> beginBusy)
    {
        using var busy = beginBusy();
        try
        {
            var name = Path.GetFileName(path);
            var dialog = Adw.AlertDialog.New(
                isDirectory ? $"Are you sure you want to delete \"{name}\" and its contents?" : $"Are you sure you want to delete \"{name}\"?",
                "You can restore it from the Trash.");
            dialog.AddResponse("cancel", "Cancel");
            dialog.AddResponse("delete", "Move to Trash");
            dialog.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
            dialog.SetDefaultResponse("delete");
            dialog.SetCloseResponse("cancel");
            var answered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.OnResponse += (_, args) => answered.TrySetResult(args.Response);
            dialog.Present(parent);
            return await answered.Task == "delete";
        }
        catch (Exception error)
        {
            Log.Event("delete confirm failed", ("error", error.GetType().Name));
            return false;
        }
    }

    /// <summary>Files dropped on the tab row open at the drop index (a line shows where); on the editor area they open at the end.</summary>
    private void AttachDrops()
    {
        var window = _panel.Window;
        // The tab row's index at a point of the window, or null off the row (or with no tab: the end).
        int? IndexAt(double x, double y)
        {
            if (_docs.Store.Tabs.Count == 0) return null;
            if (!_panel.TabRow.ComputeBounds(window, out var row) || y < row.GetY() || y > row.GetY() + row.GetHeight()) return null;
            if (!Tabs.Strip.ComputeBounds(window, out var strip)) return null;
            return Tabs.InsertionIndexAt(x - strip.GetX());
        }
        FileDrops.Attach(window,
            (paths, x, y) =>
            {
                // A popover or dialog of FlyPad's own has the panel: ignore the drop.
                if (!_controller.IsBusy) _docs.Open(paths, IndexAt(x, y));
            },
            (x, y) =>
            {
                if (IndexAt(x, y) is { } index) Tabs.SetDropIndicator(Tabs.DropLineX(index));
                else Tabs.SetDropIndicator(null);
            },
            () => Tabs.SetDropIndicator(null));
    }

    /// <summary>The Settings page lives here; it shows while the Settings tab is active.</summary>
    public Gtk.Box SettingsSlot { get; }

    /// <summary>Renders the tab row, the toolbar and the card from the documents' state. Cheap when nothing changed.</summary>
    private void Update() => Busy.Safe("panel update", () =>
    {
        Tabs.Update();
        Toolbar.Update();
        UpdateContent();
    });

    private void UpdateContent()
    {
        var settings = _docs.IsSettingsActive;
        var waiting = !settings && !_docs.IsContentReady;
        var message = waiting ? _docs.UnavailableMessage : null;

        if (settings != _settingsShown)
        {
            _settingsShown = settings;
            SettingsSlot.SetVisible(settings);
            // The keyboard leaves the hidden editor, so typing never edits the previous tab unseen.
            if (settings) _panel.Window.SetFocus(SettingsSlot);
        }
        _messageCard.SetVisible(message is not null);
        if (message is not null && _message.GetText() != message) _message.SetText(message);
        SetPlaceholder(waiting && message is null);
    }

    private void SetPlaceholder(bool show)
    {
        if (!show)
        {
            if (!_placeholderShown) return;
            _placeholderShown = false;
            _placeholder.SetVisible(false);
            StopSpinner();
            ClearPaintHandler();
            return;
        }
        var restart = !_placeholderShown || _generation != _docs.WaitGeneration;
        _placeholderShown = true;
        _placeholder.SetVisible(true);
        if (!_docs.IsPanelShown)
        {
            // Off screen: no timer and no paint handler (a spinner started while hidden would show at once on the next show).
            _generation = -1;
            StopSpinner();
            ClearPaintHandler();
            return;
        }
        if (!restart) return;
        // A new wait (a click, a show): its spinner delay and its paint timing start again.
        _generation = _docs.WaitGeneration;
        StopSpinner();
        _spinnerTimer = Ui.After(SpinnerDelay, () =>
        {
            _spinnerTimer = null;
            if (!_placeholderShown || !_docs.IsPanelShown) return;
            _spinner.AddCssClass("show");
            _spinner.Start();
        });
        StampPaint(_generation);
    }

    private void StopSpinner()
    {
        _spinnerTimer?.Dispose();
        _spinnerTimer = null;
        _spinner.RemoveCssClass("show");
        _spinner.Stop();
    }

    /// <summary>The placeholder was shown in this frame: tell the documents when it is painted. One after-paint handler stays
    /// connected to the window's frame clock for good and takes the generation waiting for a paint: connecting a new handler
    /// for every tab switch and disconnecting it in its own callback kept memory for each one (soak, task 12.3).</summary>
    private void StampPaint(int generation)
    {
        var clock = _panel.Window.GetFrameClock();
        if (clock is null) return;
        if (!ReferenceEquals(_paintClock, clock))
        {
            if (_paintClock is not null && _paintHandler is not null) _paintClock.OnAfterPaint -= _paintHandler;
            _paintHandler = (_, _) =>
            {
                if (_paintGeneration is not { } waiting) return;
                _paintGeneration = null;
                _docs.PlaceholderDidAppear(waiting);
            };
            _paintClock = clock;
            clock.OnAfterPaint += _paintHandler;
        }
        _paintGeneration = generation;
    }

    private void ClearPaintHandler() => _paintGeneration = null;
}
