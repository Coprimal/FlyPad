// The Settings tab's page: General, Editor and Updates groups in the panel's content card. Mac: App/Panel/SettingsTabView.swift.
using FlyPad.Core.Bridge;
using FlyPad.Core.Settings;
using FlyPad.Linux.Core.Desktop;
using FlyPad.Linux.Platform;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Settings;

/// <summary>What the page needs from the app.</summary>
internal sealed record SettingsContext(
    GlobalShortcuts? Shortcuts,
    Func<IDisposable> BeginBusy,
    LaunchTarget? Target,
    UpdateService Updates);

/// <summary>
/// The macOS rows: General (Show the floating button, Global shortcut, Launch at login), Editor (Default Markdown mode, Wrap
/// long lines, Theme), Updates (Automatically check for updates, Check for Updates…, the version). Each change is saved at once
/// through <see cref="SettingsService"/>; the rows follow a change made elsewhere (the toolbar's Wrap). Built once, with the
/// application (the slot is hidden until the Settings tab is active). GLib main loop only.
/// </summary>
internal sealed class SettingsPage
{
    private readonly SettingsService _settings;
    private readonly SettingsContext _context;
    private readonly List<Action> _syncs = [];
    private readonly Adw.SwitchRow _login = Adw.SwitchRow.New();
    private readonly Gtk.Button _check = Gtk.Button.NewWithLabel("Check for Updates\u2026");
    private readonly Gtk.Button _act = Gtk.Button.New();
    private readonly Adw.ActionRow _version = Adw.ActionRow.New();
    private bool _syncing;
    private bool _loginBusy;

    public SettingsPage(Gtk.Box slot, SettingsService settings, SettingsContext context)
    {
        _settings = settings;
        _context = context;

        var page = Gtk.Box.New(Gtk.Orientation.Vertical, 18);
        page.SetMarginTop(12);
        page.SetMarginBottom(12);
        page.SetMarginStart(12);
        page.SetMarginEnd(12);
        page.Append(General());
        page.Append(Editor());
        page.Append(Updates());

        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroller.SetVexpand(true);
        scroller.SetChild(page);
        slot.Append(scroller);

        settings.Changed += Sync;
        // The login entry and the update key state are read when the tab is shown, not while it is hidden.
        slot.OnMap += (_, _) => Safe("settings map", () =>
        {
            _ = SyncLoginAsync();
            RefreshUpdates();
        });
        Sync();
    }

    /// <summary>The update state changed (Phase 9): "Check for Updates…" and its hint follow <see cref="SettingsContext.UpdatesEnabled"/>.</summary>
    public void RefreshUpdates()
    {
        var updates = _context.Updates;
        _check.SetSensitive(updates.CanCheck);
        _version.SetSubtitle(updates.Enabled ? updates.StatusText ?? "" : "Updates are off in this build (no update signing key).");
        var label = updates.ActionLabel;
        _act.SetVisible(label is not null);
        if (label is not null) _act.SetLabel(label);
    }

    // ---- Groups ---------------------------------------------------------------------------------------------------

    private Adw.PreferencesGroup General()
    {
        var group = Adw.PreferencesGroup.New();
        group.SetTitle("General");
        group.Add(Switch("Show the floating button", null, settings => settings.ShowFloatingButton,
            (settings, on) => settings with { ShowFloatingButton = on }));
        group.Add(new ShortcutRow(_context.Shortcuts, _settings, _context.BeginBusy).Widget);
        _login.SetTitle("Launch at login");
        _login.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "active" && !_syncing) Safe("launch at login", () => StartLogin(_login.GetActive()));
        };
        group.Add(_login);
        return group;
    }

    private Adw.PreferencesGroup Editor()
    {
        var group = Adw.PreferencesGroup.New();
        group.SetTitle("Editor");
        group.Add(Choice("Default Markdown mode", settings => settings.DefaultMarkdownMode,
            (settings, mode) => settings with { DefaultMarkdownMode = mode },
            [("WYSIWYG", EditorMode.Wysiwyg), ("Source", EditorMode.Source)]));
        group.Add(Switch("Wrap long lines", "In Source mode and code files.", settings => settings.WordWrap,
            (settings, on) => settings with { WordWrap = on }));
        group.Add(Choice("Theme", settings => settings.Appearance,
            (settings, mode) => settings with { Appearance = mode },
            [("System", AppearanceMode.System), ("Light", AppearanceMode.Light), ("Dark", AppearanceMode.Dark)]));
        return group;
    }

    private Adw.PreferencesGroup Updates()
    {
        var group = Adw.PreferencesGroup.New();
        group.SetTitle("Updates");
        group.Add(Switch("Automatically check for updates", null, settings => settings.AutoCheckUpdates,
            (settings, on) => settings with { AutoCheckUpdates = on }));
        _version.SetTitle($"FlyPad {Program.Version()}");
        _check.SetValign(Gtk.Align.Center);
        _check.OnClicked += (_, _) => Safe("check for updates", _context.Updates.CheckNow);
        _act.SetValign(Gtk.Align.Center);
        _act.AddCssClass("suggested-action");
        _act.OnClicked += (_, _) => Safe("update action", _context.Updates.Act);
        _version.AddSuffix(_act);
        _version.AddSuffix(_check);
        group.Add(_version);
        RefreshUpdates();
        return group;
    }

    // ---- Rows -----------------------------------------------------------------------------------------------------

    private Adw.SwitchRow Switch(string title, string? subtitle, Func<AppSettings, bool> get, Func<AppSettings, bool, AppSettings> set)
    {
        var row = Adw.SwitchRow.New();
        row.SetTitle(title);
        if (subtitle is not null) row.SetSubtitle(subtitle);
        row.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() != "active" || _syncing) return;
            Safe("settings switch", () => _settings.Update(settings => set(settings, row.GetActive())));
        };
        _syncs.Add(() => row.SetActive(get(_settings.Current)));
        return row;
    }

    /// <summary>A row with linked toggle buttons, one per value (the macOS capsule tabs).</summary>
    private Adw.ActionRow Choice<T>(string title, Func<AppSettings, T> get, Func<AppSettings, T, AppSettings> set,
        IReadOnlyList<(string Label, T Value)> options) where T : struct, Enum
    {
        var row = Adw.ActionRow.New();
        row.SetTitle(title);
        var box = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        box.AddCssClass("linked");
        box.SetValign(Gtk.Align.Center);
        Gtk.ToggleButton? first = null;
        var buttons = new List<(Gtk.ToggleButton Button, T Value)>();
        foreach (var (label, value) in options)
        {
            var button = Gtk.ToggleButton.NewWithLabel(label);
            if (first is null) first = button;
            else button.SetGroup(first);
            button.OnToggled += (_, _) =>
            {
                if (_syncing || !button.GetActive()) return;
                Safe("settings choice", () => _settings.Update(settings => set(settings, value)));
            };
            buttons.Add((button, value));
            box.Append(button);
        }
        row.AddSuffix(box);
        _syncs.Add(() =>
        {
            var current = get(_settings.Current);
            foreach (var (button, value) in buttons) button.SetActive(EqualityComparer<T>.Default.Equals(value, current));
        });
        return row;
    }

    // ---- State ----------------------------------------------------------------------------------------------------

    /// <summary>Shows the saved settings in every row without saving them again.</summary>
    private void Sync()
    {
        _syncing = true;
        try
        {
            foreach (var sync in _syncs) sync();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>Reads the autostart entry off the UI thread (the tab is shown at once), then shows it.</summary>
    private async Task SyncLoginAsync()
    {
        bool on;
        try
        {
            on = await Task.Run(LaunchAtLogin.IsEnabled);
        }
        catch (Exception error)
        {
            Log.Event("launch at login unreadable", ("error", error.GetType().Name));
            return;
        }
        // A switch the user flipped meanwhile has its own write in flight.
        if (_loginBusy) return;
        _login.SetSubtitle("");
        SetLoginSwitch(on);
        // The entry is the truth (it can be switched off in the desktop's own settings).
        try
        {
            if (_settings.Current.LaunchAtLogin != on) _settings.Update(settings => settings with { LaunchAtLogin = on });
        }
        catch (Exception error)
        {
            Log.Event("launch at login not saved", ("error", error.GetType().Name));
        }
    }

    private void SetLoginSwitch(bool on)
    {
        if (_login.GetActive() == on) return;
        _syncing = true;
        try
        {
            _login.SetActive(on);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void StartLogin(bool on) => _ = SetLoginAsync(on);

    /// <summary>Writes or removes the autostart entry off the UI thread; the switch is locked meanwhile.</summary>
    private async Task SetLoginAsync(bool on)
    {
        if (_loginBusy) return;
        _loginBusy = true;
        _login.SetSensitive(false);
        var written = false;
        try
        {
            var target = _context.Target;
            await Task.Run(() =>
            {
                if (on)
                {
                    LaunchAtLogin.Enable(target ?? throw new IOException("The path of the FlyPad binary is unknown."));
                }
                else
                {
                    LaunchAtLogin.Disable();
                }
            });
            _login.SetSubtitle("");
            written = true;
        }
        catch (Exception error)
        {
            Log.Event("launch at login failed", ("on", on), ("error", error.GetType().Name));
            _login.SetSubtitle("Could not change the autostart entry.");
            SetLoginSwitch(!on);
        }
        finally
        {
            _loginBusy = false;
            _login.SetSensitive(true);
        }
        if (written) _settings.Update(settings => settings with { LaunchAtLogin = on });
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
