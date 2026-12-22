#if DEBUG
using System.Globalization;
using FlyPad.Core.Explorer;
using FlyPad.Core.Search;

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
/// <c>closeFolder</c> act at once; <c>sidebar on|off|toggle</c> goes through the Explorer's own toggle (<c>toggle</c> is
/// Ctrl+Shift+E; <c>off</c> first switches to the Explorer view, so it always hides; the panel's frame stays);
/// <c>treeClick relpath</c> and <c>treeDoubleClick relpath</c> (relative to the open folder, "/" separators) wait up to
/// <see cref="RowTimeout"/> per level for the row, expanding the folders above it, log <c>debug treeClick</c> right before
/// the click (the start of click, placeholder, content), then return once the tab is shown and a replaced preview was
/// flushed; <c>explorerState</c> logs one <c>debug explorerState</c> line. Search (on the SearchController, shown or not):
/// <c>search &lt;field&gt;=&lt;value&gt;...</c> sets fields (<c>query</c>, <c>include</c>, <c>exclude</c>: text; <c>case</c>,
/// <c>word</c>, <c>regex</c>, <c>ignore</c>: on|off), the others keep their value; a word that is not <c>&lt;field&gt;=</c>
/// continues the previous value after one space (so a query may hold spaces and "="); then it waits until the run (debounce
/// included) is done. <c>searchState</c> logs one <c>debug searchState</c> line (view, fields, files, matches, limited,
/// running, error, the first 10 rows, the query's focus and selection); <c>searchClick n</c> and <c>searchDoubleClick n</c>
/// (0-based index in the flattened rows, as <c>searchState</c> numbers them) log <c>debug searchClick row=n</c> right
/// before the controller's own click (and double click), wait for the tab like <c>treeClick</c>, then for the match's
/// reveal (<c>search reveal ...</c> is logged before they return). <c>panelFrame</c> logs the panel window's frame (X11,
/// logical px), its GTK size and the sidebar's laid-out width. Debug builds only, so paths and queries are logged here.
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
                // On Search, the toggle only switches to the Explorer: "off" switches first, so it always hides.
                if (argument == "off") explorer.View = ExplorerController.SidebarView.Explorer;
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
            case "search":
                var search = app.Documents.Search;
                if (!SetSearchFields(argument, search)) throw new ArgumentException("<field>=<value> words expected");
                // The batch's command timeout bounds the wait (debounce and walk).
                while (search.Running) await Task.Delay(20);
                break;
            case "searchState":
                LogSearchState(app);
                break;
            case "searchClick" or "searchDoubleClick":
                var rows = app.Documents.Search.Rows;
                if (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= rows.Count)
                    throw new ArgumentException("row index expected");
                var reveal = app.Documents.RevealTask;
                Log.Event($"debug {parts[0]}", ("row", index));
                // As the view's gestures: the single click always acts, the double click adds to it.
                app.Documents.Search.Click(rows[index]);
                if (parts[0] == "searchDoubleClick") app.Documents.Search.DoubleClick(rows[index]);
                await app.Documents.WhenPreviewSettledAsync();
                // A match's reveal runs once its tab is ready; a header click starts none.
                if (!ReferenceEquals(app.Documents.RevealTask, reveal)) await app.Documents.RevealTask;
                break;
            case "panelFrame":
                LogPanelFrame(app);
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

    /// <summary><c>search</c>'s argument: <c>&lt;field&gt;=&lt;value&gt;</c> words, a word that is not one continuing the previous
    /// value. False (and nothing set) when it starts with no field, or gives a flag a value other than on|off.</summary>
    private static bool SetSearchFields(string argument, SearchController search)
    {
        string[] texts = ["query", "include", "exclude"];
        string[] flags = ["case", "word", "regex", "ignore"];
        var fields = new List<(string Name, string Value)>();
        foreach (var word in argument.Split(' '))
        {
            var equals = word.IndexOf('=', StringComparison.Ordinal);
            var name = equals > 0 ? word[..equals] : null;
            if (name is not null && (texts.Contains(name) || flags.Contains(name)))
                fields.Add((name, word[(equals + 1)..]));
            else if (fields.Count > 0)
                fields[^1] = (fields[^1].Name, fields[^1].Value + " " + word);
            else
                return false;
        }
        if (fields.Count == 0 || !fields.All(field => texts.Contains(field.Name) || field.Value is "on" or "off")) return false;
        foreach (var (name, value) in fields)
        {
            switch (name)
            {
                case "query": search.Query = value; break;
                case "include": search.Include = value; break;
                case "exclude": search.Exclude = value; break;
                case "case": search.MatchCase = value == "on"; break;
                case "word": search.WholeWord = value == "on"; break;
                case "regex": search.UseRegex = value == "on"; break;
                default: search.UseIgnore = value == "on"; break;
            }
        }
        return true;
    }

    /// <summary>One line: the sidebar's view, the fields, the totals, the state, the first 10 rows
    /// (<c>&lt;index&gt;:file:&lt;relpath&gt;:&lt;count&gt;</c> or <c>&lt;index&gt;:match:&lt;relpath&gt;:&lt;line&gt;:&lt;from&gt;-&lt;to&gt;</c>,
    /// the selected one marked "*"), and whether the query field has the keyboard with which selection.</summary>
    private static void LogSearchState(App app)
    {
        var explorer = app.Documents.Explorer;
        var search = app.Documents.Search;
        var rows = search.Rows;
        var first = string.Join(",", rows.Take(10).Select((row, index) =>
        {
            var mark = row.Id == search.Selection ? "*" : "";
            return row switch
            {
                SearchController.Row.Match match when match.Index < match.Result.Matches.Count =>
                    string.Create(CultureInfo.InvariantCulture,
                        $"{mark}{index}:match:{row.File.RelativePath}:{match.Result.Matches[match.Index].Line}:{match.Result.Matches[match.Index].From}-{match.Result.Matches[match.Index].To}"),
                _ => string.Create(CultureInfo.InvariantCulture, $"{mark}{index}:file:{row.File.RelativePath}:{row.File.Matches.Count}"),
            };
        }));
        var view = app.Root.Search;
        Log.Event("debug searchState",
            ("view", explorer.View == ExplorerController.SidebarView.Search ? "search" : "explorer"),
            ("visible", explorer.Visible),
            ("query", search.Query),
            ("case", search.MatchCase),
            ("word", search.WholeWord),
            ("regex", search.UseRegex),
            ("include", search.Include),
            ("exclude", search.Exclude),
            ("ignore", search.UseIgnore),
            ("files", search.Results.Count),
            ("matches", search.MatchCount),
            ("limited", search.Limited),
            ("running", search.Running),
            ("error", search.Error ?? "-"),
            ("rows", rows.Count),
            ("first", $"[{first}]"),
            ("queryFocused", view.QueryHasFocus),
            ("querySelection", view.QuerySelection));
    }

    /// <summary>One line: the panel window's frame (X11, logical px, "x,y,width,height"; "-" before its first show), its GTK
    /// size, whether it shows, and the sidebar's laid-out width (0 while hidden).</summary>
    private static void LogPanelFrame(App app)
    {
        var panel = app.Root.Panel;
        var frame = panel.Frame is { } rect
            ? string.Create(CultureInfo.InvariantCulture, $"{rect.X},{rect.Y},{rect.Width},{rect.Height}")
            : "-";
        Log.Event("debug panelFrame",
            ("frame", frame),
            ("window", string.Create(CultureInfo.InvariantCulture, $"{panel.Window.GetWidth()}x{panel.Window.GetHeight()}")),
            ("visible", panel.IsShown),
            ("sidebar", app.Root.SidebarAllocatedWidth));
    }

    private static string DocumentsTabId(Guid id) => Documents.DocumentsController.TabId(id);

    private static int Index(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : throw new ArgumentException("index expected");
}
#endif
