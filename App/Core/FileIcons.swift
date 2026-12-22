// Which colored icon a tree row shows: the icon names of the bundled Material Icon Theme subset, looked up from
// `assets/file-icons/map.json`. Pure Foundation (compiled into the test target): the app loads the map and the images
// (`FileIcons.image(named:)` in ExplorerView.swift).
import Foundation

/// The file-type icon lookup. Names compare ignoring case. A file's icon: its exact name (`fileNames`), else a name
/// prefix rule (".env.*" is "tune", "dockerfile.*" and "containerfile" are "docker"), else its longest compound
/// extension (`fileExtensions`: for "a.b.d.ts", "b.d.ts", then "d.ts", then "ts"), else `file`. A folder's icon is
/// `folder`, or `folderExpanded` when it is open.
struct FileIcons: Sendable {
    /// The icon names of the name prefix rules (not in map.json).
    static let prefixRuleIcons = ["tune", "docker"]

    private let fileNames: [String: String]
    private let fileExtensions: [String: String]
    let file: String
    let folder: String
    let folderExpanded: String

    private struct Map: Decodable {
        var fileNames: [String: String]
        var fileExtensions: [String: String]
        var file: String
        var folder: String
        var folderExpanded: String
    }

    /// The lookup from map.json's contents.
    init(mapJSON: Data) throws {
        let map = try JSONDecoder().decode(Map.self, from: mapJSON)
        fileNames = Dictionary(map.fileNames.map { ($0.key.lowercased(), $0.value) }, uniquingKeysWith: { a, _ in a })
        fileExtensions = Dictionary(map.fileExtensions.map { ($0.key.lowercased(), $0.value) },
                                    uniquingKeysWith: { a, _ in a })
        file = map.file
        folder = map.folder
        folderExpanded = map.folderExpanded
    }

    /// Every icon name the lookup can give: an SVG and both PNGs must exist for each.
    var allIconNames: Set<String> {
        Set(fileNames.values).union(fileExtensions.values).union([file, folder, folderExpanded])
            .union(Self.prefixRuleIcons)
    }

    /// The icon name of an entry called `name` (see the type's rules).
    func iconName(for name: String, isDirectory: Bool, expanded: Bool) -> String {
        if isDirectory { return expanded ? folderExpanded : folder }
        let lower = name.lowercased()
        if let icon = fileNames[lower] { return icon }
        if lower.hasPrefix(".env.") { return "tune" }
        if lower.hasPrefix("dockerfile.") || lower == "containerfile" { return "docker" }
        let parts = lower.split(separator: ".", omittingEmptySubsequences: false)
        for start in parts.indices.dropFirst() {
            let ext = parts[start...].joined(separator: ".")
            if !ext.isEmpty, let icon = fileExtensions[ext] { return icon }
        }
        return file
    }
}
