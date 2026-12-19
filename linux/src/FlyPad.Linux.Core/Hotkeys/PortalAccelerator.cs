// The panel's global hotkey as the GlobalShortcuts portal's trigger, and back. Mac: App/Hotkeys.swift; Windows: HotkeyService.
using System.Globalization;
using FlyPad.Core.Settings;

namespace FlyPad.Linux.Core.Hotkeys;

/// <summary>
/// A <see cref="Hotkey"/> (modifiers and a key name: <c>Space</c>, a letter, a digit, <c>F1</c>..<c>F24</c>) as the portal's
/// <c>preferred_trigger</c> and back. The trigger follows the XDG shortcuts spec: the modifiers <c>CTRL</c>, <c>ALT</c>,
/// <c>SHIFT</c>, <c>LOGO</c> in that order, then an xkb keysym name, joined by <c>+</c> (<c>CTRL+SHIFT+space</c>). Only keys
/// whose keysym does not depend on the keyboard layout are mapped; any other key name is unsupported (null), never bound to
/// a key the user did not choose.
/// <para>
/// The shortcut id carries the trigger (<c>toggle-CTRL-SHIFT-space</c>): GNOME keeps the trigger it stored for a known id and
/// ignores a new <c>preferred_trigger</c>, so a changed hotkey must be a new id.
/// </para>
/// </summary>
public static class PortalAccelerator
{
    private const string IdPrefix = "toggle-";

    private static readonly string[] ModifierNames = ["CTRL", "ALT", "SHIFT", "LOGO"];

    /// <summary>The trigger of <paramref name="hotkey"/>; null when its key has no layout-independent keysym.</summary>
    public static string? ToTrigger(Hotkey hotkey)
    {
        if (KeysymOf(hotkey.Key) is not { } keysym) return null;
        var text = "";
        if (hotkey.Ctrl) text += "CTRL+";
        if (hotkey.Alt) text += "ALT+";
        if (hotkey.Shift) text += "SHIFT+";
        if (hotkey.Win) text += "LOGO+";
        return text + keysym;
    }

    /// <summary>Reads a trigger <see cref="ToTrigger"/> wrote. False for anything else: another modifier, a modifier twice, a keysym outside the mapped set.</summary>
    public static bool TryParse(string? trigger, out Hotkey hotkey)
    {
        hotkey = Hotkey.Default;
        if (string.IsNullOrEmpty(trigger)) return false;
        var parts = trigger.Split('+');
        bool ctrl = false, alt = false, shift = false, win = false;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            ref var flag = ref ctrl;
            switch (Array.IndexOf(ModifierNames, parts[i]))
            {
                case 0: flag = ref ctrl; break;
                case 1: flag = ref alt; break;
                case 2: flag = ref shift; break;
                case 3: flag = ref win; break;
                default: return false;
            }
            if (flag) return false;
            flag = true;
        }
        if (KeyOf(parts[^1]) is not { } key) return false;
        hotkey = new Hotkey(ctrl, shift, alt, win, key);
        return true;
    }

    /// <summary>The portal shortcut id of <paramref name="hotkey"/>; null when it is unsupported.</summary>
    public static string? ShortcutId(Hotkey hotkey) => ToTrigger(hotkey) is { } trigger ? IdPrefix + trigger.Replace('+', '-') : null;

    /// <summary>The hotkey a shortcut id names; false for an id this app did not make.</summary>
    public static bool TryParseShortcutId(string? id, out Hotkey hotkey)
    {
        hotkey = Hotkey.Default;
        return id is not null && id.StartsWith(IdPrefix, StringComparison.Ordinal)
            && TryParse(id[IdPrefix.Length..].Replace('-', '+'), out hotkey);
    }

    /// <summary>"Ctrl+Shift+Space": the keys as Settings shows them before the portal reports its own text.</summary>
    public static string Describe(Hotkey hotkey) =>
        string.Concat(hotkey.Ctrl ? "Ctrl+" : "", hotkey.Alt ? "Alt+" : "", hotkey.Shift ? "Shift+" : "", hotkey.Win ? "Super+" : "",
            hotkey.Key.Length == 1 ? hotkey.Key.ToUpperInvariant() : hotkey.Key);

    /// <summary>
    /// GNOME's own text for a trigger (<c>Press &lt;Shift&gt;&lt;Control&gt;space</c>) as "Ctrl+Shift+Space"; any other text (another
    /// desktop's, or one not made of <c>&lt;Modifier&gt;</c> tokens and a key) comes back unchanged.
    /// </summary>
    public static string PrettyTrigger(string text)
    {
        var rest = text.Trim();
        if (rest.StartsWith("Press ", StringComparison.Ordinal)) rest = rest["Press ".Length..].TrimStart();
        bool ctrl = false, alt = false, shift = false, super = false;
        while (rest.StartsWith('<'))
        {
            var end = rest.IndexOf('>');
            if (end < 0) return text;
            switch (rest[1..end])
            {
                case "Control" or "Primary": ctrl = true; break;
                case "Alt" or "Mod1": alt = true; break;
                case "Shift": shift = true; break;
                case "Super" or "Mod4" or "Meta": super = true; break;
                default: return text;
            }
            rest = rest[(end + 1)..];
        }
        if (rest.Length == 0 || rest.Contains('<') || rest.Contains('>') || rest.Contains(' ') || !(ctrl || alt || shift || super)) return text;
        var key = char.ToUpperInvariant(rest[0]) + rest[1..];
        return string.Concat(ctrl ? "Ctrl+" : "", alt ? "Alt+" : "", shift ? "Shift+" : "", super ? "Super+" : "", key);
    }

    private static string? KeysymOf(string key)
    {
        if (string.Equals(key, "Space", StringComparison.OrdinalIgnoreCase)) return "space";
        if (key.Length == 1 && char.IsAsciiLetter(key[0])) return char.ToLowerInvariant(key[0]).ToString();
        if (key.Length == 1 && char.IsAsciiDigit(key[0])) return key;
        return FunctionKey(key) is { } n ? $"F{n}" : null;
    }

    private static string? KeyOf(string keysym)
    {
        if (keysym == "space") return "Space";
        if (keysym.Length == 1 && (char.IsAsciiLetterLower(keysym[0]) || char.IsAsciiDigit(keysym[0])))
            return keysym.ToUpperInvariant();
        return keysym.Length > 0 && keysym[0] == 'F' && FunctionKey(keysym) is { } n ? $"F{n}" : null;
    }

    /// <summary>1..24 for <c>F1</c>..<c>F24</c> (an <c>F</c> or <c>f</c>, then digits without a sign or a leading zero).</summary>
    private static int? FunctionKey(string key)
    {
        if (key.Length is not (2 or 3) || key[0] is not ('F' or 'f') || key[1] == '0') return null;
        return int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 24 ? n : null;
    }
}
