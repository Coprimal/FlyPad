#if DEBUG
using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace FlyPad.Linux.Interop;

/// <summary>
/// xdg-desktop-portal calls on the shared session connection (<see cref="DBus"/>): a method that answers with a Request
/// object and later its <c>Response(u, a{sv})</c> signal, and <c>Session.Close</c>. Every portal call waits first for the
/// app's portal registration (<see cref="DBus.PortalRegistration"/>). The same pattern as GlobalHotKeys' own
/// copy. Thread-safe; nothing here captures the caller's synchronization context.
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

    // Longer than DesktopRegistration's own waits (its xdg-mime commands, then Register).
    private static readonly TimeSpan RegistrationWait = TimeSpan.FromSeconds(20);

    /// <summary>Writes a portal call whose options carry <c>handle_token</c> = the given token.</summary>
    public delegate void RequestBody(ref MessageWriter writer, string token);

    /// <summary>
    /// Waits for the app's portal registration (at most <see cref="RegistrationWait"/>: then calls go on without it), so
    /// the portal knows the app id. Throws only <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task WaitForRegistrationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await DBus.PortalRegistration.WaitAsync(RegistrationWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Debug.WriteLine("FlyPad: portal: no portal registration yet; calling anyway");
        }
    }

    /// <summary>A fresh token for <c>handle_token</c> and <c>session_handle_token</c> (letters, digits, <c>_</c>).</summary>
    public static string NewToken() => "flypad_" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// Calls a portal method that returns a Request handle and waits for the request's <c>Response(u, a{sv})</c>: watched
    /// at the path the token predicts before the call, so it can't be missed. No time limit on the response (it may wait
    /// for the user in a dialog); <paramref name="cancellationToken"/> ends the wait and closes the request (best effort).
    /// </summary>
    public static async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(DBusConnection connection,
        RequestBody body, CancellationToken cancellationToken)
    {
        var sender = connection.UniqueName ?? throw new InvalidOperationException("no unique name on the bus");
        var token = NewToken();
        var expected = $"{ObjectPath}/request/{sender.TrimStart(':').Replace('.', '_')}/{token}";
        var response = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = await WatchResponseAsync(connection, expected, response).ConfigureAwait(false);
        var message = DBus.Build(connection, (ref MessageWriter writer) => body(ref writer, token));
        var handle = await connection.CallMethodAsync(message,
                (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString())
            .WaitAsync(CallWait, cancellationToken).ConfigureAwait(false);
        // A portal older than handle_token (before 0.9) picks its own request path.
        using var moved = handle == expected ? null : await WatchResponseAsync(connection, handle, response).ConfigureAwait(false);
        try
        {
            return await response.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = CloseAsync(handle, RequestInterface);
            throw;
        }
    }

    /// <summary>
    /// Watches the portal's <c>Session.Closed</c> signal of <paramref name="session"/> (the compositor or the user ended
    /// it: GNOME's "Stop sharing"). <paramref name="closed"/> runs once, on the connection's thread; also when the
    /// connection closes. It must not throw.
    /// </summary>
    public static async Task<IDisposable> WatchSessionClosedAsync(DBusConnection connection, string session, Action closed)
    {
        var once = 0;
        return await connection.WatchSignalAsync<bool>(null, session, SessionInterface, "Closed",
            (Message _, object? _) => true,
            (Notification<bool> notification) =>
            {
                if ((notification.HasValue || notification.IsCompletion) && Interlocked.Exchange(ref once, 1) == 0) closed();
            },
            ObserverFlags.EmitOnConnectionClosed, false, null).ConfigureAwait(false);
    }

    /// <summary>Closes a portal session (<c>Session.Close</c>). Never throws.</summary>
    public static Task CloseSessionAsync(string session) => CloseAsync(session, SessionInterface);

    private static async Task CloseAsync(string path, string @interface)
    {
        try
        {
            await DBus.CallAsync((ref MessageWriter writer) =>
                    writer.WriteMethodCallHeader(Service, path, @interface, "Close", null, MessageFlags.None))
                .WaitAsync(CallWait).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Debug.WriteLine($"FlyPad: portal: could not close {path}: {e.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// Watches <c>Response(u response, a{sv} results)</c> at <paramref name="path"/>. The reader and the handler never
    /// throw (a throwing one would close the shared connection); a closed connection ends the wait as a failure.
    /// </summary>
    private static async Task<IDisposable> WatchResponseAsync(DBusConnection connection, string path,
        TaskCompletionSource<(uint, Dictionary<string, VariantValue>)> response) =>
        await connection.WatchSignalAsync<(uint, Dictionary<string, VariantValue>)>(null, path, RequestInterface, "Response",
            (Message m, object? _) =>
            {
                try
                {
                    var reader = m.GetBodyReader();
                    return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
                }
                catch (Exception)
                {
                    return (2u, new Dictionary<string, VariantValue>());
                }
            },
            (Notification<(uint, Dictionary<string, VariantValue>)> notification) =>
            {
                if (notification.HasValue) response.TrySetResult(notification.Value);
                else if (notification.IsCompletion)
                    response.TrySetException(new IOException("The session bus connection closed."));
            },
            ObserverFlags.EmitOnConnectionClosed, false, null).ConfigureAwait(false);
}
#endif
