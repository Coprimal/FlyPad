namespace FlyPad.Linux.Core.Update;

/// <summary>
/// The apt source the .deb installs (<c>linux/packaging/deb/flypad.sources</c>, deb822). The update dialog reads it to
/// tell a .deb that updates through apt from one whose source the user turned off or removed.
/// </summary>
public static class AptSource
{
    /// <summary>Where the .deb installs the sources file.</summary>
    public const string SourcesPath = "/etc/apt/sources.list.d/flypad.sources";

    private const string Repository = "apt.coprimal.dev/flypad";

    // The values apt reads as false for a boolean field such as Enabled.
    private static readonly string[] FalseValues = ["no", "false", "off", "0", "disable", "without"];

    /// <summary>
    /// Whether some stanza of <paramref name="text"/> (stanzas are separated by blank lines) is an enabled <c>deb</c>
    /// source of FlyPad's repository. Field names and values are case-insensitive; <c>#</c> comment lines and
    /// continuation lines are skipped. False for null or empty text.
    /// </summary>
    public static bool IsEnabled(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                if (IsEnabledStanza(fields)) return true;
                fields.Clear();
                continue;
            }
            if (line[0] is '#' or ' ' or '\t') continue;
            var colon = line.IndexOf(':');
            if (colon > 0) fields[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return IsEnabledStanza(fields);
    }

    private static bool IsEnabledStanza(Dictionary<string, string> fields) =>
        fields.TryGetValue("Types", out var types)
        && types.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("deb", StringComparer.OrdinalIgnoreCase)
        && fields.TryGetValue("URIs", out var uris)
        && uris.Contains(Repository, StringComparison.OrdinalIgnoreCase)
        && !(fields.TryGetValue("Enabled", out var enabled) && FalseValues.Contains(enabled, StringComparer.OrdinalIgnoreCase));
}
