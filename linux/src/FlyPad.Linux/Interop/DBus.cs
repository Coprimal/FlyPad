#if DEBUG
using Tmds.DBus.Protocol;

namespace FlyPad.Linux.Interop;

/// <summary>
/// The app's one session-bus connection and one system-bus connection (Tmds.DBus.Protocol, spikes/decisions.md 1.4),
/// shared by every Linux service: each created on first use, then reused; never dispose them. Our own
/// <c>new DBusConnection(address)</c>, not the auto-connect <c>DBusConnection.Session</c>, whose <c>UniqueName</c> throws.
/// A failed connect is not kept: the next call tries again. Thread-safe; nothing here captures the caller's
/// synchronization context.
/// </summary>
public static class DBus
{
    /// <summary>Writes a message. <see cref="MessageWriter"/> is a ref struct: a helper given it by value writes into a
    /// copy, and the call never goes out.</summary>
    public delegate void MessageBody(ref MessageWriter writer);

    private static readonly Lock s_lock = new();
    private static readonly TaskCompletionSource s_portalRegistration = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task<DBusConnection>? s_session;
    private static Task<DBusConnection>? s_system;

    /// <summary>
    /// Completes once the app's <c>org.freedesktop.host.portal.Registry.Register</c> call on the session connection has
    /// ended, whether it worked or not (the App's DesktopRegistration, at each start of the main instance). A portal
    /// call made before it would leave the connection without an app id , so portal sessions wait for it.
    /// </summary>
    public static Task PortalRegistration => s_portalRegistration.Task;

    /// <summary>Completes <see cref="PortalRegistration"/>; later calls do nothing.</summary>
    public static void PortalRegistrationEnded() => s_portalRegistration.TrySetResult();

    /// <summary>The shared session connection. Throws (from the task) when there is no session bus.</summary>
    public static Task<DBusConnection> SessionAsync()
    {
        lock (s_lock)
        {
            if (s_session is null || s_session.IsFaulted || s_session.IsCanceled)
                s_session = Task.Run(() => ConnectAsync(DBusAddress.Session, "session"));
            return s_session;
        }
    }

    /// <summary>The shared system connection (logind, UPower). Throws (from the task) when there is no system bus.</summary>
    public static Task<DBusConnection> SystemAsync()
    {
        lock (s_lock)
        {
            if (s_system is null || s_system.IsFaulted || s_system.IsCanceled)
                s_system = Task.Run(() => ConnectAsync(DBusAddress.System, "system"));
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

    private static async Task<DBusConnection> ConnectAsync(string? address, string bus)
    {
        if (address is null) throw new InvalidOperationException($"There is no D-Bus {bus} bus address.");
        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
#endif
