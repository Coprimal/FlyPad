// The tab shortcuts: a capture-phase key controller on the panel window, so they run ahead of WebKit while the editor has the
// keyboard (the Windows host forwards them from a page shim instead). Only Ctrl+T, Ctrl+Shift+T, Ctrl+W, Ctrl+S, Ctrl+Tab,
// Ctrl+Shift+Tab, Ctrl+1..9, Alt+Z, Ctrl+Shift+E, Ctrl+Shift+F and Ctrl+Shift+O are taken (FlyPad.Linux.Core.Panel.ShortcutKeys);
// every editing key (Ctrl+B and Ctrl+F included) stays with the page.
// Esc is not here: the page's "escape" message and PanelWindow's own Escape controller hide the panel. A key controller (not a
// Gtk.ShortcutController) gives the hardware keycode that the layout rules need (AZERTY digits, Tab).
using FlyPad.Linux.Core.Panel;
using FlyPad.Linux.Documents;
using FlyPad.Linux.Float;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

internal sealed class Shortcuts
{
    private readonly DocumentsController _docs;
    private readonly PanelController _controller;
    /// <summary>The physical keys held down: a press of one already held is an auto-repeat.</summary>
    private readonly HashSet<uint> _held = [];

    public Shortcuts(PanelWindow panel, DocumentsController docs, PanelController controller)
    {
        _docs = docs;
        _controller = controller;
        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (_, args) => OnPressed(args.Keyval, args.Keycode, args.State);
        keys.OnKeyReleased += (_, args) => _held.Remove(args.Keycode);
        panel.Window.AddController(keys);
        panel.Window.OnNotify += (_, args) =>
        {
            // A release that went to another window is never seen: start clean when the panel changes focus.
            if (args.Pspec.GetName() == "is-active") _held.Clear();
        };
    }

    private bool OnPressed(uint keyval, uint keycode, Gdk.ModifierType state)
    {
        var repeat = !_held.Add(keycode);
        var ctrl = state.HasFlag(Gdk.ModifierType.ControlMask);
        var shift = state.HasFlag(Gdk.ModifierType.ShiftMask);
        var alt = state.HasFlag(Gdk.ModifierType.AltMask);
        var super = state.HasFlag(Gdk.ModifierType.SuperMask) || state.HasFlag(Gdk.ModifierType.MetaMask);
        if (ShortcutKeys.Match(keyval, keycode, ctrl, shift, alt, super) is not { } key) return false;
        // While a tab is renamed the tab shortcuts are swallowed and every other key goes to the field.
        if (_docs.RenamingId is not null) return true;
        // A popover, dialog or portal request of FlyPad's own is open: it has the keyboard.
        if (_controller.IsBusy) return false;
        // T, W, S, Z, E, F and O are one-shot: a held key repeats without opening or closing a tab (or toggling) each time.
        if (repeat && key is "t" or "w" or "s" or "z" or "e" or "f" or "o") return true;
        try
        {
            return _docs.HandleShortcut(key, ctrl, shift, alt);
        }
        catch (Exception error)
        {
            Log.Event("shortcut failed", ("key", key), ("error", error.GetType().Name));
            return true;
        }
    }
}
