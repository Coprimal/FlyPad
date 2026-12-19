// Updates: one daily one-shot check (a single timer, none while Automatically check is off) and "Check for Updates…". Mac:
// App/Updater.swift (Sparkle); Windows: Services/UpdateService.cs. The state and Changed are on the GLib main loop.
using FlyPad.Linux.Core.Desktop;
using FlyPad.Linux.Core.Update;
using FlyPad.Linux.Platform;

namespace FlyPad.Linux.Services;

/// <summary>Where an update check stands.</summary>
internal enum UpdateState
{
    Idle,
    Checking,

    /// <summary>An AppImage update is downloading in the background.</summary>
    Downloading,

    /// <summary>The new AppImage is in place: "Install FlyPad X" restarts into it.</summary>
    Ready,

    /// <summary>A newer version exists and reaches the user through apt or the releases page (see <see cref="UpdateService.Route"/>).</summary>
    Available,
    UpToDate,
    Failed,
}

/// <summary>
/// An AppImage downloads a found update in the background (verified, then renamed over its own file) and offers a restart; a .deb
/// shows the apt text while its source is on, else the releases-page text. No update key (an unsigned build): the service is off.
/// The checks and the download run on the thread pool; every property and <see cref="Changed"/> are for the main loop.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private const string ReleasesUrl = "https://github.com/Coprimal/FlyPad/releases/latest";
    private const string AptText = "Update through apt: sudo apt update && sudo apt upgrade";

    private readonly SettingsService _settings;
    private readonly LaunchTarget? _target;
    private readonly Action _quit;
    private readonly UpdateFeedSettings _feed = UpdateFeed.Settings();
    private readonly AppImageUpdater? _updater;
    private readonly CancellationTokenSource _cancel = new();
    private IDisposable? _timer;
    private DateTimeOffset? _lastCheck;
    private bool _autoWas;
    private int _percent;
    private string? _error;
    private bool _disposed;
    private bool _relaunching;

    public UpdateService(SettingsService settings, LaunchTarget? target, Action quit)
    {
        _settings = settings;
        _target = target;
        _quit = quit;
        if (!Enabled) return;
        var appImage = target is { Kind: InstallKind.AppImage } ? target.Executable : null;
        _updater = AppImageUpdater.Create(_feed, RunningVersion(), appImage);
        _autoWas = settings.Current.AutoCheckUpdates;
        settings.Changed += OnSettingsChanged;
    }

    /// <summary>The build's version (without a pre-release suffix); 0.0.0 when it has none, so any release is newer.</summary>
    private static Version RunningVersion() =>
        Version.TryParse(Program.Version().Split('-')[0], out var version) ? version : new Version(0, 0, 0);

    /// <summary>The state, the offered version or the text changed.</summary>
    public event Action? Changed;

    /// <summary>False in a build with no update key: no check, no timer.</summary>
    public bool Enabled => _feed.Enabled;

    public UpdateState State { get; private set; }

    /// <summary>The newer version (Ready or Available); null otherwise.</summary>
    public Version? Offered { get; private set; }

    public UpdateRoute Route { get; private set; }

    /// <summary>A check may start now (none running, no download, and no installed update waiting).</summary>
    public bool CanCheck => Enabled && State is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Ready);

    /// <summary>The toolbar button's and Settings' action: "Install FlyPad X" (Ready), "Download" (releases page); null for none.</summary>
    public string? ActionLabel => State switch
    {
        UpdateState.Ready => $"Install FlyPad {Offered}",
        UpdateState.Available when Route == UpdateRoute.Download => "Download",
        _ => null,
    };

    /// <summary>The Settings line for the state; null when there is nothing to say.</summary>
    public string? StatusText => State switch
    {
        UpdateState.Checking => "Checking for updates\u2026",
        UpdateState.Downloading => $"Downloading FlyPad {Offered}\u2026 {_percent}%",
        UpdateState.Ready => $"FlyPad {Offered} is ready. Restart to install it.",
        UpdateState.Available when Route == UpdateRoute.Apt => $"FlyPad {Offered} is available. {AptText}",
        UpdateState.Available => $"FlyPad {Offered} is available. Download it from the releases page.",
        UpdateState.UpToDate => "FlyPad is up to date.",
        UpdateState.Failed => _error,
        _ => null,
    };

    /// <summary>Schedules the first automatic check (when Automatically check is on).</summary>
    public void Start() => Reschedule();

    /// <summary>"Check for Updates…" (Settings, tray). Does nothing while a check or download runs or an update waits.</summary>
    public void CheckNow()
    {
        if (CanCheck) _ = CheckAsync(userInitiated: true);
    }

    /// <summary>The button's click: restarts into a Ready update; opens the releases page for a Download one; an apt one has only its text.</summary>
    public void Act()
    {
        if (_relaunching) return;
        if (State == UpdateState.Ready) Relaunch();
        else if (State == UpdateState.Available && Route == UpdateRoute.Download) ShellActions.OpenLink(ReleasesUrl);
    }

    private void Relaunch()
    {
        _relaunching = true;
        try
        {
            _updater!.Relaunch();
        }
        catch (Exception error)
        {
            Log.Event("update: relaunch failed", ("error", error.GetType().Name));
            _relaunching = false;
            Fail("FlyPad could not restart. Start it again to use the new version.");
            return;
        }
        _quit();
    }

    private void OnSettingsChanged()
    {
        var auto = _settings.Current.AutoCheckUpdates;
        if (auto == _autoWas) return;
        _autoWas = auto;
        Reschedule();
    }

    /// <summary>The one timer: due a day after the last check; none while auto checking is off or an update waits.</summary>
    private void Reschedule()
    {
        _timer?.Dispose();
        _timer = null;
        if (_disposed || !Enabled || !_settings.Current.AutoCheckUpdates || State is UpdateState.Ready or UpdateState.Available) return;
        var delay = UpdatePolicy.NextCheckDelay(DateTimeOffset.UtcNow, _lastCheck);
        _timer = Ui.After(delay, () =>
        {
            _timer = null;
            if (CanCheck) _ = CheckAsync(userInitiated: false);
            else Reschedule();
        });
    }

    /// <summary>A user's check forgets a remembered failed download (it downloads again); the daily one refuses it at once.</summary>
    private async Task CheckAsync(bool userInitiated)
    {
        SetState(UpdateState.Checking);
        try
        {
            var token = _cancel.Token;
            var result = await Task.Run(() => _updater!.CheckAsync(token), token);
            _lastCheck = DateTimeOffset.UtcNow;
            switch (result)
            {
                case UpdateFeedOffer offer:
                    await OfferedAsync(offer, userInitiated, token);
                    break;
                case UpdateFeedRejected rejected:
                    Log.Event("update: feed refused", ("error", rejected.Error));
                    Fail("The update information could not be verified.");
                    break;
                default:
                    SetState(UpdateState.UpToDate);
                    break;
            }
        }
        catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            _lastCheck = DateTimeOffset.UtcNow;
            Log.Event("update: check failed", ("error", error.GetType().Name));
            Fail("FlyPad could not check for updates. Check your connection.");
        }
        Reschedule();
    }

    private async Task OfferedAsync(UpdateFeedOffer offer, bool userInitiated, CancellationToken token)
    {
        var apt = await Task.Run(AptSourceOn, token);
        Route = UpdatePolicy.Route(_target?.Kind ?? InstallKind.Loose, apt);
        Offered = offer.Version;
        if (Route != UpdateRoute.AppImage)
        {
            SetState(UpdateState.Available);
            return;
        }
        _percent = 0;
        if (userInitiated) _updater!.ForgetFailure();
        SetState(UpdateState.Downloading);
        try
        {
            var result = await Task.Run(() => _updater!.InstallAsync(offer, percent => Ui.Post(() =>
            {
                if (_disposed || State != UpdateState.Downloading) return;
                _percent = percent;
                Changed?.Invoke();
            }), token), token);
            switch (result)
            {
                case AppImageInstallResult.Installed:
                    SetState(UpdateState.Ready);
                    break;
                case AppImageInstallResult.FolderNotWritable:
                    Fail("FlyPad cannot replace itself: the folder of the AppImage is not writable. Move it to a folder you can write to.");
                    break;
                default:
                    Fail("The downloaded update did not match what was published, so it was not installed.");
                    break;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log.Event("update: download failed", ("error", error.GetType().Name));
            Fail("The update could not be downloaded.");
        }
    }

    private static bool AptSourceOn()
    {
        try
        {
            return File.Exists(AptSource.SourcesPath) && AptSource.IsEnabled(File.ReadAllText(AptSource.SourcesPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Event("update: apt source unreadable", ("error", error.GetType().Name));
            return false;
        }
    }

    private void Fail(string text)
    {
        _error = text;
        Offered = null;
        SetState(UpdateState.Failed);
    }

    private void SetState(UpdateState state)
    {
        if (_disposed) return;
        State = state;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        _timer?.Dispose();
        _cancel.Cancel();
    }
}
