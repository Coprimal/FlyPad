// The global hotkey that shows or hides the panel. Mac: App/Hotkeys.swift.
using System.Runtime.InteropServices;
using FlyPad.Core.Settings;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FlyPad.Services;

/// <summary>What <see cref="HotkeyService.Register"/> did.</summary>
internal enum HotkeyResult
{
    /// <summary>A press raises <see cref="HotkeyService.Pressed"/>.</summary>
    Registered,

    /// <summary>Another app already has these keys (ERROR_HOTKEY_ALREADY_REGISTERED): "shortcut in use".</summary>
    InUse,

    /// <summary>A key name FlyPad cannot map, or keys Windows refused for another reason.</summary>
    Invalid,

    /// <summary>No hotkey (the user cleared it).</summary>
    None,
}

/// <summary>
/// One global hotkey, registered with RegisterHotKey (MOD_NOREPEAT) on a message-only window on the UI thread; the
/// default is Ctrl+Shift+Space (<see cref="Hotkey.Default"/>). UI thread only; <see cref="Pressed"/> runs inside the
/// window procedure.
/// </summary>
internal sealed class HotkeyService : IDisposable
{
    private const int HotkeyId = 1;

    /// <summary>ERROR_HOTKEY_ALREADY_REGISTERED.</summary>
    private const int AlreadyRegistered = 1409;

    private readonly NativeWindow _window;
    private bool _registered;

    /// <exception cref="System.ComponentModel.Win32Exception">Windows refused the window.</exception>
    public HotkeyService()
    {
        _window = new NativeWindow("FlyPadHotkey", 0, 0, HWND.HWND_MESSAGE, OnMessage);
    }

    /// <summary>The hotkey was pressed (key down).</summary>
    public event Action? Pressed;

    /// <summary>Replaces the registered hotkey with <paramref name="hotkey"/> (null: none) and logs the result.</summary>
    public HotkeyResult Register(Hotkey? hotkey)
    {
        Unregister();
        if (hotkey is null)
        {
            AppLog.Info("hotkey none");
            return HotkeyResult.None;
        }
        string shortcut = Describe(hotkey);
        if (VirtualKey(hotkey.Key) is not { } key)
        {
            AppLog.Info($"hotkey failed shortcut={shortcut} reason=key");
            return HotkeyResult.Invalid;
        }
        HOT_KEY_MODIFIERS modifiers = HOT_KEY_MODIFIERS.MOD_NOREPEAT;
        if (hotkey.Ctrl) modifiers |= HOT_KEY_MODIFIERS.MOD_CONTROL;
        if (hotkey.Shift) modifiers |= HOT_KEY_MODIFIERS.MOD_SHIFT;
        if (hotkey.Alt) modifiers |= HOT_KEY_MODIFIERS.MOD_ALT;
        if (hotkey.Win) modifiers |= HOT_KEY_MODIFIERS.MOD_WIN;
        if (!PInvoke.RegisterHotKey(_window.Handle, HotkeyId, modifiers, key))
        {
            int error = Marshal.GetLastPInvokeError();
            HotkeyResult result = error == AlreadyRegistered ? HotkeyResult.InUse : HotkeyResult.Invalid;
            AppLog.Info($"hotkey failed shortcut={shortcut} reason={(result == HotkeyResult.InUse ? "in use" : error.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
            return result;
        }
        _registered = true;
        AppLog.Info($"hotkey registered {shortcut}");
        return HotkeyResult.Registered;
    }

    /// <summary>Unregisters the hotkey (the Settings recorder needs its keys); <see cref="Register"/> brings it back.</summary>
    public void Suspend() => Unregister();

    public void Dispose()
    {
        Unregister();
        _window.Dispose();
    }

    /// <summary>"Ctrl+Shift+Space": the keys as the log and Settings show them. The key name may come from a hand-edited
    /// settings.json: only ASCII letters and digits, at most 12, are kept.</summary>
    public static string Describe(Hotkey hotkey) =>
        string.Concat(hotkey.Ctrl ? "Ctrl+" : "", hotkey.Shift ? "Shift+" : "", hotkey.Alt ? "Alt+" : "", hotkey.Win ? "Win+" : "", SafeKey(hotkey.Key));

    private static string SafeKey(string key)
    {
        string kept = new(key.Where(char.IsAsciiLetterOrDigit).Take(12).ToArray());
        return kept.Length == 0 ? "?" : kept;
    }

    /// <summary>The virtual-key code of a key name: <c>Space</c>, a letter A-Z, a digit 0-9 or F1-F24; null otherwise.</summary>
    internal static uint? VirtualKey(string key)
    {
        if (string.Equals(key, "Space", StringComparison.OrdinalIgnoreCase)) return (uint)VIRTUAL_KEY.VK_SPACE;
        if (key.Length == 1 && char.ToUpperInvariant(key[0]) is var c && (c is >= 'A' and <= 'Z' || c is >= '0' and <= '9')) return c;
        if (key.Length is 2 or 3 && key[0] is 'F' or 'f' && int.TryParse(key.AsSpan(1), out int n) && n is >= 1 and <= 24)
            return (uint)VIRTUAL_KEY.VK_F1 + (uint)(n - 1);
        return null;
    }

    private void Unregister()
    {
        if (!_registered) return;
        PInvoke.UnregisterHotKey(_window.Handle, HotkeyId);
        _registered = false;
    }

    private LRESULT? OnMessage(uint message, WPARAM wParam, LPARAM lParam)
    {
        if (message != PInvoke.WM_HOTKEY || (int)wParam.Value != HotkeyId) return null;
        Pressed?.Invoke();
        return (LRESULT)0;
    }
}
