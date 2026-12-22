// Which tab shortcut a key press is (no GTK): the same rules as the Windows shim (bridge-shim.js) and macOS. Letters match by
// the character typed (keyval), so AZERTY, QWERTZ and Dvorak follow their own layout; the physical key stands in only when the
// layout types no Latin letter (Cyrillic, Greek...). Digits and Tab match by the physical key (AZERTY types its digits with
// Shift). Ctrl+Alt (AltGr on some setups) and the Super key never match.
namespace FlyPad.Linux.Core.Panel;

public static class ShortcutKeys
{
    // X11 hardware keycodes (evdev + 8), the same on every layout.
    private const uint TabKeycode = 23;
    private const uint FirstDigitKeycode = 10; // the "1" key; "9" is 18
    private const uint KeyvalTab = 0xff09;
    private const uint KeyvalIsoLeftTab = 0xfe20;
    private const string TopRow = "qwertyuiop"; // keycodes 24..33
    private const string HomeRow = "asdfghjkl"; // 38..46
    private const string BottomRow = "zxcvbnm"; // 52..58

    /// <summary>
    /// The shortcut name (<c>t</c>, <c>w</c>, <c>s</c>, <c>z</c>, <c>e</c>, <c>f</c>, <c>o</c>, <c>tab</c>, <c>1</c>..<c>9</c>) the key is, or null. The names
    /// are the ones <c>DocumentsController.HandleShortcut</c> takes.
    /// </summary>
    public static string? Match(uint keyval, uint keycode, bool ctrl, bool shift, bool alt, bool super)
    {
        if (super) return null;
        if (keycode == TabKeycode || keyval is KeyvalTab or KeyvalIsoLeftTab) return ctrl && !alt ? "tab" : null;
        if (keycode is >= FirstDigitKeycode and < FirstDigitKeycode + 9)
            return ctrl && !shift && !alt ? ((char)('1' + (keycode - FirstDigitKeycode))).ToString() : null;
        return Letter(keyval, keycode) switch
        {
            't' => ctrl && !alt ? "t" : null,
            'w' => ctrl && !shift && !alt ? "w" : null,
            's' => ctrl && !shift && !alt ? "s" : null,
            'z' => alt && !ctrl && !shift ? "z" : null,
            // Ctrl+Shift+E (the sidebar) and Ctrl+Shift+O (Open Folder...); Ctrl+B, Ctrl+E and Ctrl+O stay with the page.
            'e' => ctrl && shift && !alt ? "e" : null,
            'o' => ctrl && shift && !alt ? "o" : null,
            // Ctrl+Shift+F (the sidebar's Search); Ctrl+F stays the page's find.
            'f' => ctrl && shift && !alt ? "f" : null,
            _ => null,
        };
    }

    /// <summary>The lowercase letter a key means: the one typed, else (no Latin letter) the one on the same physical key of a US layout.</summary>
    public static char? Letter(uint keyval, uint keycode)
    {
        if (keyval is >= 'a' and <= 'z') return (char)keyval;
        if (keyval is >= 'A' and <= 'Z') return char.ToLowerInvariant((char)keyval);
        if (IsOtherLatin(keyval)) return null;
        return Physical(keycode);
    }

    /// <summary>A Latin letter outside a-z (BEPO's e-acute on the physical W key): that letter, never the physical key's.</summary>
    private static bool IsOtherLatin(uint keyval)
    {
        // GDK keyvals: Latin-1 and Latin Extended map to their Unicode value, other characters to 0x01000000 + Unicode.
        var code = keyval >= 0x01000000 ? keyval - 0x01000000 : keyval;
        return code is (>= 0xc0 and <= 0x24f and not (0xd7 or 0xf7)) or (>= 0x1e00 and <= 0x1eff);
    }

    private static char? Physical(uint keycode) => keycode switch
    {
        >= 24 and <= 33 => TopRow[(int)keycode - 24],
        >= 38 and <= 46 => HomeRow[(int)keycode - 38],
        >= 52 and <= 58 => BottomRow[(int)keycode - 52],
        _ => null,
    };
}
