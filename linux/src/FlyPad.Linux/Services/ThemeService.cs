// The theme: the Appearance setting through Adw.StyleManager, and the editor page's theme. Mac: App/Appearance.swift.
using FlyPad.Core.Bridge;
using FlyPad.Core.Settings;

namespace FlyPad.Linux.Services;

/// <summary>
/// Sets libadwaita's color scheme from the Appearance setting (System follows the desktop's dark preference, live) and
/// raises <see cref="Changed"/> when the dark flag in force changes, from a setting or from the desktop, so the page's
/// theme follows. GLib main loop only.
/// </summary>
internal sealed class ThemeService
{
    private readonly SettingsService _settings;
    private readonly Adw.StyleManager _style = Adw.StyleManager.GetDefault();
    private bool _dark;

    public ThemeService(SettingsService settings)
    {
        _settings = settings;
        Apply();
        _dark = _style.GetDark();
        settings.Changed += Apply;
        _style.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "dark") Busy("theme notify", Update);
        };
    }

    /// <summary>The page theme in force.</summary>
    public EditorTheme PageTheme() => _style.GetDark() ? EditorTheme.Dark : EditorTheme.Light;

    /// <summary>The page theme changed.</summary>
    public event Action? Changed;

    private void Apply()
    {
        var scheme = _settings.Current.Appearance switch
        {
            AppearanceMode.Dark => Adw.ColorScheme.ForceDark,
            AppearanceMode.Light => Adw.ColorScheme.ForceLight,
            _ => Adw.ColorScheme.Default,
        };
        if (_style.GetColorScheme() != scheme) _style.SetColorScheme(scheme);
    }

    private void Update()
    {
        var dark = _style.GetDark();
        if (dark == _dark) return;
        _dark = dark;
        Log.Event("theme", ("dark", dark));
        Changed?.Invoke();
    }

    private static void Busy(string what, Action action)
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
