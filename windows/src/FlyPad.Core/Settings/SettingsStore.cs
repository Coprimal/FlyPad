// The settings file: %APPDATA%\FlyPad\settings.json on Windows; the path is given, so tests and the Linux port pass their own.
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlyPad.Core.Bridge;
using FlyPad.Core.Documents;

namespace FlyPad.Core.Settings;

/// <summary>
/// Reads and writes <see cref="AppSettings"/> as one JSON object. Stateless and synchronous. A missing, corrupt or
/// wrong-typed value reads as its default (a corrupt file as all defaults); keys this version does not know are kept on
/// save. Every write is atomic: a crash leaves the old file or the new one.
/// </summary>
public sealed class SettingsStore(string path)
{
    private const string ShowFloatingButtonKey = "showFloatingButton";
    private const string DefaultMarkdownModeKey = "defaultMarkdownMode";
    private const string WordWrapKey = "wordWrap";
    // The macOS app's key.
    private const string AppearanceKey = "AppearanceMode";
    private const string PanelPinnedKey = "panelPinned";
    private const string PanelSizeKey = "panelSize";
    private const string ButtonPlacementsKey = "buttonPlacements";
    private const string ButtonDisplayKey = "buttonDisplay";
    private const string LaunchAtLoginKey = "launchAtLogin";
    private const string AutoCheckUpdatesKey = "autoCheckUpdates";
    private const string HotkeyKey = "hotkey";

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        // Display keys stay readable; the file is never put in a web page.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string SettingsPath => path;

    public AppSettings Load()
    {
        var json = ReadObject() ?? [];
        var defaults = AppSettings.Default;
        return new AppSettings
        {
            ShowFloatingButton = Bool(json, ShowFloatingButtonKey) ?? defaults.ShowFloatingButton,
            DefaultMarkdownMode = Name<EditorMode>(json, DefaultMarkdownModeKey) ?? defaults.DefaultMarkdownMode,
            WordWrap = Bool(json, WordWrapKey) ?? defaults.WordWrap,
            Appearance = Name<AppearanceMode>(json, AppearanceKey) ?? defaults.Appearance,
            PanelPinned = Bool(json, PanelPinnedKey) ?? defaults.PanelPinned,
            PanelSize = PanelSizeOf(json[PanelSizeKey]),
            ButtonPlacements = PlacementsOf(json[ButtonPlacementsKey]),
            ButtonDisplay = String(json[ButtonDisplayKey]),
            LaunchAtLogin = Bool(json, LaunchAtLoginKey) ?? defaults.LaunchAtLogin,
            AutoCheckUpdates = Bool(json, AutoCheckUpdatesKey) ?? defaults.AutoCheckUpdates,
            // A null hotkey is one the user cleared; a missing or unreadable one is the default.
            Hotkey = json.TryGetPropertyValue(HotkeyKey, out var hotkey) && hotkey is null
                ? null
                : HotkeyOf(hotkey) ?? defaults.Hotkey,
        };
    }

    /// <summary>Writes every setting into the file's current object, so keys this version does not know stay.</summary>
    public void Save(AppSettings settings)
    {
        var json = ReadObject() ?? [];
        // Sorted keys for a new file (uppercase first, as an ordinal sort); an existing key keeps its place.
        json[AppearanceKey] = NameOf(settings.Appearance);
        json[AutoCheckUpdatesKey] = settings.AutoCheckUpdates;
        Set(json, ButtonDisplayKey, settings.ButtonDisplay is { } current ? JsonValue.Create(current) : null);
        if (settings.ButtonPlacements.Count > 0)
        {
            // Into the saved object, so an entry this version cannot read stays.
            if (json[ButtonPlacementsKey] is not JsonObject placements) json[ButtonPlacementsKey] = placements = [];
            foreach (var (display, placement) in settings.ButtonPlacements)
            {
                placements[display] = new JsonObject
                {
                    ["edge"] = NameOf(placement.Edge),
                    ["xFraction"] = placement.XFraction,
                    ["yFraction"] = placement.YFraction,
                };
            }
        }
        json[DefaultMarkdownModeKey] = NameOf(settings.DefaultMarkdownMode);
        json[HotkeyKey] = settings.Hotkey is { } hotkey
            ? new JsonObject
            {
                ["alt"] = hotkey.Alt,
                ["ctrl"] = hotkey.Ctrl,
                ["key"] = hotkey.Key,
                ["shift"] = hotkey.Shift,
                ["win"] = hotkey.Win,
            }
            : null;
        json[LaunchAtLoginKey] = settings.LaunchAtLogin;
        json[PanelPinnedKey] = settings.PanelPinned;
        Set(json, PanelSizeKey, settings.PanelSize is { } size
            ? new JsonObject { ["height"] = size.Height, ["width"] = size.Width }
            : null);
        json[ShowFloatingButtonKey] = settings.ShowFloatingButton;
        json[WordWrapKey] = settings.WordWrap;

        var data = Encoding.UTF8.GetBytes(json.ToJsonString(WriteOptions));
        // The temp file goes into the parent folder, which does not exist on first launch.
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } folder) Directory.CreateDirectory(folder);
        HeldFile.Retry(() => SessionStore.WriteAtomic(path, data), move: true);
    }

    /// <summary>The file's object, or null when there is none or it is not a JSON object.</summary>
    private JsonObject? ReadObject()
    {
        try
        {
            // From a stream: that overload skips a BOM.
            using var stream = File.OpenRead(path);
            return JsonNode.Parse(stream, documentOptions: ReadOptions) as JsonObject;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Sets <paramref name="key"/>, or removes it for null (an unset value has no key).</summary>
    private static void Set(JsonObject json, string key, JsonNode? value)
    {
        if (value is null) json.Remove(key);
        else json[key] = value;
    }

    private static bool? Bool(JsonObject json, string key) =>
        json[key] is JsonValue value && value.TryGetValue<bool>(out var result) ? result : null;

    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var result) ? result : null;

    private static string? String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;

    private static T? Name<T>(JsonObject json, string key) where T : struct, Enum
    {
        var name = String(json[key]);
        foreach (var value in Enum.GetValues<T>())
            if (NameOf(value) == name) return value;
        return null;
    }

    private static string NameOf<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static ScreenSize? PanelSizeOf(JsonNode? node) =>
        Number(node?["width"]) is { } width && Number(node?["height"]) is { } height ? new ScreenSize(width, height) : null;

    /// <summary>
    /// The readable entries. An entry from before free placement has no <c>yFraction</c>: its edge is the top or bottom of
    /// the screen.
    /// </summary>
    private static Dictionary<string, ButtonPlacement> PlacementsOf(JsonNode? node)
    {
        var placements = new Dictionary<string, ButtonPlacement>();
        if (node is not JsonObject entries) return placements;
        foreach (var (display, entry) in entries)
        {
            if (entry is not JsonObject || Number(entry["xFraction"]) is not { } x) continue;
            ButtonEdge? edge = String(entry["edge"]) switch
            {
                "top" => ButtonEdge.Top,
                "bottom" => ButtonEdge.Bottom,
                _ => null,
            };
            if (edge is not { } side) continue;
            var y = Number(entry["yFraction"]) ?? (side == ButtonEdge.Top ? 1 : 0);
            placements[display] = new ButtonPlacement(x, y, side);
        }
        return placements;
    }

    private static Hotkey? HotkeyOf(JsonNode? node)
    {
        if (node is not JsonObject || String(node["key"]) is not { Length: > 0 } key) return null;
        bool Flag(string name) => node[name] is JsonValue value && value.TryGetValue<bool>(out var on) && on;
        return new Hotkey(Flag("ctrl"), Flag("shift"), Flag("alt"), Flag("win"), key);
    }
}
