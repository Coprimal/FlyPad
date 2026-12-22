#if DEBUG
using System.Globalization;
using FlyPad.Core.Explorer;

namespace FlyPad.Linux;

/// <summary>
/// The Debug options. Each also has an environment variable, because the test VM's unit starts the binary without
/// arguments (<c>vm-deploy.sh --env</c>): FLYPAD_DATA_DIR, FLYPAD_OPEN_PANEL=1, FLYPAD_IDLE_RELEASE_SECONDS,
/// FLYPAD_NO_HOTKEY=1, FLYPAD_SHOW_WITHOUT_FOCUS=1. Only the first command line (the primary's) sets them.
/// </summary>
internal sealed record DebugOptions(string? DataDirectory, bool OpenPanel, int? IdleReleaseSeconds, bool NoHotkey, bool ShowWithoutFocus)
{
    public static readonly DebugOptions None = new(null, false, null, false, false);

    public static DebugOptions Parse(string[] args)
    {
        string? Value(string option)
        {
            var at = Array.IndexOf(args, option);
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        }

        bool Flag(string option, string variable) =>
            args.Contains(option) || Environment.GetEnvironmentVariable(variable) == "1";

        var directory = Value("--data-dir") ?? Environment.GetEnvironmentVariable("FLYPAD_DATA_DIR");
        var seconds = Value("--idle-release-seconds") ?? Environment.GetEnvironmentVariable("FLYPAD_IDLE_RELEASE_SECONDS");
        return new DebugOptions(
            string.IsNullOrEmpty(directory) ? null : Path.GetFullPath(directory),
            Flag("--open-panel", "FLYPAD_OPEN_PANEL"),
            int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : null,
            Flag("--no-hotkey", "FLYPAD_NO_HOTKEY"),
            Flag("--show-without-focus", "FLYPAD_SHOW_WITHOUT_FOCUS"));
    }
}

/// <summary>
/// DEBUGCMD: <c>flypad --debug "&lt;cmd&gt;[\n&lt;cmd&gt;...]" [--wait]</c>, forwarded to the primary instance through the
/// GApplication remote command line. The batch separator is a real newline or the two characters backslash and n. With
/// <c>--wait</c> the process exits when the batch is done: 0, 3 when a command timed out (1 when one failed). Commands:
/// show, hide, toggle, newTab, selectTab i, closeTab i, insert text, mode, open path, gc, quit; settings; fakeUpdate v and
/// clearUpdate belong to a later phase (logged, not failed). Explorer: <c>openFolder path</c> (absolute, spaces kept) and
/// <c>closeFolder</c> act at once; <c>sidebar on|off|toggle</c> goes through the Explorer's own toggle (the panel re-places);
/// <c>treeClick relpath</c> and <c>treeDoubleClick relpath</c> (relative to the open folder, "/" separators) wait up to
/// <see cref="RowTimeout"/> per level for the row, expanding the folders above it, log <c>debug treeClick</c> right before
/// the click (the start of click, placeholder, content), then return once the tab is shown and a replaced preview was
/// flushed; <c>explorerState</c> logs one <c>debug explorerState</c> line. Debug builds only, so paths are logged here.
/// </summary>
internal static class DebugHooks
{
    /// <summary>How long a tree row may take to show (per folder level): the batch's command timeout is 10 s.</summary>
    private static readonly TimeSpan RowTimeout = TimeSpan.FromSeconds(3);

    public static bool Wait(string[] args) => args.Contains("--wait");

    public static IReadOnlyList<string>? Batch(string[] args)
    {
        var at = Array.IndexOf(args, "--debug");
        if (at < 0 || at + 1 >= args.Length) return null;
        return args[at + 1].Replace("\\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static async Task RunAsync(App app, string line)
    {
        var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
        var argument = parts.Length > 1 ? parts[1] : "";
        // Only the command name is logged: arguments can be user text (insert) or paths.
        Log.Event("debug command", ("name", parts[0]));
        switch (parts[0])
        {
            case "show":
                app.Controller.Show();
                await app.WhenShownAsync();
                break;
            case "hide":
                app.Controller.Hide();
                break;
            case "toggle":
                app.Controller.Toggle();
                await app.WhenShownAsync();
                break;
            case "newTab":
                await app.NewTabAsync();
                break;
            case "selectTab":
                await app.SelectTabAsync(Index(argument));
                break;
            case "closeTab":
                await app.CloseTabAsync(Index(argument));
                break;
            case "insert":
                if (!await app.InsertAsync(argument)) throw new InvalidOperationException("insert needs a live editor");
                break;
            case "mode":
                await app.ToggleModeAsync();
                break;
            case "open":
                await app.OpenFileAsync(argument);
                break;
            case "settings":
                app.OpenSettings();
                await app.WhenShownAsync();
                break;
            case "fakeUpdate" or "clearUpdate":
                Log.Event("debug command not available yet", ("name", parts[0]));
                break;
            case "openFolder":
                if (!Path.IsPathRooted(argument)) throw new ArgumentException("absolute path expected");
                app.Documents.Explorer.OpenFolder(argument);
                break;
            case "closeFolder":
                app.Documents.Explorer.CloseFolder();
                break;
            case "sidebar":
                var explorer = app.Documents.Explorer;
                if (argument is not ("on" or "off" or "toggle")) throw new ArgumentException("on, off or toggle expected");
                if (argument == "toggle" || explorer.Visible != (argument == "on")) explorer.ToggleSidebar();
                break;
            case "treeClick" or "treeDoubleClick":
                var row = await TreeRowAsync(app.Documents.Explorer, argument) ?? throw new InvalidOperationException("row not found");
                Log.Event($"debug {parts[0]}");
                // As the view's gestures: the single click always acts, the double click adds to it.
                app.Documents.Explorer.Click(row);
                if (parts[0] == "treeDoubleClick") app.Documents.Explorer.DoubleClick(row);
                await app.Documents.WhenPreviewSettledAsync();
                break;
            case "explorerState":
                LogExplorerState(app);
                break;
            case "gc":
                // The soak's leak check (measure.sh): a full collection, then the managed heap the app still holds.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Log.Event("gc", ("heap_bytes", GC.GetTotalMemory(false)));
                break;
            case "quit":
                app.Quit();
                break;
            default:
                throw new ArgumentException("unknown command");
        }
    }

    /// <summary>The row at <paramref name="relative"/> (to the open folder). Folders above it are expanded first, shallowest
    /// first, each waited for until its row shows; null when a row does not show in time, an ancestor is not a folder, or
    /// the folder changes meanwhile.</summary>
    private static async Task<FileTree.Row?> TreeRowAsync(ExplorerController explorer, string relative)
    {
        if (explorer.Root is not { } root) return null;
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Contains("..") || segments.Contains(".")) return null;
        var path = root;
        for (var i = 0; i < segments.Length; i++)
        {
            path = Path.Combine(path, segments[i]);
            if (await ShownRowAsync(explorer, root, path) is not { } row) return null;
            if (i == segments.Length - 1) return row;
            if (!row.IsDirectory) return null;
            explorer.Expand(path);
        }
        return null;
    }

    /// <summary>Waits (polling every 20 ms, up to <see cref="RowTimeout"/>) until <paramref name="path"/>'s row shows under <paramref name="root"/>.</summary>
    private static async Task<FileTree.Row?> ShownRowAsync(ExplorerController explorer, string root, string path)
    {
        var deadline = DateTime.UtcNow + RowTimeout;
        while (string.Equals(explorer.Root, root, StringComparison.Ordinal))
        {
            if (explorer.Rows.FirstOrDefault(row => string.Equals(row.Path, path, StringComparison.Ordinal)) is { } found) return found;
            if (DateTime.UtcNow >= deadline) return null;
            await Task.Delay(20);
        }
        return null;
    }

    /// <summary>One line: the folder, its expanded folders and the selection (relative, expanded sorted), the sidebar's
    /// visibility and width, the shown rows, the active tab and every tab with its preview flag (a preview being replaced
    /// counts as not one, as the session writes it).</summary>
    private static void LogExplorerState(App app)
    {
        var explorer = app.Documents.Explorer;
        var store = app.Documents.Store;
        string Relative(string path) => explorer.Root is null ? path : explorer.RelativePath(path);
        var expanded = string.Join(",", (explorer.Tree?.Expanded ?? []).Select(Relative).Order(StringComparer.Ordinal));
        var tabs = string.Join(",", store.Tabs.Select(tab =>
            $"{DocumentsTabId(tab.Id)}:{(tab.Preview && !store.PreviewsBeingReplaced.Contains(tab.Id) ? "preview" : "permanent")}"));
        Log.Event("debug explorerState",
            ("folder", explorer.Root ?? "-"),
            ("expanded", $"[{expanded}]"),
            ("selection", explorer.Selection is { } selection ? Relative(selection) : "-"),
            ("visible", explorer.Visible),
            ("width", explorer.Width),
            ("rows", explorer.Rows.Count),
            ("activeTabId", store.ActiveId is { } active ? DocumentsTabId(active) : "-"),
            ("tabs", $"[{tabs}]"));
    }

    private static string DocumentsTabId(Guid id) => Documents.DocumentsController.TabId(id);

    private static int Index(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : throw new ArgumentException("index expected");
}
#endif
