// The theme: the Appearance setting, with System following Windows' app mode live. Mac: Appearance.swift.
using FlyPad.Core.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.UI.ViewManagement;

namespace FlyPad.Services;

/// <summary>
/// Resolves the setting to Dark or Light (System asks <see cref="UISettings"/>) and raises <see cref="Changed"/> on the UI
/// thread when the result changes: a settings change, or Windows switching its app mode. UI thread.
/// </summary>
internal sealed class ThemeService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly DispatcherQueue _dispatcher;
    /// <summary>Kept in a field: its event stops when it is collected.</summary>
    private readonly UISettings _system = new();
    private bool _disposed;

    public ThemeService(SettingsService settings, DispatcherQueue dispatcher)
    {
        _settings = settings;
        _dispatcher = dispatcher;
        Resolved = Resolve();
        _settings.Changed += Update;
        _system.ColorValuesChanged += OnSystemChanged;
    }

    /// <summary>The theme in force: always Dark or Light.</summary>
    public AppearanceMode Resolved { get; private set; }

    /// <summary>The theme in force, for a root element.</summary>
    public ElementTheme Element => Resolved == AppearanceMode.Light ? ElementTheme.Light : ElementTheme.Dark;

    public event Action? Changed;

    public void Dispose()
    {
        _disposed = true;
        _settings.Changed -= Update;
        _system.ColorValuesChanged -= OnSystemChanged;
    }

    /// <summary>On a thread-pool thread.</summary>
    private void OnSystemChanged(UISettings sender, object args) => _dispatcher.TryEnqueue(Update);

    private void Update()
    {
        if (_disposed) return;
        AppearanceMode next = Resolve();
        if (next == Resolved) return;
        Resolved = next;
        AppLog.Info($"theme {next}");
        Changed?.Invoke();
    }

    private AppearanceMode Resolve()
    {
        AppearanceMode setting = _settings.Current.Appearance;
        if (setting != AppearanceMode.System) return setting;
        // The usual light test on the system's background colour.
        Windows.UI.Color background = _system.GetColorValue(UIColorType.Background);
        return 5 * background.G + 2 * background.R + background.B > 8 * 128 ? AppearanceMode.Light : AppearanceMode.Dark;
    }
}
