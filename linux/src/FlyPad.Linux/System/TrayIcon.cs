// The tray icon: a StatusNotifierItem with a dbusmenu over Tmds.DBus.Protocol (spikes/decisions.md S4). Mac: App/StatusItemController.swift.
using System.Diagnostics;
using FlyPad.Linux.Core.Tray;
using FlyPad.Linux.Interop;
using FlyPad.Linux.Services;
using Tmds.DBus.Protocol;

namespace FlyPad.Linux.Platform;

/// <summary>What the tray menu does (each runs on the GLib main loop).</summary>
internal sealed record TrayActions(Action TogglePanel, Action NewTab, Action OpenSettings, Action CheckForUpdates, Action Quit);

/// <summary>
/// The tray icon and its menu: Show/Hide Panel, New Tab, Settings…, Check for Updates… (Update to FlyPad X… while an update
/// waits, with a badge on the icon) and Quit FlyPad. The D-Bus thread only decodes calls; every effect on the app is posted to
/// the GLib main loop. Without a StatusNotifierWatcher (no tray host: stock GNOME without the AppIndicator extension) it runs
/// without a tray and registers when a watcher appears (NameOwnerChanged). A lost bus connection sets everything up again on a new one.
/// </summary>
internal sealed class TrayIcon
{
    private const string WatcherName = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string ItemInterface = "org.kde.StatusNotifierItem";
    private const string ItemPath = "/StatusNotifierItem";
    private const string MenuInterface = "com.canonical.dbusmenu";
    private const string MenuPath = "/MenuBar";

    private const int ShowHide = 1, NewTab = 2, Settings = 3, Separator = 4, Updates = 5, Quit = 6;
    private static readonly TimeSpan[] FailureDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    private readonly Lock _lock = new();
    private readonly TrayActions _actions;
    private readonly byte[][] _plain;
    private readonly byte[][] _badged;
    private DBusConnection? _connection;
    private string _busName = "";
    private string? _updateVersion;
    private bool _updatesEnabled;
    private uint _revision = 1;
    private int _started;
    // The connection the method handlers were added to (a retry on the same cached connection must not add them again).
    private DBusConnection? _handlersOn;

    /// <param name="logo">The logo at each of <see cref="TrayPixmap.Sizes"/> as straight-alpha RGBA, or null when it could not be read (the icon is then transparent).</param>
    public TrayIcon(TrayActions actions, IReadOnlyList<byte[]>? logo)
    {
        _actions = actions;
        var sizes = TrayPixmap.Sizes;
        _plain = new byte[sizes.Length][];
        _badged = new byte[sizes.Length][];
        for (var i = 0; i < sizes.Length; i++)
        {
            var rgba = logo is not null && i < logo.Count ? logo[i] : new byte[sizes[i] * sizes[i] * 4];
            _plain[i] = TrayPixmap.ToArgb(rgba, sizes[i], badge: false);
            _badged[i] = TrayPixmap.ToArgb(rgba, sizes[i], badge: true);
        }
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = RunAsync();
    }

    /// <summary>An update waits (its version, shown as "Update to FlyPad X…" with a badge on the icon) or none does (null). Any thread.</summary>
    public void SetUpdate(string? version)
    {
        lock (_lock)
        {
            if (_updateVersion == version) return;
            _updateVersion = version;
        }
        Refresh();
    }

    /// <summary>Whether "Check for Updates…" does anything (false while this build has no update key). Any thread.</summary>
    public void SetUpdatesEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_updatesEnabled == enabled) return;
            _updatesEnabled = enabled;
        }
        Refresh();
    }

    // ---- The connection ---------------------------------------------------------------------------------------------

    private async Task RunAsync()
    {
        var failures = 0;
        while (true)
        {
            try
            {
                var connection = await DBus.SessionAsync().ConfigureAwait(false);
                var served = Stopwatch.StartNew();
                try
                {
                    await ServeAsync(connection).ConfigureAwait(false);
                }
                catch
                {
                    // It served for a while before it failed: this is a new failure, not a repeat.
                    if (served.Elapsed > TimeSpan.FromSeconds(60)) failures = 0;
                    throw;
                }
                // The connection was lost after serving: a new one in a moment (the bus may be restarting).
                failures = 0;
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Log.Event("tray failed", ("error", error.GetType().Name), ("dbus", DBus.ErrorName(error)));
                if (failures >= FailureDelays.Length)
                {
                    Log.Event("tray off");
                    return;
                }
                await Task.Delay(FailureDelays[failures++]).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Serves the item on <paramref name="connection"/> until it is lost.</summary>
    private async Task ServeAsync(DBusConnection connection)
    {
        lock (_lock)
        {
            _busName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
            _connection = connection;
        }
        using var lifetime = new CancellationTokenSource();
        var disposed = false;
        try
        {
            if (!ReferenceEquals(_handlersOn, connection))
            {
                connection.AddMethodHandler(new ItemObject(this));
                connection.AddMethodHandler(new MenuObject(this));
                _handlersOn = connection;
            }
            await connection.RequestNameAsync(_busName, RequestNameOptions.None).ConfigureAwait(false);
            var lost = connection.DisconnectedAsync();
            _ = lost.ContinueWith(_ =>
            {
                try
                {
                    if (!Volatile.Read(ref disposed)) lifetime.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Serving already ended.
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            using var watcher = await connection.WatchNameOwnerAsync(WatcherName).ConfigureAwait(false);
            var first = true;
            while (!lifetime.IsCancellationRequested)
            {
                var owner = watcher.GetCurrentOwner();
                if (owner is null)
                {
                    Log.Event("tray: no tray host, waiting for one");
                    owner = await watcher.WaitForOwnerAsync(lifetime.Token).ConfigureAwait(false);
                    Log.Event("tray: a tray host appeared");
                    await Task.Delay(1000, lifetime.Token).ConfigureAwait(false);
                }
                else if (!first)
                {
                    await Task.Delay(1000, lifetime.Token).ConfigureAwait(false);
                }
                first = false;
                await RegisterAsync(connection).ConfigureAwait(false);
                using var changed = CancellationTokenSource.CreateLinkedTokenSource(watcher.GetOwnerChangedCancellationToken(owner), lifetime.Token);
                try
                {
                    await Task.Delay(Timeout.Infinite, changed.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Log.Event("tray: the tray host changed or went away");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The connection was lost.
        }
        finally
        {
            Volatile.Write(ref disposed, true);
            lock (_lock) _connection = null;
        }
    }

    private async Task RegisterAsync(DBusConnection connection)
    {
        try
        {
            await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(WatcherName, WatcherPath, WatcherName, "RegisterStatusNotifierItem", "s", MessageFlags.None);
                writer.WriteString(_busName);
            })).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Log.Event("tray registered");
        }
        catch (Exception error)
        {
            Log.Event("tray register failed", ("error", error.GetType().Name), ("dbus", DBus.ErrorName(error)));
        }
    }

    // ---- State shown ------------------------------------------------------------------------------------------------

    private (string Label, bool Enabled) UpdatesItem()
    {
        lock (_lock) return (_updateVersion is { } version ? $"Update to FlyPad {version}\u2026" : "Check for Updates\u2026", _updatesEnabled);
    }

    private static string? Label(int id) => id switch
    {
        ShowHide => "Show/Hide Panel",
        NewTab => "New Tab",
        Settings => "Settings\u2026",
        Quit => "Quit FlyPad",
        _ => null,
    };

    private Dict<string, VariantValue> ItemProperties(int id)
    {
        var properties = new Dictionary<string, VariantValue>();
        if (id == Separator)
        {
            properties["type"] = VariantValue.String("separator");
        }
        else if (id == Updates)
        {
            var (label, enabled) = UpdatesItem();
            properties["label"] = VariantValue.String(label);
            properties["enabled"] = VariantValue.Bool(enabled);
        }
        else
        {
            properties["label"] = VariantValue.String(Label(id) ?? "");
            properties["enabled"] = VariantValue.Bool(true);
        }
        return new Dict<string, VariantValue>(properties);
    }

    private static readonly int[] ItemIds = [ShowHide, NewTab, Settings, Separator, Updates, Quit];

    /// <summary>The icon, the tooltip and the menu changed: tell the host.</summary>
    private void Refresh()
    {
        uint revision;
        lock (_lock) revision = ++_revision;
        Emit(ItemPath, ItemInterface, "NewIcon", null, null);
        Emit(ItemPath, ItemInterface, "NewToolTip", null, null);
        Emit(MenuPath, MenuInterface, "LayoutUpdated", "ui", (ref MessageWriter writer) =>
        {
            writer.WriteUInt32(revision);
            writer.WriteInt32(0);
        });
    }

    private void Emit(string path, string @interface, string member, string? signature, DBus.MessageBody? body)
    {
        DBusConnection? connection;
        lock (_lock) connection = _connection;
        if (connection is null) return;
        try
        {
            connection.TrySendMessage(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteSignalHeader(null, path, @interface, member, signature);
                body?.Invoke(ref writer);
            }));
        }
        catch (Exception error)
        {
            Log.Event("tray signal failed", ("error", error.GetType().Name));
        }
    }

    private VariantValue Pixmap()
    {
        bool badge;
        lock (_lock) badge = _updateVersion is not null;
        var images = new Tmds.DBus.Protocol.Array<Struct<int, int, Tmds.DBus.Protocol.Array<byte>>>();
        for (var i = 0; i < TrayPixmap.Sizes.Length; i++)
        {
            var size = TrayPixmap.Sizes[i];
            images.Add(Struct.Create(size, size, new Tmds.DBus.Protocol.Array<byte>(badge ? _badged[i] : _plain[i])));
        }
        return images.AsVariantValue();
    }

    private VariantValue? ItemProperty(string name)
    {
        string? version;
        lock (_lock) version = _updateVersion;
        return name switch
        {
            "Category" => VariantValue.String("ApplicationStatus"),
            "Id" => VariantValue.String("flypad"),
            "Title" => VariantValue.String("FlyPad"),
            "Status" => VariantValue.String("Active"),
            "WindowId" => VariantValue.Int32(0),
            "IconName" => VariantValue.String(""),
            "IconPixmap" => Pixmap(),
            "ToolTip" => Struct.Create("", new Tmds.DBus.Protocol.Array<Struct<int, int, Tmds.DBus.Protocol.Array<byte>>>(),
                "FlyPad", version is null ? "" : $"Update to FlyPad {version} available").AsVariantValue(),
            "ItemIsMenu" => VariantValue.Bool(false),
            "Menu" => VariantValue.ObjectPath(new ObjectPath(MenuPath)),
            _ => (VariantValue?)null,
        };
    }

    private static readonly string[] ItemPropertyNames = ["Category", "Id", "Title", "Status", "WindowId", "IconName", "IconPixmap", "ToolTip", "ItemIsMenu", "Menu"];

    private static VariantValue? MenuProperty(string name) => name switch
    {
        "Version" => VariantValue.UInt32(3),
        "TextDirection" => VariantValue.String("ltr"),
        "Status" => VariantValue.String("normal"),
        "IconThemePath" => VariantValue.Array(System.Array.Empty<string>()),
        _ => (VariantValue?)null,
    };

    private static readonly string[] MenuPropertyNames = ["Version", "TextDirection", "Status", "IconThemePath"];

    // ---- Calls from the host ----------------------------------------------------------------------------------------

    private void MenuClicked(int id)
    {
        Log.Event("tray menu", ("item", id));
        switch (id)
        {
            case ShowHide:
                Ui.Post(_actions.TogglePanel);
                break;
            case NewTab:
                Ui.Post(_actions.NewTab);
                break;
            case Settings:
                Ui.Post(_actions.OpenSettings);
                break;
            case Updates:
                if (UpdatesItem().Enabled) Ui.Post(_actions.CheckForUpdates);
                break;
            case Quit:
                Ui.Post(_actions.Quit);
                break;
        }
    }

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
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", "No such property.");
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

    private void HandleItem(MethodContext context)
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
            ReplyProperties(context, ItemInterface, ItemPropertyNames, ItemProperty);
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
                Log.Event("tray activate");
                Ui.Post(_actions.TogglePanel);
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

    private void HandleMenu(MethodContext context)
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
            ReplyProperties(context, MenuInterface, MenuPropertyNames, MenuProperty);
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
                var parent = request.GetBodyReader().ReadInt32();
                uint revision;
                lock (_lock) revision = _revision;
                using var writer = context.CreateReplyWriter("u(ia{sv}av)");
                writer.WriteUInt32(revision);
                writer.WriteStructureStart();
                writer.WriteInt32(parent);
                if (parent == 0)
                {
                    writer.WriteDictionary(new Dictionary<string, VariantValue> { ["children-display"] = VariantValue.String("submenu") });
                    var children = new List<VariantValue>();
                    foreach (var id in ItemIds)
                        children.Add(Struct.Create(id, ItemProperties(id), new Tmds.DBus.Protocol.Array<VariantValue>()).AsVariantValue());
                    writer.WriteArray(children.ToArray());
                }
                else
                {
                    writer.WriteDictionary(ItemIds.Contains(parent) ? ToDictionary(ItemProperties(parent)) : new Dictionary<string, VariantValue>());
                    writer.WriteArray(System.Array.Empty<VariantValue>());
                }
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("GetGroupProperties", "aias"):
            {
                var wanted = request.GetBodyReader().ReadArrayOfInt32();
                var ids = wanted.Length == 0 ? ItemIds : ItemIds.Where(id => wanted.Contains(id)).ToArray();
                using var writer = context.CreateReplyWriter("a(ia{sv})");
                var array = writer.WriteArrayStart(DBusType.Struct);
                foreach (var id in ids)
                {
                    writer.WriteStructureStart();
                    writer.WriteInt32(id);
                    writer.WriteDictionary(ToDictionary(ItemProperties(id)));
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
                if (name == "clicked" && ItemIds.Contains(id)) MenuClicked(id);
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

    private static Dictionary<string, VariantValue> ToDictionary(Dict<string, VariantValue> properties) =>
        properties.ToDictionary(pair => pair.Key, pair => pair.Value);

    /// <summary>A handler that never throws into the connection (a throw would close the shared bus connection).</summary>
    private sealed class ItemObject(TrayIcon tray) : IPathMethodHandler
    {
        public string Path => ItemPath;

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                tray.HandleItem(context);
            }
            catch (Exception error)
            {
                Fail(context, "item", error);
            }
            return default;
        }
    }

    private sealed class MenuObject(TrayIcon tray) : IPathMethodHandler
    {
        public string Path => MenuPath;

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                tray.HandleMenu(context);
            }
            catch (Exception error)
            {
                Fail(context, "menu", error);
            }
            return default;
        }
    }

    private static void Fail(MethodContext context, string object_, Exception error)
    {
        Log.Event("tray call failed", ("object", object_), ("error", error.GetType().Name));
        try
        {
            if (!context.ReplySent) context.ReplyError("org.freedesktop.DBus.Error.Failed", "The call failed.");
        }
        catch (Exception replyError)
        {
            Log.Event("tray error reply failed", ("error", replyError.GetType().Name));
        }
    }

    // ---- The logo -----------------------------------------------------------------------------------------------------

    /// <summary>The logo file as RGBA at each tray size, decoded once on the GLib main loop; null when it cannot be read.</summary>
    public static IReadOnlyList<byte[]>? LoadLogo(string path)
    {
        try
        {
            var result = new List<byte[]>();
            foreach (var size in TrayPixmap.Sizes)
            {
                var pixbuf = GdkPixbuf.Pixbuf.NewFromFileAtScale(path, size, size, true) ?? throw new InvalidDataException("The logo is not an image.");
                if (!pixbuf.GetHasAlpha()) pixbuf = pixbuf.AddAlpha(false, 0, 0, 0) ?? pixbuf;
                if (pixbuf.GetWidth() != size || pixbuf.GetHeight() != size || pixbuf.GetNChannels() != 4)
                    throw new InvalidDataException("The logo is not square.");
                var stride = pixbuf.GetRowstride();
                var pixels = pixbuf.ReadPixels();
                var rgba = new byte[size * size * 4];
                for (var y = 0; y < size; y++) System.Runtime.InteropServices.Marshal.Copy(pixels + y * stride, rgba, y * size * 4, size * 4);
                GC.KeepAlive(pixbuf);
                result.Add(rgba);
            }
            return result;
        }
        catch (Exception error)
        {
            Log.Event("tray logo not read", ("error", error.GetType().Name));
            return null;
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
