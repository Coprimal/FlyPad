// The settings in memory, written to settings.json off the UI thread. Phase 7's Settings tab edits them here too.
using FlyPad.Core.Settings;

namespace FlyPad.Services;

/// <summary>Holds <see cref="AppSettings"/>; read once at launch. UI thread.</summary>
internal sealed class SettingsService
{
    private readonly SettingsStore _store;
    /// <summary>The writes, one after another, so the file always ends with the last settings.</summary>
    private Task _writes = Task.CompletedTask;

    public SettingsService(string path)
    {
        _store = new SettingsStore(path);
        Current = _store.Load();
    }

    public AppSettings Current { get; private set; }

    /// <summary>A setting changed (raised after <see cref="Current"/> is set).</summary>
    public event Action? Changed;

    /// <summary>Applies <paramref name="change"/>; a real change is saved and announced.</summary>
    public void Update(Func<AppSettings, AppSettings> change)
    {
        AppSettings next = change(Current);
        if (next.Equals(Current)) return;
        Current = next;
        _writes = _writes.ContinueWith(_ => Write(next), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        Changed?.Invoke();
    }

    /// <summary>Completes once every queued write ran (quit).</summary>
    public Task WhenWritten() => _writes;

    private void Write(AppSettings settings)
    {
        try
        {
            _store.Save(settings);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppLog.Info($"settings not saved: {error.GetType().Name}");
        }
    }
}
