import Foundation
import Testing

@Suite struct FileIconsTests {
    /// The repo's `assets/file-icons` (the tests read the committed files).
    private let folder = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
        .deletingLastPathComponent().appendingPathComponent("assets/file-icons")

    @Test func lookupPrecedenceAndEveryNamedIconExists() throws {
        let icons = try FileIcons(mapJSON: Data(contentsOf: folder.appendingPathComponent("map.json")))
        func icon(_ name: String) -> String { icons.iconName(for: name, isDirectory: false, expanded: false) }

        // The exact name beats the extension ("package.json" is not "json"), ignoring case.
        #expect(icon("package.json") == "nodejs")
        #expect(icon("README.MD") == "readme")
        #expect(icon("notes.MD") == "markdown")
        // The prefix rules in code.
        #expect(icon(".env.foo") == "tune")
        #expect(icon("Dockerfile.dev") == "docker")
        #expect(icon("Containerfile") == "docker")
        // The longest compound extension wins: "b.d.ts" is unknown, "d.ts" beats "ts".
        #expect(icon("a.b.d.ts") == "typescript-def")
        #expect(icon("a.ts") == "typescript")
        // No known name or extension: the plain file.
        #expect(icon("unknown.xyz") == "file")
        #expect(icon("noext") == "file")
        #expect(icon("trailing.") == "file")
        // Folders never use the name: closed or open.
        #expect(icons.iconName(for: "src.ts", isDirectory: true, expanded: false) == "folder")
        #expect(icons.iconName(for: "src.ts", isDirectory: true, expanded: true) == "folder-open")

        // The shared contract: every icon the lookup can give exists as an SVG and both PNGs.
        let fileManager = FileManager.default
        for name in icons.allIconNames.sorted() {
            for file in ["svg/\(name).svg", "png/\(name).png", "png/\(name)@2x.png"] {
                #expect(fileManager.fileExists(atPath: folder.appendingPathComponent(file).path), "missing \(file)")
            }
        }
    }
}
