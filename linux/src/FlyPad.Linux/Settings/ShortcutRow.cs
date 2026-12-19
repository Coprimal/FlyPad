// The "Global shortcut" row of Settings. Mac: the KeyboardShortcuts recorder in App/Panel/SettingsTabView.swift.
using FlyPad.Linux.Platform;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Settings;

/// <summary>
/// Shows the bound trigger (the portal's own text) and "Change…": the portal's shortcut editor (<c>ConfigureShortcuts</c>)
/// when it answers, else a new bind (which asks again when the shortcut is not granted). With no GlobalShortcuts portal it
/// shows how to bind a custom desktop shortcut to <c>flypad --toggle</c>, with a Copy button. Follows
/// <see cref="GlobalShortcuts.StatusChanged"/>. GLib main loop only.
/// </summary>
internal sealed class ShortcutRow
{
    /// <summary>The command a custom desktop shortcut runs when there is no portal.</summary>
    public const string ToggleCommand = "flypad --toggle";

    private const string AppId = "com.math2it.flypad";

    private readonly GlobalShortcuts? _shortcuts;
    private readonly SettingsService _settings;
    private readonly Func<IDisposable> _beginBusy;
    private readonly Adw.ActionRow _row = Adw.ActionRow.New();
    private readonly Gtk.Label _trigger = Gtk.Label.New("");
    private readonly Gtk.Button _change = Gtk.Button.NewWithLabel("Change\u2026");
    private readonly Gtk.Box _fallback = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
    private bool _changing;

    /// <param name="shortcuts">The portal service; null when the hotkey is off for this run (Debug --no-hotkey).</param>
    public ShortcutRow(GlobalShortcuts? shortcuts, SettingsService settings, Func<IDisposable> beginBusy)
    {
        _shortcuts = shortcuts;
        _settings = settings;
        _beginBusy = beginBusy;
        _row.SetTitle("Global shortcut");
        _trigger.AddCssClass("dim-label");
        _trigger.SetValign(Gtk.Align.Center);
        _change.SetValign(Gtk.Align.Center);
        _change.OnClicked += (_, _) => Safe("shortcut change", () => _ = ChangeAsync());

        var command = Gtk.Label.New(ToggleCommand);
        command.AddCssClass("monospace");
        command.SetSelectable(true);
        command.SetValign(Gtk.Align.Center);
        var copy = Gtk.Button.NewWithLabel("Copy");
        copy.SetValign(Gtk.Align.Center);
        copy.OnClicked += (_, _) => Safe("shortcut copy", () => ShellActions.CopyText(ToggleCommand));
        _fallback.Append(command);
        _fallback.Append(copy);

        _row.AddSuffix(_trigger);
        _row.AddSuffix(_fallback);
        _row.AddSuffix(_change);
        if (shortcuts is not null) shortcuts.StatusChanged += Update;
        Update();
    }

    public Gtk.Widget Widget => _row;

    private void Update()
    {
        var state = _shortcuts?.Status ?? new ShortcutStatus(ShortcutState.Off);
        var (subtitle, trigger) = state.State switch
        {
            ShortcutState.Bound => ("Shows or hides the panel.", state.Trigger ?? ""),
            ShortcutState.Starting => ("Waiting for the system\u2026", ""),
            ShortcutState.Refused => ("The shortcut was not set. Choose Change\u2026 to try again.", ""),
            ShortcutState.Failed => ("The shortcut service did not answer. Choose Change\u2026 to try again.", ""),
            ShortcutState.Unsupported => ("This key cannot be used as a global shortcut.", ""),
            ShortcutState.Unavailable => ("This desktop has no global shortcut service. Add a custom keyboard shortcut in your system settings that runs:", ""),
            _ => (_shortcuts is null ? "Off in this run." : "Off.", ""),
        };
        _row.SetSubtitle(subtitle);
        _trigger.SetText(trigger);
        _trigger.SetVisible(trigger.Length > 0);
        _fallback.SetVisible(state.State == ShortcutState.Unavailable);
        _change.SetVisible(_shortcuts is not null && state.State is not (ShortcutState.Unavailable or ShortcutState.Off or ShortcutState.Unsupported));
        _change.SetSensitive(!_changing);
    }

    private async Task ChangeAsync()
    {
        if (_shortcuts is null || _changing) return;
        _changing = true;
        Update();
        // GNOME's dialog takes the focus from the panel: keep it open until the attempt ends.
        using var busy = _beginBusy();
        try
        {
            var bound = _shortcuts.Status.State == ShortcutState.Bound;
            var edited = bound && await _shortcuts.ConfigureAsync();
            // GNOME 50's portal has no ConfigureShortcuts, and binding again keeps the stored trigger: its own settings page edits it.
            if (!edited && bound && OpenSystemSettings()) return;
            if (!edited) await _shortcuts.ApplyAsync(_settings.Current.Hotkey);
        }
        catch (Exception error)
        {
            Log.Event("shortcut change failed", ("error", error.GetType().Name));
        }
        finally
        {
            _changing = false;
            Update();
        }
    }

    /// <summary>GNOME Settings on this app's page (Global Shortcuts is there). False when it cannot be started.</summary>
    private static bool OpenSystemSettings()
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo("gnome-control-center") { UseShellExecute = false };
            info.ArgumentList.Add("applications");
            info.ArgumentList.Add(AppId);
            using var process = System.Diagnostics.Process.Start(info);
            return process is not null;
        }
        catch (Exception error)
        {
            Log.Event("system settings not started", ("error", error.GetType().Name));
            return false;
        }
    }

    private static void Safe(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            Log.Event($"{what} failed", ("error", error.GetType().Name));
        }
    }
}
