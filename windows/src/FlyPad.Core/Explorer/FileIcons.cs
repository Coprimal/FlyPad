// Which colored icon a tree row shows: the icon names of the bundled Material Icon Theme subset, looked up from
// `assets/file-icons/map.json` (mirror of App/Core/FileIcons.swift). No file I/O: the app reads the map and the images.
using System.Text.Json;

namespace FlyPad.Core.Explorer;

/// <summary>
/// The file-type icon lookup. Names compare ignoring case. A file's icon: its exact name (<c>fileNames</c>), else a name
/// prefix rule (".env.*" is "tune", "dockerfile.*" and "containerfile" are "docker"), else its longest compound extension
/// (<c>fileExtensions</c>: for "a.b.d.ts", "b.d.ts", then "d.ts", then "ts"), else <see cref="File"/>. A folder's icon is
/// <see cref="Folder"/>, or <see cref="FolderExpanded"/> when it is open.
/// </summary>
public sealed class FileIcons
{
    /// <summary>The icon names of the name prefix rules (not in map.json).</summary>
    public static readonly IReadOnlyList<string> PrefixRuleIcons = ["tune", "docker"];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly Dictionary<string, string> _fileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fileExtensions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The lookup from map.json's contents. Throws <see cref="JsonException"/> when it is not a valid map.</summary>
    public FileIcons(string mapJson)
    {
        var map = JsonSerializer.Deserialize<Map>(mapJson, Json) ?? throw new JsonException("map.json is null");
        // The first of two keys equal ignoring case wins, as in Swift.
        foreach (var (key, value) in map.FileNames) _fileNames.TryAdd(key, value);
        foreach (var (key, value) in map.FileExtensions) _fileExtensions.TryAdd(key, value);
        File = map.File;
        Folder = map.Folder;
        FolderExpanded = map.FolderExpanded;
    }

    public string File { get; }

    public string Folder { get; }

    public string FolderExpanded { get; }

    /// <summary>Every icon name the lookup can give: an SVG and both PNGs must exist for each.</summary>
    public IReadOnlySet<string> AllIconNames =>
        new HashSet<string>([.. _fileNames.Values, .. _fileExtensions.Values, File, Folder, FolderExpanded, .. PrefixRuleIcons],
            StringComparer.Ordinal);

    /// <summary>The icon name of an entry called <paramref name="name"/> (see the type's rules).</summary>
    public string IconName(string name, bool isDirectory, bool expanded)
    {
        if (isDirectory) return expanded ? FolderExpanded : Folder;
        if (_fileNames.TryGetValue(name, out var icon)) return icon;
        if (name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return "tune";
        if (name.StartsWith("dockerfile.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("containerfile", StringComparison.OrdinalIgnoreCase)) return "docker";
        var parts = name.Split('.');
        for (var start = 1; start < parts.Length; start++)
        {
            var extension = string.Join('.', parts[start..]);
            if (extension.Length > 0 && _fileExtensions.TryGetValue(extension, out icon)) return icon;
        }
        return File;
    }

    private sealed record Map(Dictionary<string, string> FileNames, Dictionary<string, string> FileExtensions, string File,
        string Folder, string FolderExpanded);
}
