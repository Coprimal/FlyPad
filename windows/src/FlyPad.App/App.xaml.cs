using FlyPad.Core.Settings;
using FlyPad.Float;
using FlyPad.Panel;
using FlyPad.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace FlyPad;

/// <summary>
/// Starts FlyPad: the WebView2 Runtime check, the settings, the panel (hidden until asked for), the floating button, the
/// global hotkey and the tray icon. The panel shows at launch only when the command line names files. A later launch
/// (Program's single instance) shows the panel and opens the files it names.
/// </summary>
public partial class App : Application
{
    private DispatcherQueue? _dispatcher;
    private SettingsService? _settings;
    private ThemeService? _theme;
    private UpdateService? _updates;
    private PanelWindow? _panel;
    private FloatingButtonWindow? _button;
    private PanelController? _controller;
    private HotkeyService? _hotkeys;
    private TrayIcon? _tray;
    private Hotkey? _hotkey;
    /// <summary>The Settings recorder is recording: the global hotkey stays off until it ends.</summary>
    private bool _recordingHotkey;
    private bool _quitting;

    public App()
    {
        InitializeComponent();
        // Type and stack only: an exception's message can hold a document's path.
        UnhandledException += (_, e) => AppLog.Info($"unhandled: {e.Exception.GetType().Name}\n{e.Exception.StackTrace}");
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
#if DEBUG
        // `FlyPad.exe --spike <seconds>`: the Phase 2 spike harness runs instead of the app and exits at the cap.
        if (FlyPad.Debug.Spike.TryStart(Exit)) return;
#endif
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        AppLog.Info($"launched version={typeof(App).Assembly.GetName().Version}");
        if (!WebView2Runtime.IsAvailable())
        {
            WebView2Runtime.ShowMissingWindow();
            return;
        }
        _settings = new SettingsService(AppPaths.SettingsFile);
        _theme = new ThemeService(_settings, _dispatcher);
        _updates = new UpdateService(_settings, _dispatcher);
        _panel = new PanelWindow(_settings, _theme, _updates);
        _button = new FloatingButtonWindow(_settings, _dispatcher);
        _controller = new PanelController(_panel, _button, _settings, _dispatcher);
        _button.AboutRequested += ShowAbout;
        _button.QuitRequested += Quit;
        _button.IsHidden = !_settings.Current.ShowFloatingButton;
        _button.Show();
        StartHotkey();
        StartTray();
        _settings.Changed += SettingsChanged;
        _panel.SettingsPage.RecordingChanged += HotkeyRecording;
        _panel.UpdateRequested += _updates.ApplyAndRestart;
        _updates.Changed += UpdatesChanged;
        _updates.ExitRequested += Quit;
        _theme.Changed += () => AboutWindow.Retheme(_theme.Resolved);
        _updates.Start();

        IReadOnlyList<string> files = Program.FileArguments(Environment.GetCommandLineArgs().Skip(1));
        if (files.Count == 0) return;
        _controller.Show();
        _panel.OpenFiles(files);
    }

    /// <summary>A later launch was redirected here (any thread): show the panel and open its files.</summary>
    internal void OnRelaunched(IReadOnlyList<string> paths) =>
        _dispatcher?.TryEnqueue(() =>
        {
            if (_panel is null || _controller is null || _quitting) return;
            _controller.Show();
            _panel.OpenFiles(paths);
        });

    private void StartHotkey()
    {
        try
        {
            _hotkeys = new HotkeyService();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            AppLog.Info($"hotkey window failed: {error.NativeErrorCode}");
            return;
        }
        _hotkeys.Pressed += () => _dispatcher?.TryEnqueue(() => _controller?.Toggle());
        ApplyHotkey();
    }

    /// <summary>Registers the setting's hotkey; Settings shows "in use" when another app has it.</summary>
    private void ApplyHotkey()
    {
        if (_hotkeys is null || _settings is null) return;
        _hotkey = _settings.Current.Hotkey;
        _panel?.SettingsPage.SetHotkeyResult(_hotkeys.Register(_hotkey));
    }

    /// <summary>The recorder needs the hotkey's keys while it records; the setting registers again when it ends.</summary>
    private void HotkeyRecording(bool recording)
    {
        _recordingHotkey = recording;
        if (recording) _hotkeys?.Suspend();
        else ApplyHotkey();
    }

    /// <summary>The Update button and the tray follow the update service.</summary>
    private void UpdatesChanged()
    {
        _panel?.ShowUpdate(_updates?.State == UpdateState.Ready ? _updates.PendingVersion : null);
    }

    private void StartTray()
    {
        try
        {
            _tray = new TrayIcon(_dispatcher!);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            AppLog.Info($"tray window failed: {error.NativeErrorCode}");
            return;
        }
        if (_controller is not null) _controller.IsOnTrayIcon = _tray.Contains;
        _tray.Clicked += () => _controller?.ToggleFromTray();
        _tray.ToggleRequested += () => _controller?.Toggle();
        _tray.NewTabRequested += () => _controller?.NewTab();
        _tray.SettingsRequested += () => _controller?.ShowSettings();
        _tray.AboutRequested += ShowAbout;
        _tray.CanCheckForUpdates = () => _updates?.CanCheck == true;
        _tray.PendingUpdate = () => _updates?.State == UpdateState.Ready ? _updates.PendingVersion : null;
        // The result shows in the Settings tab: open it so the click has a visible answer.
        _tray.CheckForUpdatesRequested += () =>
        {
            _controller?.ShowSettings();
            _updates?.CheckNow();
        };
        _tray.UpdateRequested += () => _updates?.ApplyAndRestart();
        _tray.QuitRequested += Quit;
    }

    /// <summary>The button follows "Show floating button"; the hotkey is registered again when it changed.</summary>
    private void SettingsChanged()
    {
        if (_settings is null) return;
        if (_button is not null) _button.IsHidden = !_settings.Current.ShowFloatingButton;
        if (!_recordingHotkey && _settings.Current.Hotkey != _hotkey) ApplyHotkey();
    }

    private void ShowAbout() => AboutWindow.ShowOrActivate(_theme?.Resolved ?? AppearanceMode.Dark);

    private void Quit() => _ = QuitAsync();

    /// <summary>
    /// Quit: the editors' last edits, every pending write and the session, then the settings; never asks. The tray icon,
    /// the hotkey, the hook and the button go before the exit.
    /// </summary>
    private async Task QuitAsync()
    {
        if (_quitting || _panel is null) return;
        _quitting = true;
        AppLog.Info("quit");
        try
        {
            await _panel.FlushForQuitAsync();
            if (_settings is not null) await _settings.WhenWritten();
        }
        catch (Exception error)
        {
            AppLog.Info($"quit flush failed: {error.GetType().Name}");
        }
        _tray?.Dispose();
        _updates?.Dispose();
        _theme?.Dispose();
        _hotkeys?.Dispose();
        _controller?.Dispose();
        _button?.Dispose();
        _panel.DisposeModel();
        Exit();
    }
}
