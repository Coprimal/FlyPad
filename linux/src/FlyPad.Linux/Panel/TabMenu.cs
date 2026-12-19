// A tab's actions: its right-click menu and the toolbar's More menu for the active tab. Mac: TabMenu in App/Panel/TabBarView.swift.
using FlyPad.Core;
using FlyPad.Core.Documents;
using FlyPad.Linux.Core.Panel;
using FlyPad.Linux.Documents;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

/// <summary>
/// One action group ("tab", each action takes the tab's id as its parameter) shared by every menu that shows a tab's
/// actions, and the one reusable context popover. Disabled entries point at the always-disabled "tab.disabled" action.
/// </summary>
internal sealed class TabMenu
{
    public const string GroupName = "tab";
    private const string Disabled = "disabled";

    private readonly DocumentsController _docs;
    private readonly Func<IDisposable> _beginBusy;
    private readonly Gio.SimpleActionGroup _actions = Gio.SimpleActionGroup.New();
    private Gtk.PopoverMenu? _popover;

    public TabMenu(DocumentsController docs, Func<IDisposable> beginBusy)
    {
        _docs = docs;
        _beginBusy = beginBusy;
        Add(TabMenuAction.Rename, id =>
        {
            // After the menu closed: it gives the keyboard back to where it was, and a rename field that has the focus loses it.
            Ui.Post(() => _docs.BeginRename(id));
        });
        Add(TabMenuAction.Save, _docs.SaveAs);
        Add(TabMenuAction.SaveAs, _docs.SaveAs);
        Add(TabMenuAction.TogglePin, id =>
        {
            if (_docs.Store.Find(id) is { } document) _docs.SetPinned(id, !document.Pinned);
        });
        Add(TabMenuAction.CopyPath, _docs.CopyPath);
        Add(TabMenuAction.CopyRelativePath, _docs.CopyRelativePath);
        Add(TabMenuAction.ShowInFiles, _docs.ShowInFiles);
        Add(TabMenuAction.Close, _docs.Close);
        Add(TabMenuAction.CloseOthers, _docs.CloseOthers);
        var disabled = Gio.SimpleAction.New(Disabled, GLib.VariantType.New("s"));
        disabled.SetEnabled(false);
        _actions.AddAction(disabled);
    }

    /// <summary>Makes the "tab.*" actions reachable from <paramref name="widget"/> and its children.</summary>
    public void AttachTo(Gtk.Widget widget) => widget.InsertActionGroup(GroupName, _actions);

    /// <summary>The menu for the tab; the entries are TabMenuModel's, in sections between the separators.</summary>
    public Gio.Menu Build(Document document) => Build(document, Entries(document));

    public IReadOnlyList<TabMenuEntry> Entries(Document document) =>
        TabMenuModel.Build(document, TabStore.EditorKind(document) is not null, _docs.CanCloseOthers(document.Id));

    public static Gio.Menu Build(Document document, IReadOnlyList<TabMenuEntry> entries)
    {
        var menu = Gio.Menu.New();
        Fill(menu, DocumentsController.TabId(document.Id), entries);
        return menu;
    }

    /// <summary>The target of the toolbar's More menu: whichever tab is active when the item is chosen. That menu keeps one model
    /// that changes only with its entries; rebuilding it for every tab switch kept memory for each one (soak, task 12.3).</summary>
    public const string ActiveTab = "active";

    /// <summary>Appends the entries' sections to <paramref name="menu"/>, their actions aimed at <paramref name="target"/> (a tab id or <see cref="ActiveTab"/>).</summary>
    public static void Fill(Gio.Menu menu, string target, IReadOnlyList<TabMenuEntry> entries)
    {
        var section = Gio.Menu.New();
        void Flush()
        {
            if (section.GetNItems() == 0) return;
            menu.AppendSection(null, section);
            section = Gio.Menu.New();
        }
        foreach (var entry in entries)
        {
            if (entry.Action is not { } action)
            {
                Flush();
                continue;
            }
            var item = Gio.MenuItem.New(entry.Label, null);
            item.SetActionAndTargetValue($"{GroupName}.{(entry.Enabled ? Name(action) : Disabled)}", GLib.Variant.NewString(target));
            section.AppendItem(item);
        }
        Flush();
    }

    /// <summary>Opens the context menu for <paramref name="document"/> at (<paramref name="x"/>, <paramref name="y"/>) in <paramref name="anchor"/>.</summary>
    public void PopupAt(Gtk.Widget anchor, Document document, double x, double y)
    {
        if (_popover is null)
        {
            _popover = Gtk.PopoverMenu.NewFromModel(null);
            _popover.SetHasArrow(false);
            // On the popover itself: it is parented to a capsule, and the lookup through the parents did not reach the group (every item was disabled).
            _popover.InsertActionGroup(GroupName, _actions);
            _popover.SetHalign(Gtk.Align.Start);
            Busy.Track(_popover, _beginBusy);
        }
        else
        {
            _popover.Popdown();
            _popover.Unparent();
        }
        _popover.SetParent(anchor);
        _popover.SetMenuModel(Build(document));
        _popover.SetPointingTo(new Gdk.Rectangle { X = (int)x, Y = (int)y, Width = 1, Height = 1 });
        _popover.Popup();
    }

    private static string Name(TabMenuAction action) => action switch
    {
        TabMenuAction.Rename => "rename",
        TabMenuAction.Save => "save",
        TabMenuAction.SaveAs => "saveas",
        TabMenuAction.TogglePin => "pin",
        TabMenuAction.CopyPath => "copypath",
        TabMenuAction.CopyRelativePath => "copyrelative",
        TabMenuAction.ShowInFiles => "showinfiles",
        TabMenuAction.Close => "close",
        _ => "closeothers",
    };

    private void Add(TabMenuAction action, Action<Guid> run)
    {
        var simple = Gio.SimpleAction.New(Name(action), GLib.VariantType.New("s"));
        simple.OnActivate += (_, args) => Busy.Safe("tab menu action", () =>
        {
            if (args.Parameter?.GetString(out nuint _) is not { } text) return;
            if (text == ActiveTab && _docs.Store.ActiveId is { } active) run(active);
            else if (Guid.TryParse(text, out var id)) run(id);
        });
        _actions.AddAction(simple);
    }
}
