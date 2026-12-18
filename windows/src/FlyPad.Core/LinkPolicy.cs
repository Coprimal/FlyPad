// Which links from the editor page may open outside FlyPad.
using System.Buffers;
using System.Text.RegularExpressions;

namespace FlyPad.Core;

/// <summary>
/// A link the editor posts (<c>openLink</c>, the raw href, untrusted) reaches the system only when this allows it: http and
/// https with a host, mailto with an address whose query has only subject, body, cc, bcc and to. Everything else
/// (<c>file:</c>, <c>javascript:</c>, <c>ms-*:</c>, custom schemes, UNC paths, relative links, hrefs with whitespace or
/// control characters) is refused.
/// </summary>
public static partial class LinkPolicy
{
    public abstract record Decision
    {
        private Decision() { }

        public sealed record Open(Uri Url) : Decision;

        /// <summary><c>Scheme</c> is for the log only: the lowercased scheme, or <c>none</c> when the href has no valid one.</summary>
        public sealed record Refuse(string Scheme) : Decision;
    }

    // Every character RFC 3986 allows. So no whitespace, control or other non-ASCII character, and no backslash, which
    // System.Uri would read as a slash.
    private static readonly SearchValues<char> UrlCharacters = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~:/?#[]@!$&'()*+,;=%");

    public static Decision Decide(string href)
    {
        var scheme = SchemeOf(href);
        var refuse = new Decision.Refuse(scheme);
        // On the raw string: System.Uri trims, escapes and repairs instead of failing, and takes paths as file: URLs.
        if (href.AsSpan().ContainsAnyExcept(UrlCharacters)) return refuse;
        var parts = UrlParts().Match(href);
        if (!parts.Success) return refuse;
        switch (scheme)
        {
            case "http" or "https":
                if (parts.Groups["authority"].Length == 0) return refuse;
                break;
            case "mailto":
                // A fragment carries nothing a mail client needs, and one that splits at the first "?" would read fields in it.
                if (href.Contains('#', StringComparison.Ordinal)) return refuse;
                if (!IsMailQuery(parts.Groups["query"].Value, out var hasTo)) return refuse;
                if (!hasTo && SeveralRecipients(href, parts.Groups["path"]) is { } mail) return new Decision.Open(mail);
                if (!IsAddress(parts.Groups["path"].Value)) return refuse;
                break;
            default:
                return refuse;
        }
        if (!Uri.TryCreate(href, UriKind.Absolute, out var url) || url.Scheme != scheme || url.Host.Length == 0) return refuse;
        return new Decision.Open(url);
    }

    /// <summary>
    /// <c>mailto:a@b.c,d@e.f</c> as <c>mailto:?to=a@b.c,d@e.f</c>, the same link by RFC 6068 section 2, because System.Uri
    /// refuses a second "@" in the first form. Null when <paramref name="path"/> is not a list of addresses. Not called when
    /// the query has a <c>to</c> of its own (mail clients disagree on two).
    /// </summary>
    private static Uri? SeveralRecipients(string href, Group path)
    {
        var recipients = path.Value.Split(',');
        if (recipients.Length < 2 || !recipients.All(IsAddress)) return null;
        var rest = href[(path.Index + path.Length)..];
        // Some clients read a "+" in the query as a space.
        var to = path.Value.Replace("+", "%2B", StringComparison.Ordinal);
        var link = $"mailto:?to={to}{(rest.StartsWith('?') ? "&" + rest[1..] : rest)}";
        return Uri.TryCreate(link, UriKind.Absolute, out var url) ? url : null;
    }

    /// <summary>
    /// A mailto query (RFC 6068 fields) keeps only subject, body, cc, bcc and to, each key matched once percent-decoded and
    /// in any case, so an encoded <c>%61ttach</c> is attach. Every cc, bcc and to value is a list of addresses. Empty fields
    /// (<c>?</c>, <c>&amp;&amp;</c>) carry nothing and are skipped. A raw <c>;</c> or a second <c>?</c> is refused (they must be
    /// percent-encoded): a client that splits fields on them would see a smuggled field.
    /// </summary>
    private static bool IsMailQuery(string query, out bool hasTo)
    {
        hasTo = false;
        if (query.AsSpan().IndexOfAny(';', '?') >= 0) return false;
        foreach (var field in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = field.IndexOf('=', StringComparison.Ordinal);
            var key = Uri.UnescapeDataString(equals < 0 ? field : field[..equals]);
            var value = equals < 0 ? "" : field[(equals + 1)..];
            if (MailKey(key, "subject") || MailKey(key, "body")) continue;
            if (!MailKey(key, "cc") && !MailKey(key, "bcc") && !MailKey(key, "to")) return false;
            hasTo |= MailKey(key, "to");
            if (value.Length > 0 && !value.Split(',').All(IsAddress)) return false;
        }
        return true;
    }

    private static bool MailKey(string key, string name) => string.Equals(key, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsAddress(string recipient) =>
        Address().IsMatch(recipient) && Uri.TryCreate("mailto:" + recipient, UriKind.Absolute, out var url) && url.Host.Length > 0;

    /// <summary>The href's scheme, lowercased, or <c>none</c>. Never the rest of the href (it may be user text).</summary>
    private static string SchemeOf(string href)
    {
        var match = SchemePrefix().Match(href);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : "none";
    }

    [GeneratedRegex(@"\A([A-Za-z][A-Za-z0-9+.-]*):")]
    private static partial Regex SchemePrefix();

    // One "@" with text on both sides. Not "&", "=" or ";", which would start another field (bcc, body) in the query, nor "?"
    // or "#", nor any "%": an encoded "&", "=", "@", space or control character could smuggle a field.
    [GeneratedRegex(@"\A[^@/:;&=?#%]+@[^@/:;&=?#%]+\z")]
    private static partial Regex Address();

    // RFC 3986's parts. Brackets only around an IPv6 host, one "#", and "%" only before two hex digits.
    [GeneratedRegex(@"\A(?!.*%(?![0-9A-Fa-f]{2}))[^:/?#]+:(?://(?<authority>[^/?#\[\]]*(?:\[[^/?#\[\]]*\](?::[0-9]*)?)?)(?![^/?#]))?(?<path>[^?#\[\]]*)(?:\?(?<query>[^#\[\]]*))?(?:#[^#\[\]]*)?\z")]
    private static partial Regex UrlParts();
}
