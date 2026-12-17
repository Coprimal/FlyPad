#if DEBUG
// Debug-only test scaffolding for the Phase 2 spike gate (plan 2026-12-17-windows-version, tasks 2.4 and 2.5).
//
// `FlyPad.exe --spike <seconds>` runs instead of the app: a panel-like window (about 520x420) with the editor
// (EditorHost) over Mica, or a solid colour where Mica is not supported, and a 44x44 Win32 probe window
// (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST, MA_NOACTIVATE). It runs the automated gate items (1-8, 12,
// 15) and writes %APPDATA%\FlyPad\Probes\spike-<ts>.json as soon as they are done. Both windows then stay open until
// <seconds> (the hard cap) for the manual items (9, 10, 11, 13, 14), and the process exits; at the cap, items that
// did not finish are written as failed ("not run"). Logs in the same folder:
//   run-<ts>.log     progress of the run (one line per step);
//   keys-<ts>.log    key presses the panel's content receives, and the shortcuts the shim forwards ("bridge key:",
//                    item 10);
//   events-<ts>.log  drags and drops on the panel, navigations (allowed or cancelled), new-window requests and clicks
//                    on the probe with the foreground window at that moment (items 11 and 12);
//   error-<ts>.txt   unhandled exceptions;
//   display-key.txt  the probe's display key, compared with the previous run's (item 12).
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FlyPad.Core.Bridge;
using FlyPad.Editor;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FlyPad.Debug;

internal sealed class Spike
{
    private const string FirstTab = "t1";
    private const string HeadingsTab = "t2";
    private const string BigTab = "big";
    private const int BigSize = 10 * 1024 * 1024;
    private const string Outside = "https://example.com/";

    private static readonly int[] AutomatedItems = [1, 2, 3, 4, 5, 6, 7, 8, 12, 15];
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The running spike, rooted for the process's life.</summary>
    private static Spike? _current;

    private readonly int _seconds;
    private readonly Action _exit;
    private readonly string _folder;
    private readonly string _stamp;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SortedDictionary<int, Item> _items = [];
    private readonly Dictionary<string, TaskCompletionSource<int>> _ready = new(StringComparer.Ordinal);
    private readonly List<EditorEdit> _changes = [];
    private readonly List<(string Uri, bool Cancelled)> _navigations = [];
    private int _refusedNewWindows;
    private bool _readyArrived;
    private bool _dragLogged;
    private bool _complete;
    private bool _finished;
    private string _runtime = "";
    private string _backdrop = "";
    private Window? _panel;
    private EditorHost? _host;
    private ProbeWindow? _probe;

    private Spike(int seconds, Action exit)
    {
        _seconds = seconds;
        _exit = exit;
        _folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlyPad", "Probes");
        _stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    }

    private sealed record Item(int Id, bool Pass, string Detail);

    /// <summary>Starts the spike when the command line has <c>--spike &lt;seconds&gt;</c> (default 60); false
    /// otherwise. <paramref name="exit"/> ends the app; it is called on the UI thread at the hard cap.</summary>
    public static bool TryStart(Action exit)
    {
        string[] args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "--spike");
        if (index < 0) return false;
        int seconds = index + 1 < args.Length
            && int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            && value > 0
                ? value
                : 60;
        _current = new Spike(seconds, exit);
        _current.Start();
        return true;
    }

    private void Start()
    {
        Directory.CreateDirectory(_folder);
        Application.Current.UnhandledException += (_, e) =>
        {
            WriteError(e.Exception);
            e.Handled = true;
        };
        // The last resort when the UI thread is stuck: the process never outlives the cap by more than 15 s.
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(_seconds + 15));
            Environment.Exit(3);
        }) { IsBackground = true, Name = "spike watchdog" };
        watchdog.Start();

        foreach (int id in AutomatedItems) _items[id] = new Item(id, false, "not run");
        Log($"spike started: cap {_seconds} s, exe {Environment.ProcessPath}");
        _ = CapAsync();
        _ = RunGuardedAsync();
    }

    private async Task CapAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(_seconds));
        Finish();
    }

    private async Task RunGuardedAsync()
    {
        try
        {
            await RunAsync();
        }
        catch (Exception e)
        {
            Log($"run stopped: {e.GetType().Name}: {e.Message}");
            WriteError(e);
        }
        WriteResult("complete");
    }

    private async Task RunAsync()
    {
        string? runtime = EditorHost.RuntimeVersion();
        _runtime = runtime ?? "";
        Set(1, runtime is not null,
            $"runtime {runtime ?? "(none)"}; os {OsVersion()}; process arch {RuntimeInformation.ProcessArchitecture}; " +
            $"os arch {RuntimeInformation.OSArchitecture}");

        OpenPanel();
        await Run(12, ShowProbeAsync);
        if (runtime is null) return;

        EditorHost host = _host!;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PageLoaded += () =>
        {
            Log("page loaded");
            loaded.TrySetResult();
        };
        host.PageReset += kind => Log($"page reset: {kind}");
        host.Bridge.Ready += (tab, ms) =>
        {
            Log($"ready {tab} ({ms} ms)");
            if (_ready.TryGetValue(tab, out TaskCompletionSource<int>? waiter)) waiter.TrySetResult(ms);
        };
        host.Bridge.Changed += edit =>
        {
            Log($"changed {edit.TabId} rev {edit.Rev} ({edit.Text.Length} chars)");
            _changes.Add(edit);
        };
        host.Bridge.Key += key =>
            Append("keys", $"bridge key: key={key.Key} ctrl={key.Ctrl} shift={key.Shift} alt={key.Alt}");

        var load = Stopwatch.StartNew();
        await host.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(30));
        CoreWebView2 core = host.WebView.CoreWebView2;
        Log($"WebView2 initialized after {load.ElapsedMilliseconds} ms");
        Observe(core);
        await Run(15, () => Task.FromResult(CheckDataFolder(core)));

        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        long pageMs = load.ElapsedMilliseconds;

        await Run(2, () => OpenFirstTabAsync(pageMs));
        await Run(3, CheckShimAsync);
        await Run(4, RawPromiseAsync);
        await Run(5, CallsAsync);
        await Run(7, ChangedAsync);
        await Run(8, LockdownAsync);
        // Last: a 10 MiB document can keep the page's serial queue busy for a while.
        await Run(6, BigDocumentAsync);
    }

    // ---- Windows -----------------------------------------------------------------------------------------------

    private void OpenPanel()
    {
        _host = new EditorHost();
        var root = new Grid();
        root.Children.Add(_host.WebView);
        _panel = new Window { Title = "FlyPad spike", Content = root };
        if (MicaController.IsSupported())
        {
            _panel.SystemBackdrop = new MicaBackdrop();
            _backdrop = "mica";
        }
        else
        {
            root.Background = new SolidColorBrush(ColorHelper.FromArgb(255, 32, 32, 32));
            _backdrop = "solid (Mica not supported)";
        }
        HookInput(root);

        var hwnd = (HWND)WinRT.Interop.WindowNative.GetWindowHandle(_panel);
        double scale = PInvoke.GetDpiForWindow(hwnd) / 96.0;
        _panel.AppWindow.Resize(new SizeInt32((int)Math.Round(520 * scale), (int)Math.Round(420 * scale)));
        _panel.Activate();
        Log($"panel shown: hwnd {Hex(hwnd)}, backdrop {_backdrop}, scale {scale}");
    }

    private void HookInput(Grid root)
    {
        root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) => LogKey("preview", e)), true);
        root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) => LogKey("keydown", e)), true);

        root.AllowDrop = true;
        root.DragEnter += (_, e) =>
        {
            _dragLogged = false;
            LogEvent($"dragenter formats [{string.Join(", ", e.DataView.AvailableFormats)}]");
        };
        root.DragOver += (_, e) =>
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            if (_dragLogged) return;
            _dragLogged = true;
            LogEvent("dragover (accepted as copy)");
        };
        root.DragLeave += (_, _) => LogEvent("dragleave");
        root.Drop += async (_, e) =>
        {
            DragOperationDeferral deferral = e.GetDeferral();
            try
            {
                if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                {
                    LogEvent($"drop without files: [{string.Join(", ", e.DataView.AvailableFormats)}]");
                    return;
                }
                IReadOnlyList<IStorageItem> files = await e.DataView.GetStorageItemsAsync();
                LogEvent($"drop paths: {string.Join(" | ", files.Select(f => f.Path))}");
            }
            catch (Exception ex)
            {
                LogEvent($"drop failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                deferral.Complete();
            }
        };
    }

    private void LogKey(string phase, KeyRoutedEventArgs e)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        Append("keys", $"{phase} key={e.Key} ctrl={ctrl} shift={shift} alt={e.KeyStatus.IsMenuKeyDown} " +
            $"handled={e.Handled} source={e.OriginalSource?.GetType().Name ?? "null"}");
    }

    private void Observe(CoreWebView2 core)
    {
        // Added after EditorHost's own handlers, so Cancel and Handled show what the lockdown decided.
        core.NavigationStarting += (_, e) =>
        {
            _navigations.Add((e.Uri, e.Cancel));
            LogEvent($"navigation {(e.Cancel ? "cancelled" : "allowed")}: {e.Uri} (user initiated {e.IsUserInitiated})");
        };
        core.FrameNavigationStarting += (_, e) =>
            LogEvent($"frame navigation {(e.Cancel ? "cancelled" : "allowed")}: {e.Uri}");
        core.NewWindowRequested += (_, e) =>
        {
            if (e.Handled) _refusedNewWindows++;
            LogEvent($"new window {(e.Handled ? "refused" : "NOT refused")}: {e.Uri}");
        };
        core.DownloadStarting += (_, e) => LogEvent($"download {(e.Cancel ? "cancelled" : "allowed")}: {e.DownloadOperation.Uri}");
    }

    // ---- Items -------------------------------------------------------------------------------------------------

    // 12: the probe's styles, DPI and display key; showing it must not change the foreground window.
    private async Task<(bool, string)> ShowProbeAsync()
    {
        HWND panel = (HWND)WinRT.Interop.WindowNative.GetWindowHandle(_panel!);
        HWND before = PInvoke.GetForegroundWindow();
        _probe = ProbeWindow.Create(() => LogEvent(
            $"probe click: foreground {Hex(PInvoke.GetForegroundWindow())} (probe {Hex(_probe!.Handle)}, panel {Hex(panel)})"));
        _probe.Show();
        await Task.Delay(500);
        HWND after = PInvoke.GetForegroundWindow();

        HWND probe = _probe.Handle;
        long exStyle = ProbeWindow.ExStyle(probe);
        long wanted = (long)ProbeWindow.Styles;
        bool styles = (exStyle & wanted) == wanted;
        uint dpi = PInvoke.GetDpiForWindow(probe);
        (string key, string keySource) = ProbeWindow.DisplayKey(probe);
        string comparison = CompareDisplayKey(key);
        bool pass = styles && after != probe && dpi > 0 && key.Length > 0
            && !comparison.StartsWith("different", StringComparison.Ordinal);
        return (pass,
            $"ex-style 0x{exStyle:X8} (NOACTIVATE|TOOLWINDOW|TOPMOST {(styles ? "set" : "MISSING")}); dpi {dpi}; " +
            $"foreground before {Hex(before)}, after {Hex(after)} (probe {Hex(probe)}, panel {Hex(panel)}; " +
            $"{(after == probe ? "the probe took the foreground" : "not the probe")}); display key [{key}] from " +
            $"{keySource}; {comparison}");
    }

    private string CompareDisplayKey(string key)
    {
        string file = Path.Combine(_folder, "display-key.txt");
        string? previous = File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        File.WriteAllText(file, key);
        if (previous is null) return "first run (no previous display-key.txt)";
        return string.Equals(previous, key, StringComparison.Ordinal)
            ? "same as the previous run"
            : $"different from the previous run [{previous}]";
    }

    // 15: the explicit WebView2 user data folder is the one in use.
    private static (bool, string) CheckDataFolder(CoreWebView2 core)
    {
        string actual = core.Environment.UserDataFolder;
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlyPadData", "WebView2");
        bool pass = string.Equals(Normalize(actual), Normalize(expected), StringComparison.OrdinalIgnoreCase);
        string defaultFolder = (Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "FlyPad.exe")) + ".WebView2";
        return (pass,
            $"in use {actual}; expected {expected}; WebView2's documented default for an unpackaged app would be " +
            $"{defaultFolder} (exists: {Directory.Exists(defaultFolder)})");

        static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    // 2: editor.html loads with its CSP and the first open gets a ready.
    private async Task<(bool, string)> OpenFirstTabAsync(long pageMs)
    {
        var watch = Stopwatch.StartNew();
        int readyMs = await OpenAndWaitAsync(FirstTab,
            new EditorTabOptions("# Spike\n\nHello from the spike.\n", EditorTabKind.Markdown, "Untitled.md",
                EditorMode.Wysiwyg, true, 0),
            TimeSpan.FromSeconds(15));
        _readyArrived = true;
        long openMs = watch.ElapsedMilliseconds;

        string raw = await EvalAsync(
            "(document.querySelector('meta[http-equiv=\"Content-Security-Policy\"]') || {}).content || null");
        string? csp = JsonSerializer.Deserialize<string?>(raw);
        string file = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "EditorWeb", "editor.html"));
        bool cspSame = csp is not null && file.Contains($"content=\"{csp}\"", StringComparison.Ordinal);
        return (cspSame,
            $"PageLoaded {pageMs} ms after InitializeAsync started; open -> ready {openMs} ms (page says {readyMs} ms); " +
            $"CSP {(cspSame ? "as in editor.html" : "DIFFERENT or missing")}: {csp ?? "(none)"}");
    }

    // 3: the shim exists under the page's CSP.
    private async Task<(bool, string)> CheckShimAsync()
    {
        string type = await EvalAsync("typeof window.webkit.messageHandlers.flypad.postMessage");
        bool pass = _readyArrived && string.Equals(type, "\"function\"", StringComparison.Ordinal);
        return (pass, $"ready arrived through the shim: {_readyArrived}; typeof postMessage = {type}");
    }

    // 4: ExecuteScriptAsync does not await promises.
    private async Task<(bool, string)> RawPromiseAsync()
    {
        string raw = await EvalAsync("Promise.resolve(1)");
        return (string.Equals(raw, "{}", StringComparison.Ordinal), $"raw result {raw}");
    }

    // 5: open -> activate true; flush returns a list; headings of "# A\n## B" are two.
    private async Task<(bool, string)> CallsAsync()
    {
        EditorBridge bridge = _host!.Bridge;
        bool active = await bridge.ActivateAsync(FirstTab);
        List<EditorEdit> flushed = await bridge.FlushAsync();
        await OpenAndWaitAsync(HeadingsTab,
            new EditorTabOptions("# A\n## B", EditorTabKind.Markdown, "Headings.md", EditorMode.Wysiwyg, true, 0),
            TimeSpan.FromSeconds(15));
        List<EditorHeading> headings = await bridge.HeadingsAsync(HeadingsTab);
        await bridge.CloseAsync(HeadingsTab);
        bool back = await bridge.ActivateAsync(FirstTab);
        bool pass = active && headings.Count == 2;
        return (pass,
            $"activate {active}; flush returned a list of {flushed.Count}; headings " +
            $"[{string.Join(", ", headings.Select(h => $"{h.Level} {h.Text}"))}]; activate after close {back}");
    }

    // 7: debugInsert gives changed with rev + 1; a host replace gives none.
    private async Task<(bool, string)> ChangedAsync()
    {
        EditorBridge bridge = _host!.Bridge;
        int from = _changes.Count;
        bool inserted = await bridge.DebugInsertAsync(FirstTab, "z");
        EditorEdit? edit = await WaitForChangeAsync(FirstTab, from, TimeSpan.FromSeconds(3));
        bool revOk = edit is { Rev: 1 };
        int rev = edit?.Rev ?? 1;

        int beforeReplace = _changes.Count;
        bool replaced = await bridge.ReplaceAsync(FirstTab, "# Replaced\n", rev + 1);
        await Task.Delay(1000);
        int extra = _changes.Skip(beforeReplace).Count(c => string.Equals(c.TabId, FirstTab, StringComparison.Ordinal));
        bool pass = inserted && revOk && replaced && extra == 0;
        return (pass,
            $"debugInsert {inserted}; changed {(edit is null ? "none within 3 s" : $"rev {edit.Rev} (open rev 0)")}; " +
            $"replace(rev {rev + 1}) {replaced}; changed events within 1 s after replace: {extra}");
    }

    // 8: navigating away is cancelled; window.open is refused.
    private async Task<(bool, string)> LockdownAsync()
    {
        CoreWebView2 core = _host!.WebView.CoreWebView2;
        int navFrom = _navigations.Count;
        string assign = await EvalAsync($"location.href='{Outside}'");
        await Task.Delay(1000);
        string source = core.Source;
        bool cancelled = _navigations.Skip(navFrom).Any(n => n.Cancelled && n.Uri.StartsWith(Outside, StringComparison.Ordinal));
        bool stayed = string.Equals(source, EditorHost.PageUrl, StringComparison.Ordinal);

        int refusedFrom = _refusedNewWindows;
        string open = await EvalAsync($"window.open('{Outside}')===null");
        await Task.Delay(500);
        int refused = _refusedNewWindows - refusedFrom;
        bool openRefused = string.Equals(open, "true", StringComparison.Ordinal) || refused > 0;
        bool alive = await _host.Bridge.ActivateAsync(FirstTab);
        return (cancelled && stayed && openRefused && alive,
            $"location.href= returned {assign}; NavigationStarting cancelled it: {cancelled}; source after 1 s {source}; " +
            $"window.open(...)===null -> {open}; NewWindowRequested refused {refused}; page still answers: {alive}");
    }

    // 6: 10 MiB of ASCII lines survive open, one inserted character and flush, byte for byte.
    private async Task<(bool, string)> BigDocumentAsync()
    {
        EditorBridge bridge = _host!.Bridge;
        string big = BigText();
        var watch = Stopwatch.StartNew();
        int readyMs = await OpenAndWaitAsync(BigTab,
            new EditorTabOptions(big, EditorTabKind.Markdown, "big.md", EditorMode.Source, true, 0),
            TimeSpan.FromSeconds(30));
        long openMs = watch.ElapsedMilliseconds;

        int from = _changes.Count;
        bool inserted = await bridge.DebugInsertAsync(BigTab, "x");
        watch.Restart();
        List<EditorEdit> flushed = await bridge.FlushAsync(BigTab);
        long flushMs = watch.ElapsedMilliseconds;
        // The 400 ms debounce may have sent the edit before the flush took it.
        string? text = flushed.FirstOrDefault(e => string.Equals(e.TabId, BigTab, StringComparison.Ordinal))?.Text
            ?? _changes.Skip(from).LastOrDefault(e => string.Equals(e.TabId, BigTab, StringComparison.Ordinal))?.Text;
        string? where = text is null ? null
            : string.Equals(text, "x" + big, StringComparison.Ordinal) ? "at the start"
            : string.Equals(text, big + "x", StringComparison.Ordinal) ? "at the end"
            : null;
        string match = text is null ? "no text came back"
            : where is not null ? $"equal byte for byte ({Encoding.UTF8.GetByteCount(text)} bytes, x {where})"
            : $"DIFFERENT: {text.Length} chars, first difference at {FirstDifference(text, "x" + big)}";
        bool fast = openMs < 2000 && flushMs < 2000;
        return (inserted && where is not null,
            $"{big.Length} bytes; open -> ready {openMs} ms (page says {readyMs} ms); debugInsert {inserted}; " +
            $"flush {flushMs} ms ({flushed.Count} edit(s)); {match}; target < 2 s each {(fast ? "met" : "NOT met")}");
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    private async Task Run(int id, Func<Task<(bool Pass, string Detail)>> body)
    {
        Log($"item {id} started");
        try
        {
            (bool pass, string detail) = await body();
            Set(id, pass, detail);
        }
        catch (Exception e)
        {
            Set(id, false, $"{e.GetType().Name}: {e.Message}");
        }
    }

    private void Set(int id, bool pass, string detail)
    {
        _items[id] = new Item(id, pass, detail);
        Log($"item {id} {(pass ? "PASS" : "FAIL")}: {detail}");
    }

    private async Task<int> OpenAndWaitAsync(string tab, EditorTabOptions options, TimeSpan timeout)
    {
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ready[tab] = ready;
        await _host!.Bridge.OpenAsync(tab, options);
        return await ready.Task.WaitAsync(timeout);
    }

    private async Task<EditorEdit?> WaitForChangeAsync(string tab, int from, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            for (int i = from; i < _changes.Count; i++)
            {
                if (string.Equals(_changes[i].TabId, tab, StringComparison.Ordinal)) return _changes[i];
            }
            if (watch.Elapsed >= timeout) return null;
            await Task.Delay(50);
        }
    }

    private async Task<string> EvalAsync(string script) =>
        await _host!.WebView.CoreWebView2.ExecuteScriptAsync(script).AsTask().WaitAsync(ScriptTimeout);

    private static string BigText()
    {
        var text = new StringBuilder(BigSize + 128);
        for (int n = 1; text.Length < BigSize; n++)
            text.Append(CultureInfo.InvariantCulture, $"{n:D7} The quick brown fox jumps over the lazy dog. FlyPad spike line.\n");
        text.Length = BigSize;
        return text.ToString();
    }

    private static int FirstDifference(string a, string b)
    {
        int length = Math.Min(a.Length, b.Length);
        for (int i = 0; i < length; i++)
        {
            if (a[i] != b[i]) return i;
        }
        return length;
    }

    private static string OsVersion()
    {
        Version version = Environment.OSVersion.Version;
        return $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static string Hex(HWND hwnd) => $"0x{(nint)hwnd:X}";

    // ---- Result, exit and logs ---------------------------------------------------------------------------------

    private void WriteResult(string state)
    {
        if (_finished) return;
        try
        {
            var result = new
            {
                state,
                os = OsVersion(),
                osBuild = Environment.OSVersion.Version.Build,
                arch = RuntimeInformation.ProcessArchitecture.ToString(),
                osArch = RuntimeInformation.OSArchitecture.ToString(),
                runtime = _runtime,
                backdrop = _backdrop,
                pass = _items.Values.All(i => i.Pass),
                elapsedMs = _clock.ElapsedMilliseconds,
                items = _items.Values.ToList(),
            };
            string path = Path.Combine(_folder, $"spike-{_stamp}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(result, JsonOut));
            _complete = string.Equals(state, "complete", StringComparison.Ordinal);
            Log($"result written ({state}): {path}");
        }
        catch (Exception e)
        {
            WriteError(e);
        }
    }

    private void Finish()
    {
        if (_finished) return;
        Log("hard cap reached");
        if (!_complete) WriteResult("partial: the hard cap came first");
        _finished = true;
        try
        {
            _probe?.Destroy();
            _panel?.Close();
        }
        catch (Exception e)
        {
            WriteError(e);
        }
        _exit();
    }

    private void Log(string line) => Append("run", line);

    private void LogEvent(string line) => Append("events", line);

    private void Append(string log, string line)
    {
        try
        {
            File.AppendAllText(Path.Combine(_folder, $"{log}-{_stamp}.log"),
                $"{_clock.ElapsedMilliseconds,7} ms  {line}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // Logging must never stop the spike.
        }
    }

    private void WriteError(Exception e)
    {
        try
        {
            File.AppendAllText(Path.Combine(_folder, $"error-{_stamp}.txt"), e + Environment.NewLine);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The 44x44 probe: a plain Win32 popup that never activates (the floating button's window style).</summary>
    private sealed class ProbeWindow
    {
        public const WINDOW_EX_STYLE Styles =
            WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_TOPMOST;

        private const string ClassName = "FlyPadSpikeProbe";
        private const int GwlExStyle = -20;
        private const int Size = 44;
        private const int Inset = 16;

        /// <summary>Rooted: the window class keeps a pointer to it.</summary>
        private static readonly WNDPROC Procedure = WindowProcedure;

        private static Action? _clicked;

        private ProbeWindow(HWND handle) => Handle = handle;

        public HWND Handle { get; }

        public static unsafe ProbeWindow Create(Action clicked)
        {
            _clicked = clicked;
            HINSTANCE instance = PInvoke.GetModuleHandle((char*)null);
            fixed (char* name = ClassName)
            {
                var windowClass = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = Procedure,
                    hInstance = instance,
                    lpszClassName = name,
                    // RGB(0, 120, 212) as 0x00BBGGRR.
                    hbrBackground = PInvoke.CreateSolidBrush((COLORREF)0x00D47800u),
                };
                if (PInvoke.RegisterClassEx(in windowClass) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "RegisterClassEx failed");
                HWND hwnd = PInvoke.CreateWindowEx(Styles, name, name, WINDOW_STYLE.WS_POPUP,
                    0, 0, Size, Size, HWND.Null, default, instance, null);
                if (hwnd.IsNull) throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateWindowEx failed");
                return new ProbeWindow(hwnd);
            }
        }

        /// <summary>Shows it at the bottom right of its monitor's work area, sized for the monitor's DPI, without
        /// activating it.</summary>
        public unsafe void Show()
        {
            int size = (int)Math.Round(Size * PInvoke.GetDpiForWindow(Handle) / 96.0);
            int inset = (int)Math.Round(Inset * PInvoke.GetDpiForWindow(Handle) / 96.0);
            HMONITOR monitor = PInvoke.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            RECT work = PInvoke.GetMonitorInfo(monitor, &info) ? info.rcWork : new RECT { right = 800, bottom = 600 };
            PInvoke.SetWindowPos(Handle, HWND.HWND_TOPMOST, work.right - inset - size, work.bottom - inset - size, size,
                size, SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
        }

        public void Destroy() => PInvoke.DestroyWindow(Handle);

        public static long ExStyle(HWND hwnd) => GetWindowLongPtr(hwnd, GwlExStyle);

        /// <summary>The monitor's device interface path (EnumDisplayDevices with EDD_GET_DEVICE_INTERFACE_NAME), or
        /// its GDI device name (MONITORINFOEX.szDevice) when there is none.</summary>
        public static unsafe (string Key, string Source) DisplayKey(HWND hwnd)
        {
            HMONITOR monitor = PInvoke.MonitorFromWindow(hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFOEXW();
            info.monitorInfo.cbSize = (uint)sizeof(MONITORINFOEXW);
            if (!PInvoke.GetMonitorInfo(monitor, (MONITORINFO*)&info)) return ("", "GetMonitorInfo failed");
            string device = info.szDevice.ToString();
            var display = new DISPLAY_DEVICEW { cb = (uint)sizeof(DISPLAY_DEVICEW) };
            if (PInvoke.EnumDisplayDevices(device, 0, ref display, PInvoke.EDD_GET_DEVICE_INTERFACE_NAME))
            {
                string path = display.DeviceID.ToString();
                if (path.Length > 0) return (path, $"the device interface path of {device}");
            }
            return (device, "szDevice (no device interface path)");
        }

        private static LRESULT WindowProcedure(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam)
        {
            if (message == PInvoke.WM_MOUSEACTIVATE) return (LRESULT)(nint)PInvoke.MA_NOACTIVATE;
            if (message == PInvoke.WM_LBUTTONUP)
            {
                try
                {
                    _clicked?.Invoke();
                }
                catch (Exception)
                {
                    // A logging failure must not cross the native boundary.
                }
            }
            return PInvoke.DefWindowProc(hwnd, message, wParam, lParam);
        }

        // Pointer-size dependent (GetWindowLongPtrW exists only in 64-bit user32), so declared by hand, as PopGuy does.
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern nint GetWindowLongPtr(nint hwnd, int index);
    }
}
#endif
