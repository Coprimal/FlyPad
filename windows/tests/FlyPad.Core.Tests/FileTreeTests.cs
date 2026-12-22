using FlyPad.Core.Explorer;

namespace FlyPad.Core.Tests;

// The tree never touches the disk: the root is a temp-folder path for this OS, and its child paths are built the same way.
public sealed class FileTreeTests
{
    private static readonly bool Windows = OperatingSystem.IsWindows();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"FlyPadTests-{Guid.NewGuid()}");

    private static FileTree.Entry File(string name) => new(name, IsDirectory: false);

    private static FileTree.Entry Folder(string name) => new(name, IsDirectory: true);

    private string At(params string[] names) => Path.Combine([_root, .. names]);

    [Fact]
    public void FoldersComeFirstWithHiddenEntriesLeftOut()
    {
        var tree = new FileTree(_root, Windows);
        tree.Merge([File("b.md"), Folder(".git"), Folder("src"), File("a.md"), File(".DS_Store"), File("Thumbs.db"),
            File(".editorconfig"), Folder("Docs")], _root);

        // Other dotfiles show.
        Assert.Equal(["Docs", "src", ".editorconfig", "a.md", "b.md"], tree.Rows.Select(row => row.Name));
    }

    [Fact]
    public void NumbersInNamesSortByValue()
    {
        var tree = new FileTree(_root, Windows);
        tree.Merge([File("file10.md"), File("File3.md"), File("file2.md")], _root);

        Assert.Equal(["file2.md", "File3.md", "file10.md"], tree.Rows.Select(row => row.Name));
    }

    [Fact]
    public void RowsShowOnlyExpandedSubtrees()
    {
        var tree = new FileTree(_root, Windows);
        tree.Merge([Folder("a"), Folder("b"), File("c.md")], _root);
        tree.Merge([File("a1.md")], At("a"));
        tree.Merge([File("b1.md")], At("b"));
        tree.Expanded.Add(At("a"));

        Assert.Equal(
            [
                new FileTree.Row(At("a"), "a", 0, IsDirectory: true, Expanded: true),
                new FileTree.Row(At("a", "a1.md"), "a1.md", 1, IsDirectory: false, Expanded: false),
                new FileTree.Row(At("b"), "b", 0, IsDirectory: true, Expanded: false),
                new FileTree.Row(At("c.md"), "c.md", 0, IsDirectory: false, Expanded: false),
            ],
            tree.Rows);
    }

    [Fact]
    public void FilterKeepsTheFoldersAboveMatches()
    {
        var tree = new FileTree(_root, Windows);
        tree.Merge([Folder("a"), Folder("b"), File("readme.md")], _root);
        tree.Merge([File("notes.md"), File("other.md")], At("a"));
        tree.Merge([File("x.md")], At("b"));

        // "a" is collapsed, but its loaded entries are searched (ignoring case) and it is kept above the match.
        Assert.Equal(
            [
                new FileTree.Row(At("a"), "a", 0, IsDirectory: true, Expanded: true),
                new FileTree.Row(At("a", "notes.md"), "notes.md", 1, IsDirectory: false, Expanded: false),
            ],
            tree.Filter("NOTE"));
    }

    [Fact]
    public void MergeKeepsTheStateOfFoldersStillPresentAndDropsVanishedOnes()
    {
        var tree = new FileTree(_root, Windows);
        tree.Merge([Folder("a"), Folder("b")], _root);
        tree.Merge([Folder("deep")], At("a"));
        tree.Merge([File("d.md")], At("a", "deep"));
        tree.Merge([File("b1.md")], At("b"));
        tree.Expanded.UnionWith([At("a"), At("a", "deep"), At("b")]);

        tree.Merge([Folder("a"), File("c.md")], _root);

        Assert.True(tree.Expanded.SetEquals([At("a"), At("a", "deep")]));
        Assert.Equal([File("d.md")], tree.Entries[At("a", "deep")]);
        Assert.False(tree.Entries.ContainsKey(At("b")));
    }

    [Fact]
    public void OnWindowsPathKeysIgnoreCaseAndTakeEitherSeparator()
    {
        // Lexical: a Windows path in Windows mode, on any OS.
        var tree = new FileTree(@"C:\r", windows: true);
        tree.Merge([Folder("a")], @"C:\r");
        tree.Merge([File("x.md")], @"c:/R/A");
        tree.Expanded.Add(@"c:/r/A");

        Assert.Equal(
            [
                new FileTree.Row(@"C:\r\a", "a", 0, IsDirectory: true, Expanded: true),
                new FileTree.Row(@"C:\r\a\x.md", "x.md", 1, IsDirectory: false, Expanded: false),
            ],
            tree.Rows);
    }
}
