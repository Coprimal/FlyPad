// The Settings tab's content. Mac: App/Panel/SettingsTabView.swift. Every change is saved at once through SettingsService.
using FlyPad.Controls;
using FlyPad.Core.Settings;
using FlyPad.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FlyPad.Settings;

/// <summary>
/// General (launch at login, the floating button, the global hotkey), Editor (default mode, wrap, theme) and Updates
/// (automatic checks, Check for Updates, the version). The controls follow <see cref="SettingsService"/> (it changes from
/// the toolbar too), the Run value (read on each show) and <see cref="UpdateService"/>. UI thread only.
/// </summary>
public sealed partial class SettingsView : UserControl
{
    private static readonly AppearanceMode[] Themes = [AppearanceMode.System, AppearanceMode.Light, AppearanceMode.Dark];

    private readonly SettingsService _settings;
    private readonly UpdateService _updates;
    private readonly Action<bool> _setWrap;
    private readonly ShortcutRecorder _recorder = new();
    /// <summary>The controls are being set from the settings: their events are not the user's.</summary>
    private bool _syncing;
    private HotkeyResult _hotkeyResult = HotkeyResult.None;

    /// <param name="setWrap">Sets "Wrap long lines" through the editor model (the page and the toolbar follow).</param>
    internal SettingsView(SettingsService settings, UpdateService updates, Action<bool> setWrap)
    {
        InitializeComponent();
        _settings = settings;
        _updates = updates;
        _setWrap = setWrap;
        RecorderHost.Content = _recorder;
        AutomationProperties.SetName(_recorder, "Global hotkey");
        HoverTooltip.SetText(_recorder, "Click, then press a shortcut. Backspace clears it, Esc cancels.");
        HoverTooltip.SetText(CheckButton, "Look for a new version of FlyPad");

        LoginToggle.Toggled += (_, _) => OnLoginToggled();
        ButtonToggle.Toggled += (_, _) => Change(s => s with { ShowFloatingButton = ButtonToggle.IsOn });
        WrapToggle.Toggled += (_, _) => OnWrapToggled();
        AutoToggle.Toggled += (_, _) => Change(s => s with { AutoCheckUpdates = AutoToggle.IsOn });
        ModeBar.SelectionChanged += (_, _) => Change(s => s with
        {
            DefaultMarkdownMode = ModeBar.Items.IndexOf(ModeBar.SelectedItem) == 1 ? Core.Bridge.EditorMode.Source : Core.Bridge.EditorMode.Wysiwyg,
        });
        ThemeBar.SelectionChanged += (_, _) =>
        {
            int index = ThemeBar.Items.IndexOf(ThemeBar.SelectedItem);
            if (index >= 0) Change(s => s with { Appearance = Themes[index] });
        };
        _recorder.Recorded += hotkey => _settings.Update(s => s with { Hotkey = hotkey });
        _recorder.RecordingChanged += recording => RecordingChanged?.Invoke(recording);
        CheckButton.Click += (_, _) => _updates.CheckNow();
        InstallButton.Click += (_, _) => UpdateRequested?.Invoke();

        _settings.Changed += Sync;
        _updates.Changed += SyncUpdates;
        Sync();
    }

    /// <summary>The hotkey recorder started (true) or ended (false): the owner keeps the global hotkey off meanwhile.</summary>
    internal event Action<bool>? RecordingChanged;

    /// <summary>"Update to FlyPad X" was clicked.</summary>
    internal event Action? UpdateRequested;

    /// <summary>What registering the hotkey did (the owner calls this after each try): "in use" shows under the row.</summary>
    internal void SetHotkeyResult(HotkeyResult result)
    {
        _hotkeyResult = result;
        SyncHotkeyHint();
    }

    /// <summary>The Settings tab is shown (or the settings changed): the controls show the current values.</summary>
    internal void Sync()
    {
        bool? login = ReadLogin();
        _syncing = true;
        try
        {
            AppSettings s = _settings.Current;
            LoginToggle.IsOn = login ?? false;
            ButtonToggle.IsOn = s.ShowFloatingButton;
            WrapToggle.IsOn = s.WordWrap;
            AutoToggle.IsOn = s.AutoCheckUpdates;
            ModeBar.SelectedItem = ModeBar.Items[s.DefaultMarkdownMode == Core.Bridge.EditorMode.Source ? 1 : 0];
            ThemeBar.SelectedItem = ThemeBar.Items[Math.Max(Array.IndexOf(Themes, s.Appearance), 0)];
            if (!_recorder.IsRecording) _recorder.Hotkey = s.Hotkey;
            SyncHotkeyHint();
            SyncUpdates();
        }
        finally
        {
            _syncing = false;
        }
        // The Run value is the truth; settings.json mirrors it.
        if (login is { } on && on != _settings.Current.LaunchAtLogin) _settings.Update(s => s with { LaunchAtLogin = on });
    }

    private void Change(Func<AppSettings, AppSettings> change)
    {
        if (!_syncing) _settings.Update(change);
    }

    private void OnWrapToggled()
    {
        if (!_syncing) _setWrap(WrapToggle.IsOn);
    }

    private void OnLoginToggled()
    {
        if (_syncing) return;
        bool enable = LoginToggle.IsOn;
        try
        {
            LaunchAtLogin.SetEnabled(enable);
            ShowLoginNote(null);
        }
        catch (Exception error) when (IsRegistryError(error))
        {
            AppLog.Info($"launch at login not {(enable ? "enabled" : "disabled")}: {error.GetType().Name}");
            _syncing = true;
            LoginToggle.IsOn = !enable;
            _syncing = false;
            ShowLoginNote($"Could not {(enable ? "enable" : "disable")} launch at login.");
            return;
        }
        AppLog.Info($"launch at login {(enable ? "on" : "off")}");
        _settings.Update(s => s with { LaunchAtLogin = enable });
    }

    /// <summary>Whether the Run value starts this copy; null when the registry cannot be read (the note says so).</summary>
    private bool? ReadLogin()
    {
        try
        {
            bool on = LaunchAtLogin.IsEnabled();
            ShowLoginNote(null);
            return on;
        }
        catch (Exception error) when (IsRegistryError(error))
        {
            AppLog.Info($"launch at login not read: {error.GetType().Name}");
            ShowLoginNote("Could not read launch at login.");
            return null;
        }
    }

    private void ShowLoginNote(string? note)
    {
        LoginHint.Text = note ?? "";
        LoginHint.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool IsRegistryError(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException;

    private void SyncHotkeyHint()
    {
        string? text = _settings.Current.Hotkey is null ? null : _hotkeyResult switch
        {
            HotkeyResult.InUse => "This shortcut is in use by another app. Record another one.",
            HotkeyResult.Invalid => "This shortcut could not be registered. Record another one.",
            _ => null,
        };
        HotkeyHint.Text = text ?? "";
        HotkeyHint.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncUpdates()
    {
        VersionText.Text = $"FlyPad {typeof(SettingsView).Assembly.GetName().Version?.ToString(3) ?? "?"}";
        string? status = _updates.StatusText;
        UpdateStatus.Text = status ?? "";
        UpdateStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        CheckButton.IsEnabled = _updates.CanCheck;
        string? pending = _updates.PendingVersion;
        InstallButton.Visibility = _updates.State == UpdateState.Ready && pending is not null ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.Content = pending is null ? "" : $"Update to FlyPad {pending}";
    }
}
