// The tab row: the sidebar toggle, tab capsules (close button, pin mark or unsaved dot, struck-through when missing, italic while a preview),
// the New Tab, Minimize and Pin buttons. Mac: App/Panel/TabBarView.swift. The capsules are reused by tab id and updated only when a tab's snapshot
// changed (TabStore raises Changed on every draft write), so a rename field, a drag or a hover is never rebuilt under the user.
using System.Diagnostics;
using FlyPad.Core;
using FlyPad.Linux.Core.Panel;
using FlyPad.Linux.Documents;
using FlyPad.Linux.Float;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

internal sealed class TabBar
{
    /// <summary>A press that moves less than this, in px, is a click, not the start of a drag.</summary>
    private const double DragSlop = 4;

    private readonly DocumentsController _docs;
    private readonly PanelController _controller;
    private readonly TabMenu _menu;
    private readonly SettingsService _settings;
    private readonly Gtk.Box _tabs = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
    private readonly Gtk.Box _indicator = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Dictionary<Guid, Capsule> _capsules = [];
    private readonly Stack<Capsule> _spare = [];
    private const int MaxSpareCapsules = 4;
    private readonly Gtk.Button _pin = Gtk.Button.New();
    private readonly Gtk.Button _sidebar;
    private TabRowState _state = new([]);
    /// <summary>The preview tabs (an Explorer single click) as last drawn: their title is italic (not part of <see cref="TabChip"/>).</summary>
    private HashSet<Guid> _previews = [];
    private Guid? _renaming;
    private IDisposable? _renameBusy;
    private Guid? _lastActive;
    // The drag in progress.
    private Guid? _dragging;
    private bool _dragMoved;
    private int _dropIndex;
    private double[] _midXs = [];

    public TabBar(Gtk.Box row, DocumentsController docs, PanelController controller, SettingsService settings, TabMenu menu)
    {
        _docs = docs;
        _controller = controller;
        _settings = settings;
        _menu = menu;

        _tabs.AddCssClass("fp-tabs");
        var scroller = Gtk.ScrolledWindow.New();
        // No bar and no kinetic overshoot: the wheel scrolls, the active tab is brought into view by code.
        scroller.SetPolicy(Gtk.PolicyType.External, Gtk.PolicyType.Never);
        scroller.SetPropagateNaturalWidth(true);
        scroller.SetChild(_tabs);
        scroller.SetHexpand(false);
        Scroller = scroller;
        _indicator.AddCssClass("fp-drop");
        _indicator.SetSizeRequest(2, 20);
        _indicator.SetHalign(Gtk.Align.Start);
        _indicator.SetValign(Gtk.Align.Center);
        _indicator.SetCanTarget(false);
        _indicator.SetVisible(false);
        var strip = Gtk.Overlay.New();
        strip.SetChild(scroller);
        strip.AddOverlay(_indicator);
        Strip = strip;
        // The sidebar toggle, at the row's left edge, set apart from the tabs by a hairline.
        _sidebar = ToolButton("sidebar-show-symbolic", "Toggle Sidebar (Ctrl+Shift+E)", _docs.Explorer.ToggleSidebar);
        var hairline = Gtk.Separator.New(Gtk.Orientation.Vertical);
        hairline.SetSizeRequest(1, 16);
        hairline.SetValign(Gtk.Align.Center);
        hairline.SetMarginStart(2);
        hairline.SetMarginEnd(2);
        // First: the move-by-drag spacer stays after the tabs.
        row.InsertChildAfter(_sidebar, null);
        row.InsertChildAfter(hairline, _sidebar);
        row.InsertChildAfter(strip, hairline);
        menu.AttachTo(row);

        var drag = Gtk.GestureDrag.New();
        drag.SetButton(1);
        drag.OnDragBegin += (_, args) => Busy.Safe("tab drag begin", () => DragBegin(args.StartX, args.StartY));
        drag.OnDragUpdate += (_, args) => Busy.Safe("tab drag update", () => DragUpdate(args.OffsetX));
        drag.OnDragEnd += (_, _) => Busy.Safe("tab drag end", DragEnd);
        drag.OnCancel += (_, _) => Busy.Safe("tab drag cancel", DragCancel);
        _tabs.AddController(drag);

        row.Append(ToolButton("list-add-symbolic", "New Tab (Ctrl+T)", _docs.NewTab));
        row.Append(ToolButton("window-minimize-symbolic", "Minimize Panel", _controller.Hide));
        _pin.SetIconName("view-pin-symbolic");
        _pin.SetTooltipText("Keep the panel open when you click elsewhere");
        _pin.SetFocusOnClick(false);
        _pin.AddCssClass("flat");
        _pin.AddCssClass("fp-tool");
        _pin.OnClicked += (_, _) => Busy.Safe("pin", () => _controller.Pinned = !_controller.Pinned);
        row.Append(_pin);

        settings.Changed += UpdatePin;
        UpdatePin();
    }

    /// <summary>The widget holding the tab capsules (a drop's x is measured in it).</summary>
    public Gtk.Widget Strip { get; }

    public Gtk.ScrolledWindow Scroller { get; }

    /// <summary>The index a new tab dropped with the cursor at <paramref name="x"/> (in <see cref="Strip"/>) goes to: after the pinned tabs, by the capsules' middles.</summary>
    public int InsertionIndexAt(double x)
    {
        var tabs = _docs.Store.Tabs;
        return TabOrder.InsertionIndex(x, MiddlesInStrip(tabs), tabs);
    }

    /// <summary>Shows (or hides, with null) the line that marks where a drop or a dragged tab lands; <paramref name="x"/> is in <see cref="Strip"/>.</summary>
    public void SetDropIndicator(double? x)
    {
        if (x is not { } at)
        {
            _indicator.SetVisible(false);
            return;
        }
        _indicator.SetMarginStart(Math.Max(0, (int)at - 1));
        _indicator.SetVisible(true);
    }

    /// <summary>Where the drop line goes for a tab inserted at <paramref name="index"/>, in <see cref="Strip"/>: before that tab, or after the last one.</summary>
    public double? DropLineX(int index)
    {
        var tabs = _docs.Store.Tabs;
        if (tabs.Count == 0) return null;
        var at = Math.Clamp(index, 0, tabs.Count);
        var tab = at < tabs.Count ? tabs[at] : tabs[^1];
        if (!_capsules.TryGetValue(tab.Id, out var capsule) || !capsule.Root.ComputeBounds(Strip, out var bounds)) return null;
        return at < tabs.Count ? bounds.GetX() : bounds.GetX() + bounds.GetWidth();
    }

    /// <summary>Renders the tabs again if their snapshot (or the rename) changed.</summary>
    public void Update()
    {
        var state = TabRowState.From(_docs.Store.Tabs, _docs.Store.ActiveId, _docs.Store.Unsaved);
        var renaming = _docs.RenamingId;
        var previews = _docs.Store.Tabs.Where(tab => tab.Preview).Select(tab => tab.Id).ToHashSet();
        if (state.Equals(_state) && renaming == _renaming && _capsules.Count == state.Tabs.Count && previews.SetEquals(_previews)) return;
        _state = state;
        _previews = previews;
        if (renaming != _renaming) SetRenaming(renaming);

        var ids = state.Tabs.Select(chip => chip.Id).ToHashSet();
        foreach (var gone in _capsules.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            var retired = _capsules[gone];
            retired.Retire();
            _tabs.Remove(retired.Root);
            _capsules.Remove(gone);
            if (_spare.Count < MaxSpareCapsules) _spare.Push(retired);
        }
        Capsule? previous = null;
        foreach (var chip in state.Tabs)
        {
            if (!_capsules.TryGetValue(chip.Id, out var capsule))
            {
                if (_spare.TryPop(out capsule)) capsule.Reuse(chip.Id);
                else capsule = new Capsule(this, chip.Id);
                _capsules[chip.Id] = capsule;
                _tabs.Append(capsule.Root);
            }
            capsule.Apply(chip, renaming == chip.Id, previews.Contains(chip.Id));
            _tabs.ReorderChildAfter(capsule.Root, previous?.Root);
            previous = capsule;
        }
        var active = _docs.Store.ActiveId;
        if (active != _lastActive && active is { } id)
        {
            _lastActive = active;
            Ui.Post(() => Busy.Safe("scroll to tab", () => ScrollTo(id)));
        }
    }

    private void SetRenaming(Guid? id)
    {
        _renaming = id;
        // Escape belongs to the rename field while it is open.
        _renameBusy?.Dispose();
        _renameBusy = id is null ? null : _controller.BeginBusy();
    }

    private Gtk.Button ToolButton(string icon, string tooltip, Action action)
    {
        var button = Gtk.Button.NewFromIconName(icon);
        button.SetTooltipText(tooltip);
        // A click never takes the keyboard from the editor.
        button.SetFocusOnClick(false);
        button.AddCssClass("flat");
        button.AddCssClass("fp-tool");
        button.OnClicked += (_, _) => Busy.Safe("tab row button", action);
        return button;
    }

    /// <summary>The sidebar toggle shows whether the Explorer sidebar is shown (PanelRoot calls it on every Explorer change).</summary>
    public void UpdateSidebar()
    {
        if (_docs.Explorer.Visible) _sidebar.AddCssClass("fp-on");
        else _sidebar.RemoveCssClass("fp-on");
    }

    private void UpdatePin()
    {
        var pinned = _controller.Pinned;
        if (pinned) _pin.AddCssClass("fp-on");
        else _pin.RemoveCssClass("fp-on");
    }

    private void ScrollTo(Guid id)
    {
        if (!_capsules.TryGetValue(id, out var capsule)) return;
        if (!capsule.Root.ComputeBounds(_tabs, out var bounds)) return;
        var adjustment = Scroller.GetHadjustment();
        var left = bounds.GetX();
        var right = left + bounds.GetWidth();
        if (left < adjustment.Value) adjustment.SetValue(left);
        else if (right > adjustment.Value + adjustment.PageSize) adjustment.SetValue(right - adjustment.PageSize);
    }

    // ---- Capsule gestures --------------------------------------------------------------------------------------

    private void Pressed(Guid id, int button, int presses, Capsule capsule, double x, double y)
    {
        if (_renaming == id) return;
        switch (button)
        {
            case 1:
                // The click acts at once; a drag that follows only reorders. A double click adds "make permanent" (a preview
                // tab becomes a normal one) to the first click's select, never instead of it.
                _docs.Select(id);
                if (presses == 2) _docs.MakePermanent(id);
                break;
            case 3:
                if (_docs.Store.Find(id) is { } document)
                {
                    _docs.CancelRename();
                    _menu.PopupAt(capsule.Root, document, x, y);
                }
                break;
        }
    }

    private void Released(Guid id, int button)
    {
        // Middle-click closes.
        if (button == 2 && _renaming != id) _docs.Close(id);
    }

    // ---- Drag to reorder ---------------------------------------------------------------------------------------

    private void DragBegin(double x, double y)
    {
        _dragging = null;
        _dragMoved = false;
        if (_renaming is not null || _tabs.Pick(x, y, Gtk.PickFlags.Default) is not { } hit) return;
        foreach (var (id, capsule) in _capsules)
        {
            if (!IsInside(hit, capsule.Root)) continue;
            _dragging = id;
            break;
        }
        if (_dragging is null) return;
        _midXs = MiddlesInTabs(_docs.Store.Tabs);
    }

    private void DragUpdate(double offsetX)
    {
        if (_dragging is not { } id || _docs.Store.IndexOf(id) is not { } from) return;
        if (!_dragMoved && Math.Abs(offsetX) < DragSlop) return;
        if (!_dragMoved)
        {
            _dragMoved = true;
            if (_capsules.TryGetValue(id, out var dragged)) dragged.Root.AddCssClass("dragging");
        }
        var tabs = _docs.Store.Tabs;
        var cursor = _midXs[from] + offsetX;
        _dropIndex = TabOrder.DropIndex(from, cursor, _midXs, tabs);
        var target = _capsules[tabs[_dropIndex].Id];
        if (target.Root.ComputeBounds(Strip, out var bounds))
            SetDropIndicator(_dropIndex > from ? bounds.GetX() + bounds.GetWidth() : bounds.GetX());
    }

    private void DragEnd()
    {
        var id = _dragging;
        var moved = _dragMoved;
        DragCancel();
        if (id is { } tab && moved) _docs.MoveTab(tab, _dropIndex);
    }

    private void DragCancel()
    {
        if (_dragging is { } id && _capsules.TryGetValue(id, out var capsule)) capsule.Root.RemoveCssClass("dragging");
        _dragging = null;
        _dragMoved = false;
        SetDropIndicator(null);
    }

    private static bool IsInside(Gtk.Widget widget, Gtk.Widget ancestor)
    {
        for (var current = widget; current is not null; current = current.GetParent())
            if (current.Handle.DangerousGetHandle() == ancestor.Handle.DangerousGetHandle()) return true;
        return false;
    }

    /// <summary>The capsules' middles in tab order, in <see cref="_tabs"/> coordinates (scrolling is not part of them).</summary>
    private double[] MiddlesInTabs(IReadOnlyList<Document> tabs) => Middles(tabs, _tabs);

    private double[] MiddlesInStrip(IReadOnlyList<Document> tabs) => Middles(tabs, Strip);

    private double[] Middles(IReadOnlyList<Document> tabs, Gtk.Widget relativeTo) =>
        [.. tabs.Select(tab => _capsules.TryGetValue(tab.Id, out var capsule) && capsule.Root.ComputeBounds(relativeTo, out var bounds)
            ? bounds.GetX() + bounds.GetWidth() / 2
            : 0)];

    // ---- One tab -----------------------------------------------------------------------------------------------

    private sealed class Capsule
    {
        private readonly TabBar _owner;
        private Guid _id;
        private readonly Gtk.Label _title = Gtk.Label.New("");
        private readonly Gtk.Label _stateLabel = Gtk.Label.New("");
        private readonly Gtk.Stack _titleStack = Gtk.Stack.New();
        private readonly Gtk.Stack _trail = Gtk.Stack.New();
        private readonly Gtk.Button _closeX = Gtk.Button.NewFromIconName("window-close-symbolic");
        private readonly Gtk.Button _closeDot = Gtk.Button.New();
        private readonly GObject.SignalHandler<Gtk.Button> _closeHandler;
        private Gtk.Entry? _entry;
        private Gtk.GestureClick? _click;
        private Gtk.EventControllerMotion? _motion;
        private TabChip? _chip;
        private bool _hovered;
        private bool _renaming;
        private long _renameStartedAt;

        public Capsule(TabBar owner, Guid id)
        {
            _owner = owner;
            _id = id;
            _closeHandler = (_, _) => Busy.Safe("close tab", () => _owner._docs.Close(_id));
            Root = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
            Root.AddCssClass("fp-tab");

            _title.AddCssClass("fp-title");
            _title.SetEllipsize(Pango.EllipsizeMode.End);
            _title.SetMaxWidthChars(22);
            _title.SetXalign(0);
            _titleStack.AddNamed(_title, "label");
            _titleStack.SetHhomogeneous(false);
            Root.Append(_titleStack);
            // "Missing" / "Not saved", as text next to the title (the dot and the strike-through say it too).
            _stateLabel.AddCssClass("dim-label");
            _stateLabel.AddCssClass("fp-state");
            _stateLabel.SetVisible(false);
            Root.Append(_stateLabel);

            _closeX.SetFocusOnClick(false);
            _closeDot.SetFocusOnClick(false);
            _closeX.AddCssClass("flat");
            _closeX.AddCssClass("circular");
            _closeX.AddCssClass("fp-close");
            _closeX.SetTooltipText("Close Tab (Ctrl+W)");
            _closeX.OnClicked += _closeHandler;
            _closeDot.AddCssClass("flat");
            _closeDot.AddCssClass("circular");
            _closeDot.AddCssClass("fp-close");
            _closeDot.AddCssClass("fp-close-dot");
            var dot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
            dot.AddCssClass("fp-dot");
            dot.SetValign(Gtk.Align.Center);
            dot.SetHalign(Gtk.Align.Center);
            _closeDot.SetChild(dot);
            _closeDot.SetTooltipText("Unsaved changes");
            _closeDot.OnClicked += _closeHandler;
            _trail.AddNamed(_closeX, "x");
            _trail.AddNamed(_closeDot, "dotclose");
            var staticDot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
            staticDot.AddCssClass("fp-dot");
            staticDot.SetValign(Gtk.Align.Center);
            staticDot.SetHalign(Gtk.Align.Center);
            staticDot.SetTooltipText("Unsaved changes");
            _trail.AddNamed(staticDot, "dot");
            var pin = Gtk.Image.NewFromIconName("view-pin-symbolic");
            pin.AddCssClass("fp-pin");
            pin.SetTooltipText("Pinned Tab");
            _trail.AddNamed(pin, "pin");
            Root.Append(_trail);

            var click = Gtk.GestureClick.New();
            _click = click;
            click.SetButton(0);
            click.OnPressed += (gesture, args) => Busy.Safe("tab press",
                () => _owner.Pressed(_id, (int)gesture.GetCurrentButton(), args.NPress, this, args.X, args.Y));
            click.OnReleased += (gesture, _) => Busy.Safe("tab release", () => _owner.Released(_id, (int)gesture.GetCurrentButton()));
            Root.AddController(click);

            var motion = Gtk.EventControllerMotion.New();
            _motion = motion;
            motion.OnEnter += (_, _) => SetHovered(true);
            motion.OnLeave += (_, _) => SetHovered(false);
            Root.AddController(motion);
        }

        public Gtk.Box Root { get; }

        /// <summary>The tab is gone: the capsule goes back to the spare list for the next tab (<see cref="Reuse"/>). Building and
        /// destroying a capsule's widgets for every new tab and close kept about 70 KB each resident for good (soak, task 12.3).</summary>
        public void Retire()
        {
            var wasRenaming = _renaming;
            _renaming = false;
            if (wasRenaming) ShowRename(false);
            _hovered = false;
            _chip = null;
            _stateLabel.SetText("");
            _stateLabel.SetVisible(false);
            Root.RemoveCssClass("dragging");
        }

        public void Reuse(Guid id) => _id = id;

        public void Apply(TabChip chip, bool renaming, bool preview)
        {
            var before = _chip;
            _chip = chip;
            if (before?.Title != chip.Title)
            {
                _title.SetText(chip.Title);
                // An ellipsizing label shrinks to a few characters: keep each tab at its natural width, so the strip scrolls instead.
                _title.SetWidthChars(Math.Clamp(chip.Title.Length + 3, 1, 22));
            }
            Toggle("active", chip.Active);
            Toggle("missing", chip.Missing);
            Toggle("unsaved", chip.Unsaved);
            Toggle("pinned", chip.Pinned);
            Toggle("preview", preview);
            _title.SetTooltipText(chip.Label);
            if (before is null || before.Label != chip.Label)
            {
                _stateLabel.SetText(chip.Label ?? "");
                _stateLabel.SetVisible(chip.Label is not null);
            }
            if (renaming != _renaming)
            {
                _renaming = renaming;
                ShowRename(renaming);
            }
            ChooseTrail();
        }

        private void Toggle(string css, bool on)
        {
            if (on) Root.AddCssClass(css);
            else Root.RemoveCssClass(css);
        }

        private void SetHovered(bool hovered)
        {
            if (_hovered == hovered) return;
            _hovered = hovered;
            ChooseTrail();
        }

        /// <summary>A pinned tab shows its pin (or the unsaved dot) and no close button; an unpinned one its close button, which shows the dot until the pointer is over the tab.</summary>
        private void ChooseTrail()
        {
            if (_chip is not { } chip) return;
            var page = chip.Pinned ? (chip.ShowsDot ? "dot" : "pin") : (chip.ShowsDot && !_hovered ? "dotclose" : "x");
            if (_trail.GetVisibleChildName() != page) _trail.SetVisibleChildName(page);
        }

        private void ShowRename(bool on)
        {
            if (!on)
            {
                _titleStack.SetVisibleChildName("label");
                return;
            }
            if (_entry is null)
            {
                _entry = Gtk.Entry.New();
                _entry.SetWidthChars(18);
                _entry.OnActivate += (entry, _) => Busy.Safe("rename commit", () => _owner._docs.CommitRename(_id, entry.GetText()));
                var keys = Gtk.EventControllerKey.New();
                keys.OnKeyPressed += (_, args) =>
                {
                    if (args.Keyval != 0xff1b) return false;
                    Busy.Safe("rename cancel", () => _owner._docs.CancelRename());
                    return true;
                };
                _entry.AddController(keys);
                var focus = Gtk.EventControllerFocus.New();
                focus.OnLeave += (_, _) => Busy.Safe("rename focus lost", () =>
                {
                    if (!_renaming) return;
                    // Right after the start the menu that began the rename gives the keyboard back to the editor: take it again.
                    if (Stopwatch.GetElapsedTime(_renameStartedAt) < TimeSpan.FromMilliseconds(400))
                    {
                        Ui.Post(() => Busy.Safe("rename refocus", () =>
                        {
                            if (!_renaming || _entry is null) return;
                            _entry.GrabFocus();
                            _entry.SelectRegion(0, SaveNaming.RenameSelectionLength(_entry.GetText()));
                        }));
                        return;
                    }
                    _owner._docs.CancelRename();
                });
                _entry.AddController(focus);
                _titleStack.AddNamed(_entry, "entry");
            }
            _entry.SetText(_chip?.Title ?? "");
            _renameStartedAt = Stopwatch.GetTimestamp();
            _titleStack.SetVisibleChildName("entry");
            // After the menu that started the rename closed and the new page is mapped, or the focus goes back to the menu.
            Ui.Post(() => Busy.Safe("rename focus", () =>
            {
                if (!_renaming || _entry is null) return;
                _entry.GrabFocus();
                _entry.SelectRegion(0, SaveNaming.RenameSelectionLength(_entry.GetText()));
            }));
        }
    }
}
