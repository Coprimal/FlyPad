// The app's settings, with the macOS app's keys and defaults (Preferences.swift, Appearance.swift, SettingsTabView.swift).
using FlyPad.Core.Bridge;

namespace FlyPad.Core.Settings;

/// <summary>The theme: follow the system, or force dark or light.</summary>
public enum AppearanceMode { System, Dark, Light }

/// <summary>A global hotkey: its modifiers and a key name (<c>Space</c>, <c>A</c>, <c>F5</c>...), not a virtual-key code.</summary>
public sealed record Hotkey(bool Ctrl, bool Shift, bool Alt, bool Win, string Key)
{
    /// <summary>Ctrl+Shift+Space.</summary>
    public static readonly Hotkey Default = new(Ctrl: true, Shift: true, Alt: false, Win: false, Key: "Space");
}

/// <summary>
/// Every setting, each with its default. Missing or unreadable values in <c>settings.json</c> read as the default (see
/// <see cref="SettingsStore"/>).
/// </summary>
public sealed record AppSettings
{
    public static readonly AppSettings Default = new();

    public bool ShowFloatingButton { get; init; } = true;

    /// <summary>The view a newly opened Markdown file starts in.</summary>
    public EditorMode DefaultMarkdownMode { get; init; } = EditorMode.Wysiwyg;

    /// <summary>Wrap for all Source-mode and code tabs.</summary>
    public bool WordWrap { get; init; } = true;

    public AppearanceMode Appearance { get; init; } = AppearanceMode.Dark;

    /// <summary>Whether the panel stays open on a click outside it.</summary>
    public bool PanelPinned { get; init; }

    /// <summary>The panel's size, saved at the end of a resize; null means <see cref="EdgeSnap.DefaultPanelSize"/>.</summary>
    public ScreenSize? PanelSize { get; init; }

    /// <summary>
    /// The floating button's placement per display key. Written only when the user drops the button (or the panel); an
    /// entry is never removed.
    /// </summary>
    public IReadOnlyDictionary<string, ButtonPlacement> ButtonPlacements { get; init; } = new Dictionary<string, ButtonPlacement>();

    /// <summary>The key of the display the button was last dropped on; null means the primary display.</summary>
    public string? ButtonDisplay { get; init; }

    public bool LaunchAtLogin { get; init; }

    public bool AutoCheckUpdates { get; init; } = true;

    /// <summary>The panel's global hotkey; null when the user cleared it.</summary>
    public Hotkey? Hotkey { get; init; } = Hotkey.Default;

    /// <summary>The saved placement on the display <paramref name="displayKey"/>, or null when none is saved.</summary>
    public ButtonPlacement? ButtonPlacementFor(string displayKey) =>
        ButtonPlacements.TryGetValue(displayKey, out var placement) ? placement : null;

    /// <summary>These settings with <paramref name="placement"/> saved for <paramref name="displayKey"/>, made the button's display.</summary>
    public AppSettings WithButtonPlacement(ButtonPlacement placement, string displayKey) => this with
    {
        ButtonPlacements = new Dictionary<string, ButtonPlacement>(ButtonPlacements) { [displayKey] = placement },
        ButtonDisplay = displayKey,
    };

    // A record compares a dictionary by reference.
    public bool Equals(AppSettings? other) =>
        other is not null && ShowFloatingButton == other.ShowFloatingButton && DefaultMarkdownMode == other.DefaultMarkdownMode
        && WordWrap == other.WordWrap && Appearance == other.Appearance && PanelPinned == other.PanelPinned
        && PanelSize == other.PanelSize && ButtonDisplay == other.ButtonDisplay && LaunchAtLogin == other.LaunchAtLogin
        && AutoCheckUpdates == other.AutoCheckUpdates && Hotkey == other.Hotkey
        && ButtonPlacements.Count == other.ButtonPlacements.Count
        && ButtonPlacements.All(entry => other.ButtonPlacements.TryGetValue(entry.Key, out var placement) && placement == entry.Value);

    public override int GetHashCode() => HashCode.Combine(ShowFloatingButton, DefaultMarkdownMode, WordWrap, Appearance, PanelSize, ButtonDisplay, Hotkey, ButtonPlacements.Count);
}
