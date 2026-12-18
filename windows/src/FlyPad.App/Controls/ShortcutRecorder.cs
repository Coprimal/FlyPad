// The hotkey recorder of the Settings tab. Mac: KeyboardShortcuts.Recorder. As PopGuy's ShortcutRecorder.
using FlyPad.Core.Settings;
using FlyPad.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Windows.System;
using Windows.UI.Core;

namespace FlyPad.Controls;

/// <summary>
/// A badge that shows the hotkey ("Ctrl+Shift+Space"; "Record Shortcut" when there is none) and records a new one: a click,
/// Enter or Space starts it ("Press a shortcut…"), then the next key press ends it: Esc cancels, Backspace clears, a bare
/// modifier waits, a key without Ctrl or Alt held is ignored, and so is a key <see cref="HotkeyService"/> cannot register
/// (only Space, A-Z, 0-9 and F1-F24 record). Losing the focus or leaving the tree cancels. One recorder at a time; while it
/// records the owner keeps the global hotkey off (<see cref="RecordingChanged"/>). UI thread only.
/// </summary>
internal sealed partial class ShortcutRecorder : UserControl
{
    /// <summary>The badge, from markup so its theme brushes follow Light and Dark live.</summary>
    private const string BadgeXaml = """
        <Border
            xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            MinWidth="120"
            MinHeight="28"
            Padding="10,3,10,3"
            Background="{ThemeResource ControlFillColorSecondaryBrush}"
            BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}"
            BorderThickness="1"
            CornerRadius="{ThemeResource ControlCornerRadius}">
            <Grid>
                <TextBlock HorizontalAlignment="Center" VerticalAlignment="Center" />
                <TextBlock
                    HorizontalAlignment="Center"
                    VerticalAlignment="Center"
                    FontStyle="Italic"
                    Foreground="{ThemeResource AccentTextFillColorPrimaryBrush}"
                    Text="Press a shortcut…"
                    Visibility="Collapsed" />
            </Grid>
        </Border>
        """;

    private static ShortcutRecorder? _active;

    private readonly TextBlock _shortcutText;
    private readonly TextBlock _promptText;
    private Hotkey? _hotkey;
    /// <summary>The focus came here since <see cref="Start"/>: losing it now cancels.</summary>
    private bool _focused;

    public ShortcutRecorder()
    {
        var badge = (Border)XamlReader.Load(BadgeXaml);
        var grid = (Grid)badge.Child;
        _shortcutText = (TextBlock)grid.Children[0];
        _promptText = (TextBlock)grid.Children[1];
        Content = badge;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        PointerPressed += (_, _) => Start();
        PreviewKeyDown += OnPreviewKeyDown;
        GotFocus += (_, _) => _focused = IsRecording;
        LostFocus += (_, _) =>
        {
            if (_focused) Cancel();
        };
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Cancel();
        };
        Update();
    }

    /// <summary>Recording started (true) or ended (false), after <see cref="Recorded"/>.</summary>
    public event Action<bool>? RecordingChanged;

    /// <summary>A new hotkey was recorded, or null: it was cleared (Backspace).</summary>
    public event Action<Hotkey?>? Recorded;

    /// <summary>A recorder is recording: its key presses are its own (the panel's shortcuts stand aside).</summary>
    public static bool IsRecordingActive => _active is not null;

    public bool IsRecording { get; private set; }

    /// <summary>The hotkey the badge shows; null shows "Record Shortcut".</summary>
    public Hotkey? Hotkey
    {
        get => _hotkey;
        set
        {
            _hotkey = value;
            Update();
        }
    }

    /// <summary>Cancels the recorder that is recording, if any (the panel hides or loses the focus).</summary>
    public static void CancelActive() => _active?.Cancel();

    /// <summary>Shows the prompt and takes the keyboard focus.</summary>
    public void Start()
    {
        if (IsRecording) return;
        _active = this;
        IsRecording = true;
        _focused = false;
        Update();
        UpdateLayout();
        if (!Focus(FocusState.Programmatic))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsRecording) Focus(FocusState.Programmatic);
            });
        }
        RecordingChanged?.Invoke(true);
    }

    public void Cancel() => End(recorded: false, null);

    private void End(bool recorded, Hotkey? hotkey)
    {
        if (!IsRecording) return;
        IsRecording = false;
        _focused = false;
        if (_active == this) _active = null;
        if (recorded) _hotkey = hotkey;
        Update();
        if (recorded) Recorded?.Invoke(hotkey);
        RecordingChanged?.Invoke(false);
    }

    /// <summary>Every key press while recording is the recorder's: none reaches the page (Tab, Esc, access keys).</summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsRecording)
        {
            if (e.Key is VirtualKey.Enter or VirtualKey.Space)
            {
                e.Handled = true;
                Start();
            }
            return;
        }
        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            Cancel();
            return;
        }
        if (e.Key == VirtualKey.Back)
        {
            End(recorded: true, null);
            return;
        }
        bool ctrl = IsDown(VirtualKey.Control);
        if (KeyName(e.Key) is not { } name || (!ctrl && !IsDown(VirtualKey.Menu))) return;
        End(recorded: true, new Hotkey(ctrl, IsDown(VirtualKey.Shift), IsDown(VirtualKey.Menu),
            IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows), name));
    }

    /// <summary>The key's name as <see cref="HotkeyService.VirtualKey"/> reads it, or null for a key it cannot register.</summary>
    internal static string? KeyName(VirtualKey key)
    {
        int code = (int)key;
        return code switch
        {
            (int)VirtualKey.Space => "Space",
            >= (int)VirtualKey.Number0 and <= (int)VirtualKey.Number9 => ((char)('0' + code - (int)VirtualKey.Number0)).ToString(),
            >= (int)VirtualKey.A and <= (int)VirtualKey.Z => ((char)('A' + code - (int)VirtualKey.A)).ToString(),
            >= (int)VirtualKey.F1 and <= (int)VirtualKey.F24 => $"F{code - (int)VirtualKey.F1 + 1}",
            _ => null,
        };
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void Update()
    {
        _shortcutText.Text = _hotkey is null ? "Record Shortcut" : HotkeyService.Describe(_hotkey);
        _shortcutText.Opacity = _hotkey is null ? 0.6 : 1;
        _shortcutText.Visibility = IsRecording ? Visibility.Collapsed : Visibility.Visible;
        _promptText.Visibility = IsRecording ? Visibility.Visible : Visibility.Collapsed;
    }
}
