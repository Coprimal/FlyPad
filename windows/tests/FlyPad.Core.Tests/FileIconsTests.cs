using System.Runtime.CompilerServices;
using FlyPad.Core.Explorer;

namespace FlyPad.Core.Tests;

public class FileIconsTests
{
    [Fact]
    public void LookupPrecedenceAndEveryNamedIconExists()
    {
        var folder = IconsFolder();
        var icons = new FileIcons(File.ReadAllText(Path.Combine(folder, "map.json")));
        string Icon(string name) => icons.IconName(name, isDirectory: false, expanded: false);

        // The exact name beats the extension ("package.json" is not "json"), ignoring case.
        Assert.Equal("nodejs", Icon("package.json"));
        Assert.Equal("readme", Icon("README.MD"));
        Assert.Equal("markdown", Icon("notes.MD"));
        // The prefix rules in code.
        Assert.Equal("tune", Icon(".env.foo"));
        Assert.Equal("docker", Icon("Dockerfile.dev"));
        Assert.Equal("docker", Icon("Containerfile"));
        // The longest compound extension wins: "b.d.ts" is unknown, "d.ts" beats "ts".
        Assert.Equal("typescript-def", Icon("a.b.d.ts"));
        Assert.Equal("typescript", Icon("a.ts"));
        // No known name or extension: the plain file.
        Assert.Equal("file", Icon("unknown.xyz"));
        Assert.Equal("file", Icon("noext"));
        Assert.Equal("file", Icon("trailing."));
        // Folders never use the name: closed or open.
        Assert.Equal("folder", icons.IconName("src.ts", isDirectory: true, expanded: false));
        Assert.Equal("folder-open", icons.IconName("src.ts", isDirectory: true, expanded: true));

        // The shared contract: every icon the lookup can give exists as an SVG and both PNGs.
        foreach (var name in icons.AllIconNames.Order(StringComparer.Ordinal))
            foreach (var file in new[] { $"svg/{name}.svg", $"png/{name}.png", $"png/{name}@2x.png" })
                Assert.True(File.Exists(Path.Combine(folder, file)), $"missing {file}");
    }

    /// <summary>The repo's assets/file-icons (the test reads the committed files), found from this source file's path.</summary>
    private static string IconsFolder([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "assets", "file-icons"));
}
