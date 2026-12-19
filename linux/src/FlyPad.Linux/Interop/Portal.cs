using System.Runtime.CompilerServices;
using Tmds.DBus.Protocol;

namespace FlyPad.Linux.Interop;

/// <summary>
/// xdg-desktop-portal calls on the shared session connection (<see cref="DBus"/>): a method that answers with a Request
/// object and later its <c>Response(u, a{sv})</c> signal, and <c>Session.Close</c>. A portal signal counts only when its
/// sender is the portal's current owner (<see cref="OwnerAsync"/>, kept up to date from NameOwnerChanged): another bus client
/// could emit the same signal at a path it can predict. Before its first portal call a connection registers the app id
/// (<c>Registry.Register</c>, once per connection) after <see cref="DBus.DesktopPrepared"/>. Thread-safe; nothing here
/// captures the caller's synchronization context.
/// </summary>
internal static class Portal
{
    public const string Service = "org.freedesktop.portal.Desktop";
    public const string ObjectPath = "/org/freedesktop/portal/desktop";
    public const string SessionInterface = "org.freedesktop.portal.Session";
    private const string RequestInterface = "org.freedesktop.portal.Request";

    /// <summary>The portal's answer to a request: 0 success, 1 cancelled by the user, 2 any other end.</summary>
    public const uint ResponseSuccess = 0;
    public const uint ResponseCancelled = 1;

    // The portal answers a call at once (results come with Response); a first start of xdg-desktop-portal by D-Bus
    // activation can take a few seconds.
    private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(30);

    // Longer than DesktopRegistration's own work.
    private static readonly TimeSpan DesktopWait = TimeSpan.FromSeconds(20);

    private static readonly ConditionalWeakTable<DBusConnection, Registration> s_registered = [];
    private static readonly ConditionalWeakTable<DBusConnection, Task<NameOwnerWatcher>> s_owners = [];

    /// <summary>Writes a portal call whose options carry <c>handle_token</c> = the given token.</summary>
    public delegate void RequestBody(ref MessageWriter writer, string token);

    /// <summary>A portal reply that is a request's <c>Response</c>.</summary>
    public readonly record struct Reply(uint Code, Dictionary<string, VariantValue> Results);

    /// <summary>A fresh token for <c>handle_token</c> and <c>session_handle_token</c> (letters, digits, <c>_</c>).</summary>
    public static string NewToken() => "flypad_" + Guid.NewGuid().ToString("N");

    /// <summary>The watcher of the portal's name on <paramref name="connection"/> (created once per connection).</summary>
    public static Task<NameOwnerWatcher> OwnerAsync(DBusConnection connection)
    {
        lock (s_owners)
        {
            if (s_owners.TryGetValue(connection, out var existing) && !existing.IsFaulted) return existing;
            var created = connection.WatchNameOwnerAsync(Service);
            s_owners.AddOrUpdate(connection, created);
            return created;
        }
    }

    /// <summary>The portal's unique bus name now, or null when it has no owner.</summary>
    public static string? CurrentOwner(NameOwnerWatcher watcher) =>
        watcher.GetCurrentOwner() is { } owner ? NameOwnerWatcher.GetOwnerBusName(owner) : null;

    /// <summary>The registration of one connection: the portal owner it registered with, or null when it failed.</summary>
    private sealed class Registration
    {
        public Task<string?>? Task;
    }

    /// <summary>
    /// Registers the app id with the portal, after the desktop entry is prepared: once per connection and portal owner (a
    /// restarted portal has forgotten it), and again after a failure (at most one retry per call). A failure is logged and not
    /// raised: the calls that follow then fail with the portal's own error (the "no portal" fallback of Settings). Throws only
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task EnsureRegisteredAsync(DBusConnection connection, CancellationToken cancellationToken)
    {
        var watcher = await OwnerAsync(connection).ConfigureAwait(false);
        var entry = s_registered.GetOrCreateValue(connection);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Task<string?> task;
            lock (entry) task = entry.Task ??= RegisterAsync(connection, watcher);
            var registeredWith = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var current = CurrentOwner(watcher);
            // Registered with the portal that is there now (or there is none: the call that follows fails by itself).
            if (registeredWith is not null && (current is null || registeredWith == current)) return;
            if (registeredWith == "" && current is not null)
            {
                // The owner was not known yet when the call ended: it is the one that took it.
                lock (entry) entry.Task = Task.FromResult<string?>(current);
                return;
            }
            lock (entry)
            {
                if (ReferenceEquals(entry.Task, task)) entry.Task = null;
            }
        }
    }

    /// <summary>Registers and returns the portal owner that took the call; null on failure.</summary>
    private static async Task<string?> RegisterAsync(DBusConnection connection, NameOwnerWatcher watcher)
    {
        try
        {
            try
            {
                await DBus.DesktopPrepared.WaitAsync(DesktopWait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.Event("portal: desktop entry not ready, registering anyway");
            }
            await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(Service, ObjectPath, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", MessageFlags.None);
                writer.WriteString("com.math2it.flypad");
                writer.WriteDictionary(new Dictionary<string, VariantValue>());
            })).WaitAsync(CallWait).ConfigureAwait(false);
            Log.Event("portal registered");
            // The call may have started the portal: its owner is known only now.
            return CurrentOwner(watcher) ?? "";
        }
        catch (Exception error)
        {
            Log.Event("portal register failed", ("error", error.GetType().Name), ("dbus", DBus.ErrorName(error)));
            return null;
        }
    }

    /// <summary>
    /// Calls a portal method that returns a Request handle and waits for the request's <c>Response(u, a{sv})</c> from the
    /// portal: watched at the path the token predicts before the call, so it can't be missed. <paramref name="responseWait"/>
    /// null means no time limit (the response may wait for the user in a dialog); <paramref name="cancellationToken"/> ends
    /// the wait and closes the request (best effort). A wait that times out throws <see cref="TimeoutException"/>.
    /// </summary>
    public static async Task<Reply> RequestAsync(DBusConnection connection, RequestBody body, TimeSpan? responseWait,
        CancellationToken cancellationToken)
    {
        await EnsureRegisteredAsync(connection, cancellationToken).ConfigureAwait(false);
        var owner = await OwnerAsync(connection).ConfigureAwait(false);
        var sender = connection.UniqueName ?? throw new InvalidOperationException("no unique name on the bus");
        var token = NewToken();
        var expected = $"{ObjectPath}/request/{sender.TrimStart(':').Replace('.', '_')}/{token}";
        var response = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = await WatchResponseAsync(connection, owner, expected, response).ConfigureAwait(false);
        var message = DBus.Build(connection, (ref MessageWriter writer) => body(ref writer, token));
        var handle = await connection.CallMethodAsync(message,
                (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString())
            .WaitAsync(CallWait, cancellationToken).ConfigureAwait(false);
        // A portal older than handle_token (before 0.9) picks its own request path.
        using var moved = handle == expected ? null : await WatchResponseAsync(connection, owner, handle, response).ConfigureAwait(false);
        try
        {
            var wait = response.Task.WaitAsync(cancellationToken);
            return await (responseWait is { } limit ? wait.WaitAsync(limit) : wait).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            _ = CloseAsync(connection, handle, RequestInterface);
            throw;
        }
    }

    /// <summary>
    /// Watches the portal's <c>Session.Closed</c> signal of <paramref name="session"/> (the compositor or the user ended
    /// it). <paramref name="closed"/> runs once, on the connection's thread; also when the connection closes. It must not throw.
    /// </summary>
    public static async Task<IDisposable> WatchSessionClosedAsync(DBusConnection connection, string session, Action closed)
    {
        var owner = await OwnerAsync(connection).ConfigureAwait(false);
        var once = 0;
        return await connection.WatchSignalAsync<string>(null, session, SessionInterface, "Closed",
            (Message m, object? _) => m.SenderAsString ?? "",
            (Notification<string> notification) =>
            {
                try
                {
                    if (notification.HasValue && notification.Value != CurrentOwner(owner)) return;
                    if ((notification.HasValue || notification.IsCompletion) && Interlocked.Exchange(ref once, 1) == 0) closed();
                }
                catch (Exception error)
                {
                    Log.Event("portal closed handler failed", ("error", error.GetType().Name));
                }
            },
            ObserverFlags.EmitOnConnectionClosed, false, null).ConfigureAwait(false);
    }

    /// <summary>Closes a portal session (<c>Session.Close</c>). Never throws.</summary>
    public static Task CloseSessionAsync(DBusConnection connection, string session) => CloseAsync(connection, session, SessionInterface);

    private static async Task CloseAsync(DBusConnection connection, string path, string @interface)
    {
        try
        {
            await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
                    writer.WriteMethodCallHeader(Service, path, @interface, "Close", null, MessageFlags.None)))
                .WaitAsync(CallWait).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Log.Event("portal close failed", ("error", error.GetType().Name), ("dbus", DBus.ErrorName(error)));
        }
    }

    /// <summary>
    /// Watches <c>Response(u response, a{sv} results)</c> at <paramref name="path"/>, from the portal only. The reader and the
    /// handler never throw (a throwing one would close the shared connection); a closed connection ends the wait as a failure.
    /// </summary>
    private static async Task<IDisposable> WatchResponseAsync(DBusConnection connection, NameOwnerWatcher owner, string path,
        TaskCompletionSource<Reply> response) =>
        await connection.WatchSignalAsync<(string Sender, Reply Reply)>(null, path, RequestInterface, "Response",
            (Message m, object? _) =>
            {
                var sender = m.SenderAsString ?? "";
                try
                {
                    var reader = m.GetBodyReader();
                    return (sender, new Reply(reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue()));
                }
                catch (Exception error)
                {
                    Log.Event("portal response unreadable", ("error", error.GetType().Name));
                    return (sender, new Reply(2u, []));
                }
            },
            (Notification<(string Sender, Reply Reply)> notification) =>
            {
                try
                {
                    if (notification.HasValue)
                    {
                        if (notification.Value.Sender == CurrentOwner(owner)) response.TrySetResult(notification.Value.Reply);
                        else Log.Event("portal response from another sender ignored");
                    }
                    else if (notification.IsCompletion)
                    {
                        response.TrySetException(new IOException("The session bus connection closed."));
                    }
                }
                catch (Exception error)
                {
                    Log.Event("portal response handler failed", ("error", error.GetType().Name));
                }
            },
            ObserverFlags.EmitOnConnectionClosed, false, null).ConfigureAwait(false);
}
