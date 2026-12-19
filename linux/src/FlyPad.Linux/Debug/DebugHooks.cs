#if DEBUG
using System.Globalization;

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
/// clearUpdate belong to a later phase (logged, not failed).
/// </summary>
internal static class DebugHooks
{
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

    private static int Index(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : throw new ArgumentException("index expected");
}
#endif
