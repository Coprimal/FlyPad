#if DEBUG
using FlyPad.Linux.Interop;
using Tmds.DBus.Protocol;

namespace FlyPad.Linux.Spikes;

/// <summary>
/// Spike S3: Registry.Register("com.math2it.flypad"), then GlobalShortcuts CreateSession + BindShortcuts (Ctrl+Shift+Space) and
/// the Activated signal, matched on the sender org.freedesktop.portal.Desktop. Logs "shortcuts bound" and "toggle from=portal".
/// </summary>
internal static class SpikePortal
{
    private const string AppId = "com.math2it.flypad";
    private const string Path = "/org/freedesktop/portal/desktop";
    private const string Shortcuts = "org.freedesktop.portal.GlobalShortcuts";
    private static int _running;

    public static async Task RunAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            Log.Line("portal already running");
            return;
        }
        try
        {
            var connection = await DBus.SessionAsync().ConfigureAwait(false);
            Log.Line($"portal session bus connected unique={connection.UniqueName}");
            try
            {
                await DBus.CallAsync((ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader(Portal.Service, Path, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", MessageFlags.None);
                    writer.WriteString(AppId);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>());
                }).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                Log.Line($"portal Register ok app_id={AppId}");
            }
            catch (Exception e)
            {
                Log.Line($"portal Register failed: {e.GetBaseException().Message}");
            }
            finally
            {
                DBus.PortalRegistrationEnded();
            }

            await ReportVersionAsync(connection).ConfigureAwait(false);
            var owner = await NameOwnerAsync(connection, Portal.Service).ConfigureAwait(false);
            Log.Line($"portal service owner={owner}");

            using var activated = await connection.WatchSignalAsync<(string Session, string Shortcut, ulong Time, string Sender)>(null, Path, Shortcuts, "Activated",
                (Message m, object? _) =>
                {
                    var reader = m.GetBodyReader();
                    var session = reader.ReadObjectPathAsString();
                    var shortcut = reader.ReadString();
                    var time = reader.ReadUInt64();
                    return (session, shortcut, time, m.SenderAsString ?? "");
                },
                (Notification<(string Session, string Shortcut, ulong Time, string Sender)> notification) =>
                {
                    if (!notification.HasValue) return;
                    var (session, shortcut, time, sender) = notification.Value;
                    if (sender != owner)
                    {
                        Log.Line($"portal Activated ignored: sender={sender} is not {Portal.Service} ({owner})");
                        return;
                    }
                    var now = Environment.TickCount64;
                    Log.Line($"toggle from=portal shortcut={shortcut} sender={Portal.Service} portal_ts_ms={time} now_ms={now} delta_ms={now - (long)time}");
                    UI.Post(() => SpikeApp.Toggle("portal"));
                }, ObserverFlags.None, false, null).ConfigureAwait(false);

            var started = Environment.TickCount64;
            var (code, results) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Path, Shortcuts, "CreateSession", "a{sv}", MessageFlags.None);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["handle_token"] = VariantValue.String(token),
                    ["session_handle_token"] = VariantValue.String(Portal.NewToken()),
                });
            }, CancellationToken.None).ConfigureAwait(false);
            if (code != 0 || !results.TryGetValue("session_handle", out var handle))
            {
                Log.Line($"portal CreateSession failed response={code}");
                return;
            }
            var session = handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
            Log.Line($"portal CreateSession ok session={session} ms={Environment.TickCount64 - started}");

            started = Environment.TickCount64;
            var (bindCode, bindResults) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Path, Shortcuts, "BindShortcuts", "oa(sa{sv})sa{sv}", MessageFlags.None);
                writer.WriteObjectPath(session);
                var array = writer.WriteArrayStart(DBusType.Struct);
                writer.WriteStructureStart();
                writer.WriteString("toggle");
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["description"] = VariantValue.String("Show or hide FlyPad"),
                    ["preferred_trigger"] = VariantValue.String("CTRL+SHIFT+space"),
                });
                writer.WriteArrayEnd(array);
                writer.WriteString("");
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
            }, CancellationToken.None).ConfigureAwait(false);
            var bound = Describe(bindResults);
            Log.Line(bindCode == 0
                ? $"shortcuts bound response=0 ms={Environment.TickCount64 - started} {bound}"
                : $"shortcuts bind refused response={bindCode} ms={Environment.TickCount64 - started} {bound}");
            await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Line($"portal failed: {e.GetBaseException().Message}");
        }
    }

    private static string Describe(Dictionary<string, VariantValue> results)
    {
        if (!results.TryGetValue("shortcuts", out var list)) return "(no shortcuts in the response)";
        try
        {
            var parts = new List<string>();
            foreach (var item in list.GetArray<VariantValue>())
            {
                var id = item.GetItem(0).GetString();
                var dict = item.GetItem(1).GetDictionary<string, VariantValue>();
                parts.Add($"{id}={(dict.TryGetValue("trigger_description", out var d) ? d.GetString() : "?")}");
            }
            return "shortcuts=[" + string.Join(", ", parts) + "]";
        }
        catch (Exception e)
        {
            return $"(unreadable shortcut list: {e.Message})";
        }
    }

    private static async Task ReportVersionAsync(DBusConnection connection)
    {
        try
        {
            var version = await connection.CallMethodAsync(
                DBus.Build(connection, (ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader(Portal.Service, Path, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.None);
                    writer.WriteString(Shortcuts);
                    writer.WriteString("version");
                }),
                (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetUInt32()).ConfigureAwait(false);
            var xml = await connection.CallMethodAsync(
                DBus.Build(connection, (ref MessageWriter writer) =>
                    writer.WriteMethodCallHeader(Portal.Service, Path, "org.freedesktop.DBus.Introspectable", "Introspect", null, MessageFlags.None)),
                (Message m, object? _) => m.GetBodyReader().ReadString()).ConfigureAwait(false);
            var start = xml.IndexOf("name=\"org.freedesktop.portal.GlobalShortcuts\"", StringComparison.Ordinal);
            var section = start < 0 ? "" : xml[start..];
            Log.Line($"portal GlobalShortcuts version={version} has_ConfigureShortcuts={section.Contains("name=\"ConfigureShortcuts\"", StringComparison.Ordinal)} has_ListShortcuts={section.Contains("name=\"ListShortcuts\"", StringComparison.Ordinal)}");
        }
        catch (Exception e)
        {
            Log.Line($"portal version/introspection failed: {e.GetBaseException().Message}");
        }
    }

    private static Task<string> NameOwnerAsync(DBusConnection connection, string name) =>
        connection.CallMethodAsync(
            DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "s", MessageFlags.None);
                writer.WriteString(name);
            }),
            (Message m, object? _) => m.GetBodyReader().ReadString());
}
#endif
