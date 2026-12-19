// The panel's global hotkey through the xdg-desktop-portal GlobalShortcuts portal. Mac: App/Hotkeys.swift; Windows: HotkeyService.
using FlyPad.Core.Settings;
using FlyPad.Linux.Core.Hotkeys;
using FlyPad.Linux.Interop;
using FlyPad.Linux.Services;
using Tmds.DBus.Protocol;

// Not FlyPad.Linux.System: that namespace would hide System for every System.-qualified name under FlyPad.Linux.
namespace FlyPad.Linux.Platform;

internal enum ShortcutState
{
    /// <summary>No hotkey (the user cleared it, or a Debug run with --no-hotkey).</summary>
    Off,

    /// <summary>Binding: the portal call is in progress (GNOME's dialog may be open).</summary>
    Starting,

    /// <summary>The portal bound it; a press raises <see cref="GlobalShortcuts.Pressed"/>.</summary>
    Bound,

    /// <summary>The user cancelled the portal's dialog.</summary>
    Refused,

    /// <summary>The key has no layout-independent keysym.</summary>
    Unsupported,

    /// <summary>No GlobalShortcuts portal (or it refuses this app): Settings shows the "flypad --toggle" fallback.</summary>
    Unavailable,

    /// <summary>The bind failed for a reason that may pass (a timeout, a lost connection): retried after a delay and when the portal or the bus comes back.</summary>
    Failed,
}

/// <summary>The state and, when bound, the trigger as the portal shows it ("Shift+Ctrl+Space"; the portal's text, never logged).</summary>
internal sealed record ShortcutStatus(ShortcutState State, string? Trigger = null);

/// <summary>
/// One global shortcut (the show/hide toggle). Portal flow on the thread pool: <c>Registry.Register</c> (in
/// <see cref="Portal"/>), <c>CreateSession</c>, <c>BindShortcuts</c>; GNOME shows its "Add Keyboard Shortcuts" dialog at the
/// first bind of an id and binds silently later. A session binds only once, so a change is close, create, bind, with the
/// trigger in the shortcut id (<see cref="PortalAccelerator.ShortcutId"/>). <c>Activated</c> counts only from the portal's
/// current owner, for this session and this shortcut id. "Unavailable" latches only on "no portal" errors
/// (<see cref="PortalErrors"/>); other failures are retried after 5 s, 30 s and 2 min (once each, after a failure only: no
/// timer runs while it works), and again when the portal appears or restarts, when the bus connection comes back, and at
/// every <see cref="ApplyAsync"/>. <see cref="Pressed"/> and <see cref="StatusChanged"/> are raised on the GLib main loop.
/// </summary>
internal sealed class GlobalShortcuts
{
    private const string Interface = "org.freedesktop.portal.GlobalShortcuts";
    private static readonly TimeSpan SessionWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopped = new();
    private TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Hotkey? _wanted;
    private int _generation;
    private int _handled;
    private int _attempt;
    private long _boundAt;
    private bool _running;
    private ShortcutStatus _status = new(ShortcutState.Off);
    private DBusConnection? _connection;
    private string? _session;
    private string? _shortcutId;
    private string? _boundOwner;
    private IDisposable? _sessionClosed;
    /// <summary>A held key is one press (GNOME sends Activated again for each key repeat). Under <see cref="_lock"/>.</summary>
    private readonly ShortcutPressFilter _filter = new();
    // The connection the signal watches belong to.
    private DBusConnection? _watched;
    private NameOwnerWatcher? _owner;
    private List<IDisposable> _watches = [];

    /// <summary>Reads the keyboard's repeat settings, so a held key is told from a released one. Call on the GLib main loop.</summary>
    public GlobalShortcuts() => ReadKeyRepeat();

    /// <summary>The shortcut was pressed (GLib main loop).</summary>
    public event Action? Pressed;

    /// <summary>The state or the trigger changed (GLib main loop).</summary>
    public event Action? StatusChanged;

    public ShortcutStatus Status
    {
        get
        {
            lock (_lock) return _status;
        }
    }

    /// <summary>Binds <paramref name="hotkey"/> (null: none), replacing the current binding. The task completes when this attempt has ended (a dialog waits for the user): hold the panel open until then. Never throws.</summary>
    public Task ApplyAsync(Hotkey? hotkey)
    {
        lock (_lock)
        {
            if (_stopped.IsCancellationRequested) return Task.CompletedTask;
            _wanted = hotkey;
            _attempt = 0;
            Bump();
            return _settled.Task;
        }
    }

    /// <summary>Opens the portal's own shortcut editor (<c>ConfigureShortcuts</c>); false when there is no bound session or the call failed (the caller then binds again).</summary>
    public async Task<bool> ConfigureAsync()
    {
        DBusConnection? connection;
        string? session;
        lock (_lock) (connection, session) = (_connection, _session);
        if (connection is null || session is null) return false;
        try
        {
            await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, Interface, "ConfigureShortcuts", "osa{sv}", MessageFlags.None);
                writer.WriteObjectPath(session);
                writer.WriteString("");
                writer.WriteDictionary(new Dictionary<string, VariantValue>());
            })).WaitAsync(SessionWait, _stopped.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error)
        {
            Log.Event("shortcuts configure failed", ("error", error.GetType().Name), ("dbus", DBus.ErrorName(error)));
            return false;
        }
    }

    /// <summary>Ends the work and closes the session (the quit).</summary>
    public void Stop()
    {
        DBusConnection? connection;
        string? session;
        lock (_lock)
        {
            if (_stopped.IsCancellationRequested) return;
            _stopped.Cancel();
            (connection, session) = (_connection, _session);
            _session = null;
            DisposeWatches();
        }
        if (connection is not null && session is not null) _ = Portal.CloseSessionAsync(connection, session);
    }

    // ---- The loop ---------------------------------------------------------------------------------------------------

    /// <summary>Under <see cref="_lock"/>: something changed, bind again.</summary>
    private void Bump()
    {
        _generation++;
        if (_settled.Task.IsCompleted) _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_running) return;
        _running = true;
        _ = Task.Run(LoopAsync);
    }

    /// <summary>Binds until the bound state is the latest wanted one; one loop at a time. Never throws.</summary>
    private async Task LoopAsync()
    {
        try
        {
            while (true)
            {
                int generation;
                Hotkey? wanted;
                lock (_lock)
                {
                    if (_stopped.IsCancellationRequested || _generation == _handled)
                    {
                        _running = false;
                        _settled.TrySetResult();
                        return;
                    }
                    (generation, wanted) = (_generation, _wanted);
                }
                await BindAsync(generation, wanted).ConfigureAwait(false);
                lock (_lock) _handled = generation;
            }
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException) Log.Event("shortcuts loop failed", ("error", error.GetType().Name));
            lock (_lock)
            {
                _running = false;
                _settled.TrySetResult();
            }
        }
    }

    private async Task BindAsync(int generation, Hotkey? wanted)
    {
        await CloseSessionAsync().ConfigureAwait(false);
        if (wanted is null)
        {
            SetStatus(new(ShortcutState.Off));
            return;
        }
        var id = PortalAccelerator.ShortcutId(wanted);
        var preferred = PortalAccelerator.ToTrigger(wanted);
        if (id is null || preferred is null)
        {
            Log.Event("shortcuts key unsupported");
            SetStatus(new(ShortcutState.Unsupported));
            return;
        }
        SetStatus(new(ShortcutState.Starting));
        string? session = null;
        DBusConnection? connection = null;
        var adopted = false;
        try
        {
            connection = await DBus.SessionAsync().ConfigureAwait(false);
            await EnsureWatchesAsync(connection).ConfigureAwait(false);
            session = await CreateSessionAsync(connection).ConfigureAwait(false);
            var reply = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, Interface, "BindShortcuts", "oa(sa{sv})sa{sv}", MessageFlags.None);
                writer.WriteObjectPath(session);
                var array = writer.WriteArrayStart(DBusType.Struct);
                writer.WriteStructureStart();
                writer.WriteString(id);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["description"] = VariantValue.String("Show or hide FlyPad"),
                    ["preferred_trigger"] = VariantValue.String(preferred),
                });
                writer.WriteArrayEnd(array);
                writer.WriteString("");
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
            }, null, _stopped.Token).ConfigureAwait(false);
            var listed = false;
            string? trigger = null;
            if (reply.Code == Portal.ResponseSuccess) trigger = TriggerOf(reply.Results, id, out listed);
            if (reply.Code != Portal.ResponseSuccess || (listed && trigger is null))
            {
                // A cancelled dialog answers 1 or 2; a list without a trigger for our id is a shortcut removed in the dialog.
                Log.Event("shortcuts refused", ("response", reply.Code));
                SetStatus(new(ShortcutState.Refused));
                return;
            }
            var watcher = await Portal.OwnerAsync(connection).ConfigureAwait(false);
            var closedWatch = await Portal.WatchSessionClosedAsync(connection, session, () => OnSessionClosed(session)).ConfigureAwait(false);
            lock (_lock)
            {
                if (_stopped.IsCancellationRequested || generation != _generation)
                {
                    closedWatch.Dispose();
                    return;
                }
                _connection = connection;
                _session = session;
                _shortcutId = id;
                _boundOwner = Portal.CurrentOwner(watcher);
                _sessionClosed = closedWatch;
                _boundAt = Environment.TickCount64;
                adopted = true;
            }
            Log.Event("shortcuts bound");
            SetStatus(new(ShortcutState.Bound, trigger ?? PortalAccelerator.Describe(wanted)));
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        catch (Exception error)
        {
            var name = error is PortalUnavailableException ? "portal" : DBus.ErrorName(error);
            var latch = error is PortalUnavailableException || PortalErrors.LatchesUnavailable(name);
            Log.Event(latch ? "shortcuts unavailable" : "shortcuts failed", ("error", error.GetType().Name), ("dbus", name));
            lock (_lock)
            {
                if (generation != _generation) return;
            }
            SetStatus(new(latch ? ShortcutState.Unavailable : ShortcutState.Failed));
            if (!latch) ScheduleRetry(generation);
        }
        finally
        {
            if (!adopted && session is not null && connection is not null) await Portal.CloseSessionAsync(connection, session).ConfigureAwait(false);
        }
    }

    private async Task<string> CreateSessionAsync(DBusConnection connection)
    {
        var sessionToken = Portal.NewToken();
        var reply = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
        {
            writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, Interface, "CreateSession", "a{sv}", MessageFlags.None);
            writer.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["handle_token"] = VariantValue.String(token),
                ["session_handle_token"] = VariantValue.String(sessionToken),
            });
        }, SessionWait, _stopped.Token).ConfigureAwait(false);
        if (reply.Code != Portal.ResponseSuccess || !reply.Results.TryGetValue("session_handle", out var handle))
            throw new PortalUnavailableException();
        // A string in the portals measured (spikes/decisions.md), an object path in the spec.
        return handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
    }

    private async Task CloseSessionAsync()
    {
        DBusConnection? connection;
        string? session;
        IDisposable? watch;
        lock (_lock)
        {
            (connection, session, watch) = (_connection, _session, _sessionClosed);
            (_session, _shortcutId, _boundOwner, _sessionClosed) = (null, null, null, null);
        }
        watch?.Dispose();
        if (connection is not null && session is not null) await Portal.CloseSessionAsync(connection, session).ConfigureAwait(false);
    }

    private void ScheduleRetry(int generation)
    {
        TimeSpan delay;
        lock (_lock)
        {
            if (_attempt >= RetryDelays.Length) return;
            delay = RetryDelays[_attempt++];
        }
        _ = Task.Delay(delay, _stopped.Token).ContinueWith(_ =>
        {
            lock (_lock)
            {
                // Another change came meanwhile: that one binds.
                if (_stopped.IsCancellationRequested || generation != _generation) return;
                Bump();
            }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void SetStatus(ShortcutStatus status)
    {
        lock (_lock)
        {
            if (_status == status) return;
            _status = status;
        }
        Ui.Post(() => StatusChanged?.Invoke());
    }

    // ---- Signals ----------------------------------------------------------------------------------------------------

    /// <summary>Under no lock; the loop is the only caller. Watches Activated and ShortcutsChanged, the portal's owner and the connection, once per connection.</summary>
    private async Task EnsureWatchesAsync(DBusConnection connection)
    {
        lock (_lock)
        {
            if (_watched == connection) return;
            DisposeWatches();
        }
        var owner = await Portal.OwnerAsync(connection).ConfigureAwait(false);
        List<IDisposable> watches = [];
        try
        {
            watches.Add(await WatchShortcutSignalAsync(connection, owner, "Activated", OnActivated).ConfigureAwait(false));
            watches.Add(await WatchShortcutSignalAsync(connection, owner, "Deactivated", OnDeactivated).ConfigureAwait(false));
            watches.Add(await connection.WatchSignalAsync<(string Sender, string Session)>(null, Portal.ObjectPath, Interface, "ShortcutsChanged",
                (Message m, object? _) =>
                {
                    try
                    {
                        return (m.SenderAsString ?? "", m.GetBodyReader().ReadObjectPathAsString());
                    }
                    catch (Exception error)
                    {
                        Log.Event("portal signal unreadable", ("signal", "ShortcutsChanged"), ("error", error.GetType().Name));
                        return ("", "");
                    }
                },
                (Notification<(string Sender, string Session)> notification) =>
                {
                    try
                    {
                        if (notification.HasValue && notification.Value.Sender == Portal.CurrentOwner(owner)) OnShortcutsChanged(notification.Value.Session);
                    }
                    catch (Exception error)
                    {
                        Log.Event("portal signal handler failed", ("signal", "ShortcutsChanged"), ("error", error.GetType().Name));
                    }
                }, ObserverFlags.None, false, null).ConfigureAwait(false));
        }
        catch
        {
            foreach (var watch in watches) watch.Dispose();
            throw;
        }
        lock (_lock)
        {
            if (_stopped.IsCancellationRequested)
            {
                foreach (var watch in watches) watch.Dispose();
                return;
            }
            (_watched, _owner, _watches) = (connection, owner, watches);
        }
        _ = WatchOwnerAsync(connection, owner);
        _ = WatchDisconnectAsync(connection);
    }

    /// <summary>Under <see cref="_lock"/>.</summary>
    private void DisposeWatches()
    {
        foreach (var watch in _watches) watch.Dispose();
        (_watches, _watched, _owner) = ([], null, null);
    }

    /// <summary>Watches the portal's <paramref name="member"/> (<c>Activated</c> or <c>Deactivated</c>: <c>o session, s shortcut, t, a{sv}</c>); the handler runs only for the portal's current owner.</summary>
    private static async Task<IDisposable> WatchShortcutSignalAsync(DBusConnection connection, NameOwnerWatcher owner, string member,
        Action<string, string> handler) =>
        await connection.WatchSignalAsync<(string Sender, string Session, string Shortcut)>(null, Portal.ObjectPath, Interface, member,
            (Message m, object? _) =>
            {
                try
                {
                    var reader = m.GetBodyReader();
                    return (m.SenderAsString ?? "", reader.ReadObjectPathAsString(), reader.ReadString());
                }
                catch (Exception error)
                {
                    Log.Event("portal signal unreadable", ("signal", member), ("error", error.GetType().Name));
                    return ("", "", "");
                }
            },
            (Notification<(string Sender, string Session, string Shortcut)> notification) =>
            {
                try
                {
                    if (!notification.HasValue) return;
                    var (sender, session, shortcut) = notification.Value;
                    if (sender != Portal.CurrentOwner(owner)) return;
                    handler(session, shortcut);
                }
                catch (Exception error)
                {
                    Log.Event("portal signal handler failed", ("signal", member), ("error", error.GetType().Name));
                }
            }, ObserverFlags.None, false, null).ConfigureAwait(false);

    /// <summary>A press: for the bound session and our shortcut id only, and once per held key.</summary>
    private void OnActivated(string session, string shortcut)
    {
        lock (_lock)
        {
            if (_session is null || session != _session || shortcut != _shortcutId) return;
            if (!_filter.Activated(Environment.TickCount64)) return;
        }
        Log.Event("hotkey pressed");
        Ui.Post(() =>
        {
            ReadKeyRepeat();
            Pressed?.Invoke();
        });
    }

    private void OnDeactivated(string session, string shortcut)
    {
        lock (_lock)
        {
            if (_session is null || session != _session || shortcut != _shortcutId) return;
            _filter.Deactivated(Environment.TickCount64);
        }
    }

    /// <summary>
    /// The user's key repeat settings (<c>org.gnome.desktop.peripherals.keyboard</c>) for <see cref="ShortcutPressFilter.HeldWait"/>;
    /// without that schema (another desktop) the longest wait GNOME offers applies. GLib main loop.
    /// </summary>
    private void ReadKeyRepeat()
    {
        long wait;
        try
        {
            const string schema = "org.gnome.desktop.peripherals.keyboard";
            if (Gio.SettingsSchemaSource.GetDefault()?.Lookup(schema, true) is null)
            {
                wait = KeyRepeat.UnknownWait;
            }
            else
            {
                var settings = Gio.Settings.New(schema);
                wait = KeyRepeat.ReleaseWait(settings.GetBoolean("repeat"), settings.GetUint("delay"), settings.GetUint("repeat-interval"));
            }
        }
        catch (Exception error)
        {
            Log.Event("key repeat settings unreadable", ("error", error.GetType().Name));
            wait = KeyRepeat.UnknownWait;
        }
        lock (_lock) _filter.HeldWait = wait;
    }

    /// <summary>The portal says our shortcuts changed (the user edited the trigger in GNOME's settings): read them again.</summary>
    private void OnShortcutsChanged(string session)
    {
        lock (_lock)
        {
            if (session != _session) return;
        }
        _ = RefreshTriggerAsync();
    }

    private async Task RefreshTriggerAsync()
    {
        DBusConnection? connection;
        string? session, id;
        lock (_lock) (connection, session, id) = (_connection, _session, _shortcutId);
        if (connection is null || session is null || id is null) return;
        try
        {
            var reply = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, Interface, "ListShortcuts", "oa{sv}", MessageFlags.None);
                writer.WriteObjectPath(session);
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
            }, SessionWait, _stopped.Token).ConfigureAwait(false);
            if (reply.Code != Portal.ResponseSuccess) return;
            var trigger = TriggerOf(reply.Results, id, out var listed);
            lock (_lock)
            {
                if (session != _session || !listed) return;
            }
            // No trigger: the user removed the shortcut.
            SetStatus(trigger is null ? new(ShortcutState.Refused) : new(ShortcutState.Bound, trigger));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log.Event("shortcuts list failed", ("error", error.GetType().Name), ("dbus", DBus.ErrorName(error)));
        }
    }

    private void OnSessionClosed(string session)
    {
        lock (_lock)
        {
            if (session != _session) return;
            (_session, _shortcutId, _boundOwner) = (null, null, null);
            _sessionClosed?.Dispose();
            _sessionClosed = null;
            // A bind that held for a while is a fresh start; one that closes at once keeps counting toward the limit.
            if (Environment.TickCount64 - _boundAt > 60_000) _attempt = 0;
        }
        Log.Event("shortcuts session closed");
        SetStatus(new(ShortcutState.Failed));
        // Not at once: a compositor that keeps closing the session would otherwise keep asking the user.
        int generation;
        lock (_lock) generation = _generation;
        ScheduleRetry(generation);
    }

    /// <summary>
    /// Follows the portal's owner: a portal that appears (or restarts, which ends our session) is a reason to bind again,
    /// unless the session already bound under that owner.
    /// </summary>
    private async Task WatchOwnerAsync(DBusConnection connection, NameOwnerWatcher watcher)
    {
        try
        {
            var current = watcher.GetCurrentOwner();
            while (!_stopped.IsCancellationRequested)
            {
                if (current is null)
                {
                    current = await watcher.WaitForOwnerAsync(_stopped.Token).ConfigureAwait(false);
                    OnPortalOwner(connection, watcher);
                    continue;
                }
                using var changed = CancellationTokenSource.CreateLinkedTokenSource(watcher.GetOwnerChangedCancellationToken(current), _stopped.Token);
                try
                {
                    await Task.Delay(Timeout.Infinite, changed.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The owner changed, or we stop.
                }
                if (_stopped.IsCancellationRequested) return;
                lock (_lock)
                {
                    if (_watched != connection) return;
                }
                current = watcher.GetCurrentOwner();
                if (current is not null) OnPortalOwner(connection, watcher);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log.Event("shortcuts owner watch failed", ("error", error.GetType().Name));
        }
    }

    private void OnPortalOwner(DBusConnection connection, NameOwnerWatcher watcher)
    {
        lock (_lock)
        {
            if (_stopped.IsCancellationRequested || _watched != connection || _wanted is null) return;
            if (_status.State == ShortcutState.Bound && _boundOwner == Portal.CurrentOwner(watcher)) return;
            if (_status.State is ShortcutState.Starting or ShortcutState.Refused or ShortcutState.Unsupported) return;
            _attempt = 0;
            Log.Event("shortcuts: the portal appeared or restarted, binding again");
            Bump();
        }
    }

    /// <summary>The bus connection ended: bind again on a new one after a pause (the bus may be restarting).</summary>
    private async Task WatchDisconnectAsync(DBusConnection connection)
    {
        try
        {
            await connection.DisconnectedAsync().ConfigureAwait(false);
            lock (_lock)
            {
                if (_watched != connection) return;
                DisposeWatches();
                (_connection, _session, _shortcutId, _boundOwner) = (null, null, null, null);
                _sessionClosed?.Dispose();
                _sessionClosed = null;
            }
            Log.Event("shortcuts: the session bus connection ended");
            if (_stopped.IsCancellationRequested) return;
            lock (_lock)
            {
                if (_wanted is null || _status.State is ShortcutState.Starting or ShortcutState.Refused or ShortcutState.Unsupported) return;
            }
            SetStatus(new(ShortcutState.Failed));
            await Task.Delay(TimeSpan.FromSeconds(2), _stopped.Token).ConfigureAwait(false);
            lock (_lock)
            {
                if (_wanted is not null) Bump();
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log.Event("shortcuts connection watch failed", ("error", error.GetType().Name));
        }
    }

    /// <summary>
    /// The <c>trigger_description</c> of shortcut <paramref name="id"/> in a Response's <c>shortcuts</c> (<c>a(sa{sv})</c>); null
    /// when it has none. <paramref name="listed"/> is false when the list is missing or unreadable (an untrusted reply).
    /// </summary>
    private static string? TriggerOf(Dictionary<string, VariantValue> results, string id, out bool listed)
    {
        listed = false;
        try
        {
            if (!results.TryGetValue("shortcuts", out var shortcuts)) return null;
            string? found = null;
            for (var i = 0; i < shortcuts.Count; i++)
            {
                var shortcut = shortcuts.GetItem(i);
                if (shortcut.GetItem(0).GetString() != id) continue;
                var options = shortcut.GetItem(1).GetDictionary<string, VariantValue>();
                if (options.TryGetValue("trigger_description", out var trigger) && trigger.GetString() is { Length: > 0 } text) found = PortalAccelerator.PrettyTrigger(text);
            }
            listed = true;
            return found;
        }
        catch (Exception error)
        {
            Log.Event("portal shortcut list unreadable", ("error", error.GetType().Name));
            listed = false;
            return null;
        }
    }

    /// <summary>The portal answered CreateSession with a refusal: this desktop has no usable portal for the app.</summary>
    private sealed class PortalUnavailableException : Exception;
}
