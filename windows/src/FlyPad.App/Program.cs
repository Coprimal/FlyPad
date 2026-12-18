// The entry point (the csproj defines DISABLE_XAML_GENERATED_MAIN): what the generated Main does, plus Velopack and a
// single instance. As PopGuy's Program.cs.
using FlyPad.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Velopack;
using Windows.ApplicationModel.Activation;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace FlyPad;

/// <summary>
/// Velopack's startup comes first: Setup.exe, the updater and the uninstaller start FlyPad with their own arguments,
/// which it handles and exits on. A second launch hands its activation to the running instance, which shows the panel
/// and opens the files it names (<c>FlyPad.exe &lt;path&gt;…</c>) as tabs, and exits.
/// <para>
/// Debug harness runs (any argument starting with "--", e.g. <c>--spike</c>) skip the single-instance check.
/// </para>
/// </summary>
public static class Program
{
    private const string InstanceKey = "FlyPad";

    /// <summary>How long a second launch waits for the running instance to take its activation.</summary>
    private static readonly TimeSpan RedirectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The application, for later launches (their activation arrives on a background thread).</summary>
    private static volatile App? _app;

    [STAThread]
    private static void Main(string[] args)
    {
        // Uninstall removes the Run value too: it would start a FlyPad that is gone.
        VelopackApp.Build().OnBeforeUninstallFastCallback(_ => DisableLaunchAtLogin()).Run();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (!IsHarnessRun(args) && RedirectedToRunningInstance()) return;

        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _app = new App();
        });
    }

    /// <summary>The files a command line names: every argument after the exe that is not a "--" option, made full.</summary>
    internal static IReadOnlyList<string> FileArguments(IEnumerable<string> arguments)
    {
        var paths = new List<string>();
        foreach (string argument in arguments)
        {
            if (argument.Length == 0 || argument.StartsWith("--", StringComparison.Ordinal)) continue;
            try
            {
                paths.Add(Path.GetFullPath(argument));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Not a path.
            }
        }
        return paths;
    }

    /// <summary>A failure leaves the value (it starts nothing once uninstalled): the uninstall must go on.</summary>
    private static void DisableLaunchAtLogin()
    {
        try
        {
            LaunchAtLogin.SetEnabled(false);
        }
        catch (Exception)
        {
            // Nothing to report from the uninstaller.
        }
    }

    private static bool IsHarnessRun(string[] args)
    {
#if DEBUG
        return args.Any(a => a.StartsWith("--", StringComparison.Ordinal));
#else
        return false;
#endif
    }

    /// <summary>
    /// True when another FlyPad owns the key: the activation went to it and this process should exit. Otherwise this
    /// process owns the key and listens for later launches.
    /// </summary>
    private static bool RedirectedToRunningInstance()
    {
        var owner = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (owner.IsCurrent)
        {
            owner.Activated += OnRedirectedActivation;
            return false;
        }

        if (RelaunchedWithFullPaths()) return true;
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        try
        {
            // Off the STA main thread (the cross-process call must not wait on it); the managed wait here pumps COM.
            Task.Run(() => owner.RedirectActivationToAsync(activation).AsTask()).Wait(RedirectTimeout);
        }
        catch (AggregateException)
        {
            // The running instance did not take it: exit anyway, a second FlyPad would edit the same session.
        }
        return true;
    }

    /// <summary>
    /// The running instance reads a redirected launch's arguments against its own working folder, so a relative path
    /// (<c>FlyPad.exe notes.md</c> in a terminal) is made full here: FlyPad starts again with full paths, and that launch
    /// redirects. True when it did.
    /// </summary>
    private static bool RelaunchedWithFullPaths()
    {
        string[] arguments = Environment.GetCommandLineArgs()[1..];
        bool relative = arguments.Any(a => a.Length > 0 && !a.StartsWith("--", StringComparison.Ordinal) && !Path.IsPathFullyQualified(a));
        if (!relative || Environment.ProcessPath is not { } exe) return false;
        var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (string path in FileArguments(arguments)) start.ArgumentList.Add(path);
        try
        {
            System.Diagnostics.Process.Start(start)?.Dispose();
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>A later launch redirected here (on a background thread): show the panel and open its files.</summary>
    private static void OnRedirectedActivation(object? sender, AppActivationArguments args)
    {
        IReadOnlyList<string> paths = args.Data is ILaunchActivatedEventArgs launch ? FileArguments(SplitCommandLine(launch.Arguments)) : [];
        _app?.OnRelaunched(paths);
    }

    /// <summary>
    /// The arguments of a redirected launch's command line, split by Windows' own rules. An unpackaged app's launch
    /// arguments hold the whole command line: the exe itself is dropped.
    /// </summary>
    private static unsafe List<string> SplitCommandLine(string? commandLine)
    {
        var arguments = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine)) return arguments;
        PWSTR* argv = PInvoke.CommandLineToArgv(commandLine, out int count);
        if (argv is null) return arguments;
        try
        {
            for (int i = 0; i < count; i++) arguments.Add(argv[i].ToString());
        }
        finally
        {
            PInvoke.LocalFree((HLOCAL)(nint)argv);
        }
        string exe = Path.GetFileName(Environment.ProcessPath ?? "FlyPad.exe");
        if (arguments.Count > 0 && string.Equals(Path.GetFileName(arguments[0]), exe, StringComparison.OrdinalIgnoreCase))
            arguments.RemoveAt(0);
        return arguments;
    }
}
