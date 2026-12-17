using FlyPad.Panel;
using FlyPad.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace FlyPad;

/// <summary>
/// Starts FlyPad: the WebView2 Runtime check, the settings and the panel window, shown at launch until Phase 6 adds the
/// floating button, the hotkey and the tray. A later launch (Program's single instance) shows the panel and opens the
/// files it names.
/// </summary>
public partial class App : Application
{
    private DispatcherQueue? _dispatcher;
    private SettingsService? _settings;
    private PanelWindow? _panel;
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
        _panel = new PanelWindow(_settings, QuitAsync);
        _panel.Show();
        _panel.OpenFiles(Program.FileArguments(Environment.GetCommandLineArgs().Skip(1)));
    }

    /// <summary>A later launch was redirected here (any thread): show the panel and open its files.</summary>
    internal void OnRelaunched(IReadOnlyList<string> paths) =>
        _dispatcher?.TryEnqueue(() =>
        {
            if (_panel is null || _quitting) return;
            _panel.Show();
            _panel.OpenFiles(paths);
        });

    /// <summary>Quit: the editors' last edits, every pending write and the session, then the settings; never asks.</summary>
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
        _panel.DisposeModel();
        Exit();
    }
}
