// A real file's bytes as editor text, and back.
using System.Text;

namespace FlyPad.Core;

public static class TextFile
{
    /// <summary>Files larger than this open as <see cref="UnavailableReason.TooLarge"/>.</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The text of UTF-8 bytes, or null when they are not valid UTF-8. A leading BOM is dropped, so the first save after an
    /// edit writes the file without it, as on macOS.
    /// </summary>
    public static string? Decode(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("\uFEFF"u8)) data = data[3..];
        try
        {
            return StrictUtf8.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    public static bool HasCrlf(ReadOnlySpan<byte> data) => data.IndexOf("\r\n"u8) >= 0;

    /// <summary>
    /// UTF-8 bytes (no BOM) with LF line endings, or CRLF when the baseline used them. The page may already return CRLF
    /// (Crepe's <c>preserveSource</c>), so this never makes "\r\r\n" of it.
    /// </summary>
    public static byte[] Encode(string text, bool crlf)
    {
        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(crlf ? lf.Replace("\n", "\r\n", StringComparison.Ordinal) : lf);
    }
}
