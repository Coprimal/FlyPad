// One tab's document.
using System.Text.Json;
using System.Text.Json.Serialization;
using FlyPad.Core.Bridge;

namespace FlyPad.Core;

public enum DocumentKind
{
    /// <summary>An untitled tab whose text lives in <c>&lt;base&gt;/Scratch/&lt;id&gt;.md</c>.</summary>
    Scratch,

    /// <summary>A real file at <see cref="Document.Path"/>.</summary>
    File,

    /// <summary>The Settings tab.</summary>
    Settings,
}

public enum UnavailableReason
{
    NotUtf8,
    TooLarge,
    Unreadable,

    /// <summary>Not there when opened or restored. A loaded file that disappears later is <see cref="DocumentState.Missing"/> instead.</summary>
    Missing,
}

public abstract record DocumentState
{
    private DocumentState() { }

    public sealed record Ok : DocumentState;

    public sealed record Missing : DocumentState;

    public sealed record Unavailable(UnavailableReason Reason) : DocumentState;
}

/// <summary>
/// The session keeps only what rebuilds the tab: <see cref="Title"/> is set again at launch and <see cref="State"/> comes
/// from re-reading the file, so both are left out of the JSON and load as their defaults.
/// </summary>
[JsonConverter(typeof(DocumentJsonConverter))]
public sealed record Document
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required DocumentKind Kind { get; init; }

    /// <summary>The file's path, only for the <see cref="DocumentKind.File"/> kind.</summary>
    public string? Path { get; init; }

    /// <summary>The Markdown editor's view. Meaningless (null) for code files and the Settings tab.</summary>
    public EditorMode? Mode { get; init; }

    public string Title { get; init; } = "";

    public DocumentState State { get; init; } = new DocumentState.Ok();

    /// <summary>Pinned tabs sit first in the tab bar and cannot be closed from the UI.</summary>
    public bool Pinned { get; init; }

    /// <summary>An untitled tab's title set with Rename; null: "Untitled N".</summary>
    public string? CustomTitle { get; init; }

    /// <summary>
    /// A preview tab (italic title): the next preview opened replaces it, until an edit, a double click, a pin, Save As or a
    /// rename makes it permanent.
    /// </summary>
    public bool Preview { get; init; }
}

/// <summary>
/// The JSON of the macOS app: exact lowercase enum names (JsonStringEnumConverter also takes other cases and lists) and
/// an uppercase id. <c>pinned</c> and <c>preview</c> are written only when true, the other optional keys only when set;
/// keys are sorted.
/// </summary>
internal sealed class DocumentJsonConverter : JsonConverter<Document>
{
    // A null in the tab list reaches Read, which refuses it.
    public override bool HandleNull => true;

    public override Document Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("a tab is not an object");
        Guid? id = null;
        DocumentKind? kind = null;
        string? path = null;
        EditorMode? mode = null;
        var pinned = false;
        string? customTitle = null;
        var preview = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var key = reader.GetString();
            reader.Read();
            switch (key)
            {
                case "id":
                    id = reader.GetGuid();
                    break;
                case "kind":
                    kind = ValueOf<DocumentKind>(reader.GetString());
                    break;
                case "path":
                    path = reader.GetString();
                    break;
                case "mode":
                    mode = reader.TokenType == JsonTokenType.Null ? null : ValueOf<EditorMode>(reader.GetString());
                    break;
                case "pinned":
                    pinned = reader.TokenType != JsonTokenType.Null && reader.GetBoolean();
                    break;
                case "customTitle":
                    customTitle = reader.GetString();
                    break;
                case "preview":
                    preview = reader.TokenType != JsonTokenType.Null && reader.GetBoolean();
                    break;
                default:
                    // Not Skip: it throws when the file is larger than the serializer's first buffer. The serializer has read
                    // the whole tab before it calls Read, so this always skips the value.
                    reader.TrySkip();
                    break;
            }
        }
        return new Document
        {
            Id = id ?? throw new JsonException("a tab has no id"),
            Kind = kind ?? throw new JsonException("a tab has no kind"),
            Path = path,
            Mode = mode,
            Pinned = pinned,
            CustomTitle = customTitle,
            Preview = preview,
        };
    }

    public override void Write(Utf8JsonWriter writer, Document value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.CustomTitle is { } customTitle) writer.WriteString("customTitle", customTitle);
        writer.WriteString("id", SessionStore.UuidString(value.Id));
        writer.WriteString("kind", NameOf(value.Kind));
        if (value.Mode is { } mode) writer.WriteString("mode", NameOf(mode));
        if (value.Path is { } path) writer.WriteString("path", path);
        if (value.Pinned) writer.WriteBoolean("pinned", true);
        if (value.Preview) writer.WriteBoolean("preview", true);
        writer.WriteEndObject();
    }

    private static string NameOf<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static T ValueOf<T>(string? name) where T : struct, Enum
    {
        foreach (var value in Enum.GetValues<T>())
            if (NameOf(value) == name) return value;
        throw new JsonException($"unknown {typeof(T).Name}");
    }
}
