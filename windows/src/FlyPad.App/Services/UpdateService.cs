// Updates through Velopack. Mac: App/Updater.swift (Sparkle). As PopGuy's UpdateService.
using FlyPad.Core.Settings;
using FlyPad.Core.Updates;
using Microsoft.UI.Dispatching;
using Velopack;
using Velopack.Sources;

namespace FlyPad.Services;

/// <summary>Where an update check stands.</summary>
internal enum UpdateState { Idle, Checking, Downloading, Ready, UpToDate, Failed }

/// <summary>
/// The GitHub releases of FlyPad that carry a Windows feed (<see cref="WindowsReleasesSource"/>): none yet reads as "up to
/// date". Only an installed copy (Setup.exe) can update; a build run from a folder has Check for Updates disabled. With
/// <see cref="AppSettings.AutoCheckUpdates"/> on it checks 10 s after launch and once a day; a found update downloads in
/// the background, then waits: the Update button, the tray and the Settings tab offer it, and
/// <see cref="ApplyAndRestart"/> restarts FlyPad into it. A build made with <c>UPDATE_URL_OVERRIDE</c> (QA only) reads the
/// feed from the URL or folder in <c>FLYPAD_UPDATE_URL</c>. Velopack's work runs on the thread pool; the state and
/// <see cref="Changed"/> are on the UI thread.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private const string RepoUrl = "https://github.com/Coprimal/FlyPad";
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    private readonly SettingsService _settings;
    private readonly UpdateManager? _manager;
    private readonly DispatcherQueueTimer _timer;
    private VelopackAsset? _pending;
    private bool _disposed;

    public UpdateService(SettingsService settings, DispatcherQueue dispatcher)
    {
        _settings = settings;
        try
        {
            var manager = new UpdateManager(Source());
            if (manager.IsInstalled) _manager = manager;
        }
        catch (Exception error)
        {
            // A broken install or an unreadable feed: no updates, never a failed launch.
            AppLog.Info($"updates: not available, {error.GetType().Name}");
        }
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += (timer, _) =>
        {
            timer.Stop();
            _ = CheckAsync(userInitiated: false);
        };
        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>The state, the pending version or the last result changed.</summary>
    public event Action? Changed;

    /// <summary>The update is handed to the updater: FlyPad is to quit so it can replace it.</summary>
    public event Action? ExitRequested;

    /// <summary>An installed copy (Setup.exe), which can check and update.</summary>
    public bool IsInstalled => _manager is not null;

    public UpdateState State { get; private set; }

    /// <summary>The downloaded version, sanitized for display; null until one is ready.</summary>
    public string? PendingVersion { get; private set; }

    /// <summary>Whether a check may start now (installed, none running, no update waiting: that is the offer).</summary>
    public bool CanCheck => IsInstalled && State is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Ready);

    /// <summary>The Settings tab's line for the current state, or null when there is nothing to say.</summary>
    public string? StatusText => State switch
    {
        _ when !IsInstalled => "Updates come with the installed version of FlyPad.",
        UpdateState.Checking => "Checking for updates…",
        UpdateState.Downloading => "Downloading the update…",
        UpdateState.Ready => $"Update available: v{PendingVersion}",
        UpdateState.UpToDate => "You're on the latest version.",
        UpdateState.Failed => "Could not check for updates. Check your internet connection and try again.",
        _ => null,
    };

    /// <summary>Starts the automatic checks when they are on.</summary>
    public void Start() => Schedule(FirstCheckDelay);

    /// <summary>Check for Updates: a check now, whatever the automatic setting.</summary>
    public void CheckNow()
    {
        if (CanCheck) _ = CheckAsync(userInitiated: true);
    }

    /// <summary>Hands the ready update to Velopack's updater, which waits for FlyPad to quit, applies it and starts FlyPad again.</summary>
    public void ApplyAndRestart()
    {
        if (_manager is null || _pending is null || State != UpdateState.Ready) return;
        try
        {
            _manager.WaitExitThenApplyUpdates(_pending, silent: false, restart: true);
            AppLog.Info($"updates: applying {PendingVersion} after exit");
            ExitRequested?.Invoke();
        }
        catch (Exception error)
        {
            AppLog.Info($"updates: not applied, {error.GetType().Name}");
            SetState(UpdateState.Failed);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _settings.Changed -= OnSettingsChanged;
    }

    /// <summary>
    /// Checks the feed, then downloads a newer version. A failure is logged with its type only (never a URL) and shown as
    /// <see cref="UpdateState.Failed"/>; an automatic check that fails says nothing until the user looks.
    /// </summary>
    private async Task CheckAsync(bool userInitiated)
    {
        if (_manager is not { } manager || !CanCheck) return;
        SetState(UpdateState.Checking);
        try
        {
            UpdateInfo? update = await Task.Run(manager.CheckForUpdatesAsync);
            if (_disposed) return;
            if (update is null)
            {
                AppLog.Info("updates: up to date");
                SetState(UpdateState.UpToDate);
                return;
            }
            SetState(UpdateState.Downloading);
            await Task.Run(() => manager.DownloadUpdatesAsync(update));
            if (_disposed) return;
            _pending = update.TargetFullRelease;
            PendingVersion = SanitizedVersion(_pending.Version.ToString());
            AppLog.Info($"updates: {PendingVersion} ready");
            SetState(PendingVersion is null ? UpdateState.Failed : UpdateState.Ready);
        }
        catch (Exception error)
        {
            AppLog.Info($"updates: check failed{(userInitiated ? "" : " (automatic)")}, {error.GetType().Name}");
            if (!_disposed) SetState(UpdateState.Failed);
        }
        finally
        {
            if (!_disposed && State != UpdateState.Ready) Schedule(CheckInterval);
        }
    }

    private void SetState(UpdateState state)
    {
        State = state;
        Changed?.Invoke();
    }

    /// <summary>The next automatic check after <paramref name="delay"/>, while they are on and nothing is ready.</summary>
    private void Schedule(TimeSpan delay)
    {
        _timer.Stop();
        if (!IsInstalled || !_settings.Current.AutoCheckUpdates || State == UpdateState.Ready) return;
        _timer.Interval = delay;
        _timer.Start();
    }

    /// <summary>Turning the automatic checks on schedules the next one; off stops the timer.</summary>
    private void OnSettingsChanged()
    {
        if (_disposed) return;
        if (!_settings.Current.AutoCheckUpdates) _timer.Stop();
        else if (!_timer.IsRunning && CanCheck) Schedule(FirstCheckDelay);
    }

    /// <summary>FlyPad's GitHub releases, or in an <c>UPDATE_URL_OVERRIDE</c> build the URL or folder in <c>FLYPAD_UPDATE_URL</c>.</summary>
    private static IUpdateSource Source()
    {
#if UPDATE_URL_OVERRIDE
        if (Environment.GetEnvironmentVariable("FLYPAD_UPDATE_URL") is { Length: > 0 } feed)
            return Directory.Exists(feed) ? new SimpleFileSource(new DirectoryInfo(feed)) : new SimpleWebSource(feed);
#endif
        return new WindowsReleasesSource(RepoUrl);
    }

    /// <summary>
    /// Only ASCII letters, digits, '.', '-', '+' and spaces, trimmed, at most 32 characters; empty is null. The version
    /// comes from the feed, so nothing else reaches the UI.
    /// </summary>
    internal static string? SanitizedVersion(string raw)
    {
        string kept = new string(raw.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or ' ').ToArray()).Trim();
        if (kept.Length > 32) kept = kept[..32].Trim();
        return kept.Length == 0 ? null : kept;
    }
}

/// <summary>
/// Velopack's GitHub source over the releases that carry a Windows feed only (<see cref="ReleaseSelector"/>): a release
/// without one (the macOS-only ones) is never read, so a repository with none reads as no update. Anonymous (the public
/// API), so assets come by their browser download URLs, as in Velopack.
/// </summary>
internal sealed class WindowsReleasesSource(string repoUrl) : GithubSource(repoUrl, accessToken: null, prerelease: false)
{
    protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
    {
        var url = new Uri(GetApiBaseUrl(RepoUri), $"repos{RepoUri.AbsolutePath}/releases?per_page={ReleaseSelector.PageSize}");
        string json = await Downloader.DownloadString(url.ToString(), GetRequestHeaders("application/vnd.github.v3+json"))
            .ConfigureAwait(false);
        return [.. ReleaseSelector.WindowsReleases(ReleaseSelector.Parse(json), includePrereleases).Select(r => new GithubRelease
        {
            Name = r.Name ?? r.TagName,
            Prerelease = r.Prerelease,
            PublishedAt = r.PublishedAt?.UtcDateTime,
            Assets = [.. (r.Assets ?? []).Select(a => new GithubReleaseAsset
            {
                Name = a.Name,
                Url = a.Url,
                BrowserDownloadUrl = a.BrowserDownloadUrl,
                ContentType = a.ContentType,
            })],
        })];
    }
}
