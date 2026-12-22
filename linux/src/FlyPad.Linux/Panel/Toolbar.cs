// The toolbar under the tab row: the sidebar toggle, the active file's path, the Update button slot, the table of contents, the WYSIWYG/Source
// switch, Wrap and the More menu. Mac: `toolbar`, TOCButton and ModeSwitch in App/Panel/PanelRootView.swift.
using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Linux.Core.Panel;
using FlyPad.Linux.Core.Update;
using FlyPad.Linux.Documents;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

internal sealed class Toolbar
{
    private readonly DocumentsController _docs;
    private readonly Func<IDisposable> _beginBusy;
    private readonly TabMenu _menu;
    private readonly Gtk.Button _sidebar = Gtk.Button.NewFromIconName("sidebar-show-symbolic");
    private readonly Gtk.Label _path = Gtk.Label.New("");
    private readonly Gtk.MenuButton _toc = Gtk.MenuButton.New();
    private readonly Gtk.Box _tocList = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Gtk.Box _modeSwitch = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
    private readonly Gtk.Button _wysiwyg = Gtk.Button.NewFromIconName("x-office-document-symbolic");
    private readonly Gtk.Button _source = Gtk.Button.NewFromIconName("text-x-generic-symbolic");
    private readonly Gtk.Button _wrap = Gtk.Button.NewFromIconName("view-wrapped-symbolic");
    private readonly Gtk.MenuButton _more = Gtk.MenuButton.New();
    private readonly Gtk.PopoverMenu _morePopover;
    private readonly Gio.Menu _appSection = Gio.Menu.New();
    private readonly Gio.Menu _moreModel = Gio.Menu.New();
    private bool _moreEmpty;
    private IReadOnlyList<TabMenuEntry> _moreEntries = [];
    private int _tocLoad;
    private readonly List<(Gtk.Button Button, GObject.SignalHandler<Gtk.Button> Handler)> _tocRows = [];

    /// <param name="openSettings">The More menu's "Settings…" (also how to reach Settings with no tray).</param>
    /// <param name="quit">The More menu's "Quit FlyPad" (App.Quit, which flushes).</param>
    public Toolbar(DocumentsController docs, TabMenu menu, Func<IDisposable> beginBusy, Action openSettings, Action quit)
    {
        _docs = docs;
        _menu = menu;
        _beginBusy = beginBusy;
        Widget = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        Widget.AddCssClass("fp-toolbar");
        menu.AttachTo(Widget);

        _sidebar.SetTooltipText("Toggle Sidebar (Ctrl+Shift+E)");
        _sidebar.SetFocusOnClick(false);
        _sidebar.AddCssClass("flat");
        _sidebar.AddCssClass("fp-tool");
        _sidebar.OnClicked += (_, _) => Busy.Safe("sidebar toggle", () => _docs.Explorer.ToggleSidebar());
        Widget.Append(_sidebar);

        _path.SetEllipsize(Pango.EllipsizeMode.Middle);
        _path.SetXalign(0);
        _path.SetHexpand(true);
        _path.AddCssClass("dim-label");
        _path.AddCssClass("fp-path");
        Widget.Append(_path);

        // The Update button (BindUpdates) goes here.
        UpdateSlot = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        Widget.Append(UpdateSlot);

        BuildToc();
        Widget.Append(_toc);

        _modeSwitch.AddCssClass("linked");
        _modeSwitch.AddCssClass("fp-modeswitch");
        Segment(_wysiwyg, "WYSIWYG", EditorMode.Wysiwyg);
        Segment(_source, "Markdown Source", EditorMode.Source);
        Widget.Append(_modeSwitch);

        _wrap.SetTooltipText("Wrap (Alt+Z)");
        _wrap.SetFocusOnClick(false);
        _wrap.AddCssClass("flat");
        _wrap.AddCssClass("fp-tool");
        _wrap.OnClicked += (_, _) => Busy.Safe("wrap", () => _docs.ToggleWrap());
        Widget.Append(_wrap);

        _more.SetIconName("view-more-symbolic");
        _more.SetTooltipText("More");
        _more.SetFocusOnClick(false);
        _more.AddCssClass("flat");
        _more.AddCssClass("fp-tool");
        // The button's own SetMenuModel would replace this popover (and its busy tracking): the model goes on the popover.
        _morePopover = Gtk.PopoverMenu.NewFromModel(_moreModel);
        Busy.Track(_morePopover, _beginBusy);
        // The app section (Settings…, Quit FlyPad) is always in the menu, so a run with no tray can still reach both.
        var appActions = Gio.SimpleActionGroup.New();
        AddAppAction(appActions, "settings", openSettings);
        AddAppAction(appActions, "quit", quit);
        _morePopover.InsertActionGroup("fp", appActions);
        _appSection.Append("Settings\u2026", "fp.settings");
        _appSection.Append("Quit FlyPad", "fp.quit");
        _more.SetPopover(_morePopover);
        Widget.Append(_more);
    }

    public Gtk.Box Widget { get; }

    /// <summary>The update button's place, left of the table of contents.</summary>
    public Gtk.Box UpdateSlot { get; }

    /// <summary>
    /// The Update button: hidden until an update waits. "Install FlyPad X" restarts into the installed AppImage update; for an
    /// update that comes through apt or the releases page, the click opens a note with that text (and a Download button).
    /// </summary>
    public void BindUpdates(UpdateService updates)
    {
        var button = Gtk.Button.NewWithLabel("");
        button.SetFocusOnClick(false);
        button.SetVisible(false);
        button.AddCssClass("suggested-action");
        button.AddCssClass("fp-update");
        var note = Gtk.Label.New("");
        note.SetWrap(true);
        note.SetMaxWidthChars(36);
        note.SetXalign(0);
        var download = Gtk.Button.NewWithLabel("Download");
        download.SetHalign(Gtk.Align.End);
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        box.SetMarginTop(10);
        box.SetMarginBottom(10);
        box.SetMarginStart(10);
        box.SetMarginEnd(10);
        box.Append(note);
        box.Append(download);
        var popover = Gtk.Popover.New();
        popover.SetChild(box);
        popover.SetParent(button);
        Busy.Track(popover, _beginBusy);
        UpdateSlot.Append(button);
        download.OnClicked += (_, _) => Busy.Safe("update download", () =>
        {
            popover.Popdown();
            updates.Act();
        });
        button.OnClicked += (_, _) => Busy.Safe("update button", () =>
        {
            if (updates.State == UpdateState.Ready) updates.Act();
            else popover.Popup();
        });
        updates.Changed += () =>
        {
            var show = updates.State is UpdateState.Ready or UpdateState.Available;
            button.SetVisible(show);
            if (!show) return;
            button.SetLabel(updates.State == UpdateState.Ready ? updates.ActionLabel! : $"FlyPad {updates.Offered} available");
            note.SetText(updates.StatusText ?? "");
            download.SetVisible(updates.Route == UpdateRoute.Download);
        };
    }

    public void Update()
    {
        var document = _docs.Store.ActiveDocument;
        var path = document?.Path;
        // Always in the row (empty without a path): it takes the free width, so the buttons stay on the right.
        if (path is null && _path.GetText() != "")
        {
            _path.SetText("");
            _path.SetTooltipText(null);
        }
        if (path is not null)
        {
            var text = PanelText.ToolbarPath(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            if (_path.GetText() != text) _path.SetText(text);
            _path.SetTooltipText(path);
        }
        // Markdown tabs only.
        var mode = _docs.ActiveMode;
        _toc.SetVisible(mode is not null);
        _modeSwitch.SetVisible(mode is not null);
        Mark(_wysiwyg, mode == EditorMode.Wysiwyg);
        Mark(_source, mode == EditorMode.Source);
        _wrap.SetSensitive(PanelText.WrapEnabled(mode, _docs.IsSettingsActive));
        Mark(_wrap, _docs.Wrap);
        UpdateMore(document);
    }

    /// <summary>The sidebar toggle shows whether the Explorer sidebar is shown (PanelRoot calls it on every Explorer change).</summary>
    public void UpdateSidebar() => Mark(_sidebar, _docs.Explorer.Visible);

    private static void Mark(Gtk.Widget widget, bool on)
    {
        if (on) widget.AddCssClass("fp-on");
        else widget.RemoveCssClass("fp-on");
    }

    private void Segment(Gtk.Button button, string tooltip, EditorMode mode)
    {
        button.SetTooltipText(tooltip);
        button.SetFocusOnClick(false);
        button.AddCssClass("fp-seg");
        button.OnClicked += (_, _) => Busy.Safe("mode", () => _docs.SetMode(mode));
        _modeSwitch.Append(button);
    }

    // ---- More ----------------------------------------------------------------------------------------------------

    /// <summary>The More menu is the active tab's menu; its model is rebuilt only when the entries or the tab changed.</summary>
    private void UpdateMore(Document? document)
    {
        if (document is null)
        {
            _moreEntries = [];
            if (_moreEmpty) return;
            _moreEmpty = true;
            _moreModel.RemoveAll();
            _moreModel.AppendSection(null, _appSection);
            return;
        }
        var entries = _menu.Entries(document);
        if (!_moreEmpty && entries.SequenceEqual(_moreEntries)) return;
        _moreEmpty = false;
        _moreEntries = entries;
        _moreModel.RemoveAll();
        TabMenu.Fill(_moreModel, TabMenu.ActiveTab, entries);
        _moreModel.AppendSection(null, _appSection);
    }

    private static void AddAppAction(Gio.SimpleActionGroup group, string name, Action run)
    {
        var action = Gio.SimpleAction.New(name, null);
        action.OnActivate += (_, _) => Busy.Safe($"menu {name}", run);
        group.AddAction(action);
    }

    // ---- Table of contents -------------------------------------------------------------------------------------

    private void BuildToc()
    {
        _toc.SetIconName("view-list-symbolic");
        _toc.SetTooltipText("Table of Contents");
        _toc.SetFocusOnClick(false);
        _toc.AddCssClass("flat");
        _toc.AddCssClass("fp-tool");
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroller.SetPropagateNaturalHeight(true);
        scroller.SetMaxContentHeight(360);
        scroller.SetMinContentWidth(220);
        scroller.SetMaxContentWidth(320);
        scroller.SetPropagateNaturalWidth(true);
        scroller.SetChild(_tocList);
        var popover = Gtk.Popover.New();
        popover.SetChild(scroller);
        Busy.Track(popover, _beginBusy);
        // Read from the editor when the popover opens; emptied when it closes.
        popover.OnMap += (_, _) => Busy.Safe("toc open", () => _ = LoadTocAsync(popover));
        popover.OnUnmap += (_, _) => Busy.Safe("toc close", () =>
        {
            _tocLoad++;
            Clear();
        });
        _toc.SetPopover(popover);
    }

    private async Task LoadTocAsync(Gtk.Popover popover)
    {
        var load = ++_tocLoad;
        Clear();
        AddNote("\u2026");
        List<EditorHeading> headings;
        try
        {
            headings = await _docs.HeadingsAsync();
        }
        catch (Exception error)
        {
            Log.Event("toc failed", ("error", error.GetType().Name));
            return;
        }
        if (load != _tocLoad) return;
        Clear();
        if (headings.Count == 0)
        {
            AddNote("No headings");
            return;
        }
        for (var index = 0; index < headings.Count; index++)
        {
            var heading = headings[index];
            var at = index;
            var button = Gtk.Button.New();
            button.AddCssClass("flat");
            button.AddCssClass("fp-toc-row");
            var label = Gtk.Label.New(string.IsNullOrEmpty(heading.Text) ? "Untitled heading" : heading.Text);
            label.SetXalign(0);
            label.SetEllipsize(Pango.EllipsizeMode.End);
            label.SetMarginStart(PanelText.TocIndent(heading, headings));
            if (heading.Level == 1) label.AddCssClass("heading");
            else if (heading.Level > 2) label.AddCssClass("dim-label");
            button.SetChild(label);
            GObject.SignalHandler<Gtk.Button> handler = (_, _) => Busy.Safe("toc jump", () =>
            {
                popover.Popdown();
                _docs.JumpToHeading(at);
            });
            button.OnClicked += handler;
            _tocRows.Add((button, handler));
            _tocList.Append(button);
        }
    }

    private void AddNote(string text)
    {
        var note = Gtk.Label.New(text);
        note.AddCssClass("dim-label");
        note.SetMarginTop(12);
        note.SetMarginBottom(12);
        note.SetMarginStart(12);
        note.SetMarginEnd(12);
        _tocList.Append(note);
    }

    private void Clear()
    {
        foreach (var (button, handler) in _tocRows) button.OnClicked -= handler;
        _tocRows.Clear();
        while (_tocList.GetFirstChild() is { } child) _tocList.Remove(child);
    }
}
