using Tmds.DBus.Protocol;

namespace FlyPad.Linux.Interop;

/// <summary>
/// The app's one session-bus connection and one system-bus connection (Tmds.DBus.Protocol, spikes/decisions.md 1.4),
/// shared by every Linux service: each created on first use, then reused; never dispose them. Our own
/// <c>new DBusConnection(address)</c>, not the auto-connect <c>DBusConnection.Session</c>, whose <c>UniqueName</c> throws.
/// A failed connect is not kept. A connection that was lost (the bus went away) is dropped from the cache, so the next call
/// connects again (each connection is a new bus client: its name, handlers and portal registration are gone, so each service
/// watches <c>DisconnectedAsync</c> of its connection and sets up again). Thread-safe; nothing here captures the caller's synchronization context.
/// </summary>
public static class DBus
{
    /// <summary>Writes a message. <see cref="MessageWriter"/> is a ref struct: a helper given it by value writes into a
    /// copy, and the call never goes out.</summary>
    public delegate void MessageBody(ref MessageWriter writer);

    private static readonly Lock s_lock = new();
    private static readonly TaskCompletionSource s_desktopPrepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task<DBusConnection>? s_session;
    private static Task<DBusConnection>? s_system;

    /// <summary>
    /// Completes once the user's launcher entry is written or removed (<c>DesktopRegistration</c>, at each start of the main
    /// instance), whether it worked or not. The portal's <c>Registry.Register</c> needs that file, so portal calls wait for it.
    /// </summary>
    public static Task DesktopPrepared => s_desktopPrepared.Task;

    /// <summary>Completes <see cref="DesktopPrepared"/>; later calls do nothing.</summary>
    public static void MarkDesktopPrepared() => s_desktopPrepared.TrySetResult();

    /// <summary>The shared session connection. Throws (from the task) when there is no session bus.</summary>
    public static Task<DBusConnection> SessionAsync()
    {
        lock (s_lock)
        {
            if (s_session is null || s_session.IsFaulted || s_session.IsCanceled)
                s_session = Task.Run(() => ConnectAsync(DBusAddress.Session, "session", isSession: true));
            return s_session;
        }
    }

    /// <summary>The shared system connection (logind, UPower). Throws (from the task) when there is no system bus.</summary>
    public static Task<DBusConnection> SystemAsync()
    {
        lock (s_lock)
        {
            if (s_system is null || s_system.IsFaulted || s_system.IsCanceled)
                s_system = Task.Run(() => ConnectAsync(DBusAddress.System, "system", isSession: false));
            return s_system;
        }
    }

    /// <summary>A message built by <paramref name="body"/> on <paramref name="connection"/>.</summary>
    public static MessageBuffer Build(DBusConnection connection, MessageBody body)
    {
        var writer = connection.GetMessageWriter();
        try
        {
            body(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>Sends a method call on the session connection and waits for its (ignored) reply; a D-Bus error throws
    /// <see cref="DBusException"/>.</summary>
    public static async Task CallAsync(MessageBody body)
    {
        var connection = await SessionAsync().ConfigureAwait(false);
        await connection.CallMethodAsync(Build(connection, body)).ConfigureAwait(false);
    }

    /// <summary>The D-Bus error name of <paramref name="error"/> (or of what it wraps), or null when it is not a D-Bus error reply.</summary>
    public static string? ErrorName(Exception error) => error.GetBaseException() is DBusErrorReplyException reply ? reply.ErrorName : null;

    private static async Task<DBusConnection> ConnectAsync(string? address, string bus, bool isSession)
    {
        if (address is null) throw new InvalidOperationException($"There is no D-Bus {bus} bus address.");
        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        _ = WatchLostAsync(connection, bus, isSession);
        return connection;
    }

    /// <summary>Drops a connection that ended from the cache and says so.</summary>
    private static async Task WatchLostAsync(DBusConnection connection, string bus, bool isSession)
    {
        try
        {
            await connection.DisconnectedAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Log.Event("dbus watch failed", ("bus", bus), ("error", error.GetType().Name));
        }
        lock (s_lock)
        {
            ref var cached = ref (isSession ? ref s_session : ref s_system);
            if (cached is { IsCompletedSuccessfully: true } task && ReferenceEquals(task.Result, connection)) cached = null;
        }
        Log.Event("dbus connection lost", ("bus", bus));
    }
}
