// The open tabs and the untitled tabs' text on disk.
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlyPad.Core;

/// <summary>The tabs in order, the active one and the Explorer sidebar's state.</summary>
public sealed record Session
{
    public static readonly Session Empty = new() { Tabs = [] };

    // Declared in the order of the JSON's sorted keys.
    public Guid? ActiveTab { get; init; }

    /// <summary>Null (left out of the JSON) when the sidebar has nothing to keep. Optional, so an older session still loads.</summary>
    public ExplorerSession? Explorer { get; init; }

    public required IReadOnlyList<Document> Tabs { get; init; }

    // A record compares a list by reference.
    public bool Equals(Session? other) =>
        other is not null && ActiveTab == other.ActiveTab && Equals(Explorer, other.Explorer) && Tabs.SequenceEqual(other.Tabs);

    public override int GetHashCode() => HashCode.Combine(ActiveTab, Explorer, Tabs.Count);
}

/// <summary>
/// The Explorer sidebar's state. Every key is optional and left out of the JSON when null, so each is set only when it
/// differs from its default.
/// </summary>
public sealed record ExplorerSession
{
    // Declared in the order of the JSON's sorted keys.

    /// <summary>The expanded folders, relative to <see cref="Folder"/> with "/" separators.</summary>
    public IReadOnlyList<string>? Expanded { get; init; }

    /// <summary>The open folder's path.</summary>
    public string? Folder { get; init; }

    /// <summary>Set only when it differs from "shown iff a folder is open".</summary>
    public bool? Visible { get; init; }

    /// <summary>The sidebar's width in points; null: the default width.</summary>
    public double? Width { get; init; }

    // A record compares a list by reference.
    public bool Equals(ExplorerSession? other) =>
        other is not null && Folder == other.Folder && Visible == other.Visible && Width == other.Width
        && (Expanded is null ? other.Expanded is null : other.Expanded is not null && Expanded.SequenceEqual(other.Expanded));

    public override int GetHashCode() => HashCode.Combine(Folder, Visible, Width, Expanded?.Count);
}

/// <summary>
/// Reads and writes <c>&lt;base&gt;/session.json</c>, <c>&lt;base&gt;/Scratch/&lt;id&gt;.md</c> and
/// <c>&lt;base&gt;/Drafts/&lt;id&gt;.txt</c>. Stateless and synchronous, so it can run on the I/O queue and also on the UI
/// thread at quit. Every write is atomic: a crash leaves the old file or the new one.
/// </summary>
public sealed class SessionStore(string baseDirectory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        AllowTrailingCommas = true,
        WriteIndented = true,
        NewLine = "\n",
        // Paths and titles stay readable; the file is never put in a web page.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new UuidConverter() },
    };

    public string SessionPath => Path.Combine(baseDirectory, "session.json");

    public string ScratchDirectory => Path.Combine(baseDirectory, "Scratch");

    public string DraftsDirectory => Path.Combine(baseDirectory, "Drafts");

    public string DraftPath(Guid id) => Path.Combine(DraftsDirectory, $"{UuidString(id)}.txt");

    public string ScratchPath(Guid id) => Path.Combine(ScratchDirectory, $"{UuidString(id)}.md");

    /// <summary>
    /// The saved session, or an empty one when there is none or it cannot be read or decoded. Never writes or deletes
    /// anything, so a corrupt file costs the tab list but no scratch text.
    /// </summary>
    public Session Load()
    {
        try
        {
            // From a stream: that overload skips a BOM.
            using var stream = File.OpenRead(SessionPath);
            return JsonSerializer.Deserialize<Session>(stream, Json) ?? Session.Empty;
        }
        catch (Exception)
        {
            return Session.Empty;
        }
    }

    public void Save(Session session)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(session, Json);
        // The temp file goes into the parent folder, which does not exist on first launch.
        Directory.CreateDirectory(baseDirectory);
        WriteAtomic(SessionPath, data);
    }

    /// <summary>
    /// An untitled tab gets its file at its first edit, so no file yet means empty text. Throws when the file cannot be
    /// read or is not UTF-8.
    /// </summary>
    public string ReadScratch(Guid id)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(ScratchPath(id));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return "";
        }
        return TextFile.Decode(data) ?? throw new InvalidDataException("the scratch file is not UTF-8");
    }

    public void WriteScratch(string text, Guid id)
    {
        Directory.CreateDirectory(ScratchDirectory);
        WriteAtomic(ScratchPath(id), Encoding.UTF8.GetBytes(text));
    }

    /// <summary>
    /// A real file's unsaved text, kept beside the session so a relaunch brings it back. Null when there is none, or when it
    /// cannot be read or is not UTF-8.
    /// </summary>
    public string? ReadDraft(Guid id)
    {
        try
        {
            return TextFile.Decode(File.ReadAllBytes(DraftPath(id)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void WriteDraft(string text, Guid id)
    {
        Directory.CreateDirectory(DraftsDirectory);
        WriteAtomic(DraftPath(id), Encoding.UTF8.GetBytes(text));
    }

    public void DeleteDraft(Guid id)
    {
        try
        {
            File.Delete(DraftPath(id));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // No Drafts folder yet, or a file that cannot be removed: nothing to do about either, as on macOS.
        }
    }

    /// <summary>The id as the macOS app writes it: uppercase, in the JSON and in file names.</summary>
    internal static string UuidString(Guid id) => id.ToString("D").ToUpperInvariant();

    /// <summary>Writes a temp file next to <paramref name="path"/>, then puts it in its place.</summary>
    internal static void WriteAtomic(string path, byte[] data)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(data);
                // On the disk before the rename, or a power loss could leave the new name with no content.
                stream.Flush(flushToDisk: true);
            }
            // One rename in the same folder. Not File.Replace: on Windows it can fail partway with nothing left at the path.
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The write's own error is the one to report.
            }
            throw;
        }
    }

    private sealed class UuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetGuid();

        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) =>
            writer.WriteStringValue(UuidString(value));
    }
}
