#if DEBUG
using FlyPad.Linux.Interop;
using Tmds.DBus.Protocol;

namespace FlyPad.Linux.Spikes;

/// <summary>
/// Spike S4: a StatusNotifierItem + dbusmenu over Tmds.DBus.Protocol (the pattern of EchoDiar's NotifyIcon). The D-Bus thread
/// only decodes calls; every effect on the app is posted to the GLib main loop. Without a StatusNotifierWatcher it runs in a clean
/// "no tray" mode and registers when a watcher appears (NameOwnerChanged). The icon swaps between a plain and a badged pixmap.
/// </summary>
internal static class SpikeTray
{
    private const string WatcherName = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string ItemInterface = "org.kde.StatusNotifierItem";
    private const string ItemPath = "/StatusNotifierItem";
    private const string MenuInterface = "com.canonical.dbusmenu";
    private const string MenuPath = "/MenuBar";

    private static readonly string[] Labels = ["", "Show or hide panel", "Toggle badge", "Quit FlyPad"];
    private static readonly object Gate = new();
    private static DBusConnection? _connection;
    private static string _busName = "";
    private static bool _badge;
    private static int _started;
    private static uint _revision = 1;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = RunAsync();
    }

    public static void Command(string verb)
    {
        switch (verb)
        {
            case "start":
                Start();
                break;
            case "badge":
                lock (Gate) _badge = !_badge;
                Log.Line($"tray badge={(_badge ? "on" : "off")}");
                Emit(ItemPath, ItemInterface, "NewIcon");
                break;
            default:
                Log.Line("tray needs: start | badge");
                break;
        }
    }

    private static async Task RunAsync()
    {
        try
        {
            var connection = await DBus.SessionAsync().ConfigureAwait(false);
            _busName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
            connection.AddMethodHandler(new ItemObject());
            connection.AddMethodHandler(new MenuObject());
            lock (Gate) _connection = connection;
            await connection.RequestNameAsync(_busName, RequestNameOptions.None).ConfigureAwait(false);
            Log.Line($"tray name owned {_busName} thread={Environment.CurrentManagedThreadId}");

            using var watcher = await connection.WatchNameOwnerAsync(WatcherName).ConfigureAwait(false);
            var first = true;
            while (true)
            {
                var owner = watcher.GetCurrentOwner();
                if (owner is null)
                {
                    Log.Line($"tray: no {WatcherName} on the session bus (no tray host): no-tray mode, waiting for NameOwnerChanged");
                    owner = await watcher.WaitForOwnerAsync(CancellationToken.None).ConfigureAwait(false);
                    Log.Line($"tray: NameOwnerChanged: {WatcherName} is now owned by {owner}");
                    await Task.Delay(1000).ConfigureAwait(false);
                }
                else if (!first)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                }
                first = false;
                try
                {
                    await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
                    {
                        writer.WriteMethodCallHeader(WatcherName, WatcherPath, WatcherName, "RegisterStatusNotifierItem", "s", MessageFlags.None);
                        writer.WriteString(_busName);
                    })).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Log.Line("tray: registered with the tray host");
                }
                catch (Exception e)
                {
                    Log.Line($"tray: RegisterStatusNotifierItem failed: {e.GetBaseException().Message}");
                }
                using var changed = CancellationTokenSource.CreateLinkedTokenSource(watcher.GetOwnerChangedCancellationToken(owner));
                try
                {
                    await Task.Delay(Timeout.Infinite, changed.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Log.Line("tray: the tray host's owner changed or went away");
                }
            }
        }
        catch (Exception e)
        {
            Log.Line($"tray failed: {e.GetBaseException().Message}");
        }
    }

    private static void Emit(string path, string @interface, string member)
    {
        DBusConnection? connection;
        lock (Gate) connection = _connection;
        if (connection is null) return;
        connection.TrySendMessage(DBus.Build(connection, (ref MessageWriter writer) => writer.WriteSignalHeader(null, path, @interface, member, null)));
    }

    private static void MenuClicked(int id)
    {
        Log.Line($"tray menu click id={id} label=\"{(id is >= 1 and <= 3 ? Labels[id] : "?")}\" thread={Environment.CurrentManagedThreadId}");
        UI.Post(() =>
        {
            Log.Line($"tray menu action id={id} on_main_loop=true thread={Environment.CurrentManagedThreadId}");
            switch (id)
            {
                case 1:
                    SpikeApp.Toggle("tray");
                    break;
                case 2:
                    Command("badge");
                    break;
                case 3:
                    SpikeApp.App.Release();
                    SpikeApp.App.Quit();
                    break;
            }
        });
    }

    private static VariantValue Pixmap(bool badge)
    {
        var images = new Tmds.DBus.Protocol.Array<Struct<int, int, Tmds.DBus.Protocol.Array<byte>>>();
        foreach (var size in new[] { 22, 32 }) images.Add(Struct.Create(size, size, new Tmds.DBus.Protocol.Array<byte>(Pixels(size, badge))));
        return images.AsVariantValue();
    }

    /// <summary>ARGB32 in network byte order: a blue disc, plus a red dot top right when <paramref name="badge"/>.</summary>
    private static byte[] Pixels(int size, bool badge)
    {
        var data = new byte[size * size * 4];
        var c = (size - 1) / 2.0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var i = (y * size + x) * 4;
                var inDisc = Math.Sqrt((x - c) * (x - c) + (y - c) * (y - c)) <= size * 0.42;
                var inBadge = badge && Math.Sqrt((x - size * 0.78) * (x - size * 0.78) + (y - size * 0.22) * (y - size * 0.22)) <= size * 0.2;
                if (inBadge) (data[i], data[i + 1], data[i + 2], data[i + 3]) = (255, 230, 40, 40);
                else if (inDisc) (data[i], data[i + 1], data[i + 2], data[i + 3]) = (255, 52, 120, 246);
            }
        }
        return data;
    }

    private static VariantValue? ItemProperty(string name)
    {
        bool badge;
        lock (Gate) badge = _badge;
        return name switch
        {
            "Category" => VariantValue.String("ApplicationStatus"),
            "Id" => VariantValue.String("flypad"),
            "Title" => VariantValue.String("FlyPad"),
            "Status" => VariantValue.String("Active"),
            "WindowId" => VariantValue.Int32(0),
            "IconName" => VariantValue.String(""),
            "IconPixmap" => Pixmap(badge),
            "ToolTip" => Struct.Create("", new Tmds.DBus.Protocol.Array<Struct<int, int, Tmds.DBus.Protocol.Array<byte>>>(), "FlyPad", "").AsVariantValue(),
            "ItemIsMenu" => VariantValue.Bool(false),
            "Menu" => VariantValue.ObjectPath(new ObjectPath(MenuPath)),
            _ => (VariantValue?)null,
        };
    }

    private static readonly string[] ItemProperties = ["Category", "Id", "Title", "Status", "WindowId", "IconName", "IconPixmap", "ToolTip", "ItemIsMenu", "Menu"];

    private static VariantValue? MenuProperty(string name) => name switch
    {
        "Version" => VariantValue.UInt32(3),
        "TextDirection" => VariantValue.String("ltr"),
        "Status" => VariantValue.String("normal"),
        "IconThemePath" => VariantValue.Array(System.Array.Empty<string>()),
        _ => (VariantValue?)null,
    };

    private static readonly string[] MenuProperties = ["Version", "TextDirection", "Status", "IconThemePath"];

    private static void ReplyProperties(MethodContext context, string @interface, string[] names, Func<string, VariantValue?> get)
    {
        var request = context.Request;
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("Get", "ss"):
            {
                var reader = request.GetBodyReader();
                var asked = reader.ReadString();
                var name = reader.ReadString();
                if (asked != @interface || get(name) is not { } value)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", $"No property {name}.");
                    return;
                }
                using var writer = context.CreateReplyWriter("v");
                writer.WriteVariant(value);
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("GetAll", "s"):
            {
                var asked = request.GetBodyReader().ReadString();
                var all = new Dictionary<string, VariantValue>();
                if (asked == @interface)
                {
                    foreach (var name in names)
                    {
                        if (get(name) is { } value) all[name] = value;
                    }
                }
                using var writer = context.CreateReplyWriter("a{sv}");
                writer.WriteDictionary(all);
                context.Reply(writer.CreateMessage());
                return;
            }
            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    private static void ReplyEmpty(MethodContext context)
    {
        if (context.NoReplyExpected) return;
        using var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    private static void HandleItem(MethodContext context)
    {
        var request = context.Request;
        if (context.IsDBusIntrospectRequest)
        {
            using var writer = context.CreateReplyWriter("s");
            writer.WriteString(ItemXml);
            context.Reply(writer.CreateMessage());
            return;
        }
        if (context.IsPropertiesInterfaceRequest)
        {
            ReplyProperties(context, ItemInterface, ItemProperties, ItemProperty);
            return;
        }
        if (request.InterfaceAsString != ItemInterface)
        {
            context.ReplyUnknownMethodError();
            return;
        }
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("Activate", "ii"):
                ReplyEmpty(context);
                Log.Line("tray Activate (left click)");
                UI.Post(() => SpikeApp.Toggle("tray"));
                return;
            case ("SecondaryActivate", "ii"):
            case ("ContextMenu", "ii"):
            case ("Scroll", "is"):
            case ("ProvideXdgActivationToken", "s"):
                ReplyEmpty(context);
                return;
            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    private static void HandleMenu(MethodContext context)
    {
        var request = context.Request;
        if (context.IsDBusIntrospectRequest)
        {
            using var writer = context.CreateReplyWriter("s");
            writer.WriteString(MenuXml);
            context.Reply(writer.CreateMessage());
            return;
        }
        if (context.IsPropertiesInterfaceRequest)
        {
            ReplyProperties(context, MenuInterface, MenuProperties, MenuProperty);
            return;
        }
        if (request.InterfaceAsString != MenuInterface)
        {
            context.ReplyUnknownMethodError();
            return;
        }
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("GetLayout", "iias"):
            {
                using var writer = context.CreateReplyWriter("u(ia{sv}av)");
                writer.WriteUInt32(_revision);
                writer.WriteStructureStart();
                writer.WriteInt32(0);
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["children-display"] = VariantValue.String("submenu") });
                var children = new List<VariantValue>();
                for (var id = 1; id <= 3; id++)
                {
                    children.Add(Struct.Create(id,
                        new Dict<string, VariantValue>(new Dictionary<string, VariantValue> { ["label"] = VariantValue.String(Labels[id]), ["enabled"] = VariantValue.Bool(true) }),
                        new Tmds.DBus.Protocol.Array<VariantValue>()).AsVariantValue());
                }
                writer.WriteArray(children.ToArray());
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("GetGroupProperties", "aias"):
            {
                using var writer = context.CreateReplyWriter("a(ia{sv})");
                var array = writer.WriteArrayStart(DBusType.Struct);
                for (var id = 1; id <= 3; id++)
                {
                    writer.WriteStructureStart();
                    writer.WriteInt32(id);
                    writer.WriteDictionary(new Dictionary<string, VariantValue> { ["label"] = VariantValue.String(Labels[id]), ["enabled"] = VariantValue.Bool(true) });
                }
                writer.WriteArrayEnd(array);
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("Event", "isvu"):
            {
                var reader = request.GetBodyReader();
                var id = reader.ReadInt32();
                var name = reader.ReadString();
                ReplyEmpty(context);
                if (name == "clicked" && id is >= 1 and <= 3) MenuClicked(id);
                return;
            }
            case ("AboutToShow", "i"):
            {
                using var writer = context.CreateReplyWriter("b");
                writer.WriteBool(false);
                context.Reply(writer.CreateMessage());
                return;
            }
            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    private sealed class ItemObject : IPathMethodHandler
    {
        public string Path => ItemPath;

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                HandleItem(context);
            }
            catch (Exception e)
            {
                Log.Line($"tray item {context.Request.MemberAsString} failed: {e.Message}");
                if (!context.ReplySent) context.ReplyError("org.freedesktop.DBus.Error.Failed", "The call failed.");
            }
            return default;
        }
    }

    private sealed class MenuObject : IPathMethodHandler
    {
        public string Path => MenuPath;

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                HandleMenu(context);
            }
            catch (Exception e)
            {
                Log.Line($"tray menu {context.Request.MemberAsString} failed: {e.Message}");
                if (!context.ReplySent) context.ReplyError("org.freedesktop.DBus.Error.Failed", "The call failed.");
            }
            return default;
        }
    }

    private const string ItemXml = """
        <node>
          <interface name="org.kde.StatusNotifierItem">
            <property name="Category" type="s" access="read"/>
            <property name="Id" type="s" access="read"/>
            <property name="Title" type="s" access="read"/>
            <property name="Status" type="s" access="read"/>
            <property name="WindowId" type="i" access="read"/>
            <property name="IconName" type="s" access="read"/>
            <property name="IconPixmap" type="a(iiay)" access="read"/>
            <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
            <property name="ItemIsMenu" type="b" access="read"/>
            <property name="Menu" type="o" access="read"/>
            <method name="Activate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
            <method name="SecondaryActivate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
            <method name="ContextMenu"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
            <method name="Scroll"><arg name="delta" type="i" direction="in"/><arg name="orientation" type="s" direction="in"/></method>
            <method name="ProvideXdgActivationToken"><arg name="token" type="s" direction="in"/></method>
            <signal name="NewTitle"/>
            <signal name="NewIcon"/>
            <signal name="NewToolTip"/>
            <signal name="NewStatus"><arg name="status" type="s"/></signal>
          </interface>
          <interface name="org.freedesktop.DBus.Properties">
            <method name="Get"><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
            <method name="GetAll"><arg type="s" direction="in"/><arg type="a{sv}" direction="out"/></method>
          </interface>
        </node>
        """;

    private const string MenuXml = """
        <node>
          <interface name="com.canonical.dbusmenu">
            <property name="Version" type="u" access="read"/>
            <property name="TextDirection" type="s" access="read"/>
            <property name="Status" type="s" access="read"/>
            <property name="IconThemePath" type="as" access="read"/>
            <method name="GetLayout"><arg type="i" direction="in"/><arg type="i" direction="in"/><arg type="as" direction="in"/><arg type="u" direction="out"/><arg type="(ia{sv}av)" direction="out"/></method>
            <method name="GetGroupProperties"><arg type="ai" direction="in"/><arg type="as" direction="in"/><arg type="a(ia{sv})" direction="out"/></method>
            <method name="Event"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="in"/><arg type="u" direction="in"/></method>
            <method name="AboutToShow"><arg type="i" direction="in"/><arg type="b" direction="out"/></method>
            <signal name="LayoutUpdated"><arg type="u"/><arg type="i"/></signal>
          </interface>
          <interface name="org.freedesktop.DBus.Properties">
            <method name="Get"><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
            <method name="GetAll"><arg type="s" direction="in"/><arg type="a{sv}" direction="out"/></method>
          </interface>
        </node>
        """;
}
#endif
