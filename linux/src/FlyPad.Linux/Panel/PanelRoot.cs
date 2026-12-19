// The panel's content: the tab row, the toolbar and the content card. The card is an overlay over the WebView (which stays
// in place, so it keeps its frames and the page's `ready` still arrives): a native placeholder (its spinner fades in only
// after 150 ms), the Settings page slot and the unavailable/missing message. A click switches the selection and shows the
// placeholder in the same frame; the content shows once loaded. Mac: PanelRootView in App/Panel/PanelRootView.swift.
using FlyPad.Linux.Documents;
using FlyPad.Linux.Editor;
using FlyPad.Linux.Float;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

internal sealed class PanelRoot
{
    private static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(150);

    private readonly PanelWindow _panel;
    private readonly PanelController _controller;
    private readonly DocumentsController _docs;
    private readonly Gtk.Overlay _content = Gtk.Overlay.New();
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

        var menu = new TabMenu(docs, beginBusy);
        Tabs = new TabBar(panel.TabRow, docs, controller, settings, menu);
        Toolbar = new Toolbar(docs, menu, beginBusy, openSettings, quit);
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

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        body.Append(Toolbar.Widget);
        var rule = Gtk.Separator.New(Gtk.Orientation.Horizontal);
        body.Append(rule);
        body.Append(_content);
        panel.SetBody(body);

        host.ViewCreated += view => _content.SetChild(view);
        host.ViewReleasing += _ =>
        {
            // A hidden window keeps the focused view in its focus chain: clear it, or the view (and the WebKit processes)
            // outlive the release.
            panel.Window.SetFocus(null);
            _content.SetChild(null);
        };
        docs.Changed += Update;
        Update();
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

    public TabBar Tabs { get; }

    public Toolbar Toolbar { get; }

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
