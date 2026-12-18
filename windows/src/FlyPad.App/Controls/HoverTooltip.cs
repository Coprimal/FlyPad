// The fast hover tooltip: WinUI's default tooltip delay cannot be made short enough. As PopGuy's HoverTooltip.
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Windows.Foundation;

namespace FlyPad.Controls;

/// <summary>
/// Set <see cref="TextProperty"/> on an element: 120 ms after the pointer enters it, a Popup shows the text below it,
/// right-aligned with it (left-aligned when that would start left of the window). Not hit-testable; any press on the
/// element hides it until the pointer enters again. One tooltip at a time. UI thread only.
/// </summary>
internal static class HoverTooltip
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(120);
    private const double Gap = 4;
    private const double MaxTextWidth = 300;

    /// <summary>The bubble, from markup so its theme brushes follow the theme it gets from its element.</summary>
    private const string BubbleXaml = """
        <Border
            xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            Background="{ThemeResource ToolTipBackground}"
            BorderBrush="{ThemeResource ToolTipBorderBrush}">
            <TextBlock Foreground="{ThemeResource ToolTipForeground}" />
        </Border>
        """;

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(HoverTooltip), new PropertyMetadata(null, OnTextChanged));

    private static readonly PointerEventHandler EnteredHandler = OnPointerEntered;
    private static readonly PointerEventHandler ExitedHandler = OnPointerExited;
    private static readonly PointerEventHandler PressedHandler = OnPointerPressed;
    private static readonly RoutedEventHandler UnloadedHandler = OnUnloaded;

    private static DispatcherQueueTimer? _timer;
    private static Popup? _popup;
    private static TextBlock? _label;
    /// <summary>The element under the pointer: waiting for the delay, or showing its tooltip.</summary>
    private static FrameworkElement? _hovered;
    /// <summary>The element last pressed: no tooltip until the pointer really leaves it.</summary>
    private static FrameworkElement? _pressed;

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    /// <summary>Sets the tooltip of <paramref name="element"/>; null or empty removes it.</summary>
    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    private static void Dismiss()
    {
        _timer?.Stop();
        _hovered = null;
        if (_popup is not null) _popup.IsOpen = false;
    }

    private static void OnTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        bool had = !string.IsNullOrEmpty(e.OldValue as string);
        bool has = !string.IsNullOrEmpty(e.NewValue as string);
        if (has && !had)
        {
            element.PointerEntered += EnteredHandler;
            element.PointerExited += ExitedHandler;
            element.PointerCanceled += ExitedHandler;
            // Buttons handle their presses: listen to handled ones too.
            element.AddHandler(UIElement.PointerPressedEvent, PressedHandler, true);
            element.Unloaded += UnloadedHandler;
        }
        else if (had && !has)
        {
            element.PointerEntered -= EnteredHandler;
            element.PointerExited -= ExitedHandler;
            element.PointerCanceled -= ExitedHandler;
            element.RemoveHandler(UIElement.PointerPressedEvent, PressedHandler);
            element.Unloaded -= UnloadedHandler;
            if (_hovered == element) Dismiss();
        }
        else if (has && _hovered == element && _label is not null)
        {
            _label.Text = (string)e.NewValue;
        }
    }

    private static void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || ReferenceEquals(_pressed, element)) return;
        Dismiss();
        _hovered = element;
        _timer ??= CreateTimer();
        _timer.Start();
    }

    private static void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(_hovered, sender)) Dismiss();
        if (ReferenceEquals(_pressed, sender) && sender is FrameworkElement element)
        {
            // An exit with the pointer still inside (the element was disabled) keeps the suppression.
            Point point = e.GetCurrentPoint(element).Position;
            if (point.X < 0 || point.Y < 0 || point.X >= element.ActualWidth || point.Y >= element.ActualHeight) _pressed = null;
        }
    }

    private static void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Dismiss();
        _pressed = sender as FrameworkElement;
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_hovered, sender)) Dismiss();
        if (ReferenceEquals(_pressed, sender)) _pressed = null;
    }

    private static DispatcherQueueTimer CreateTimer()
    {
        DispatcherQueueTimer timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = Delay;
        timer.IsRepeating = false;
        timer.Tick += OnTick;
        return timer;
    }

    private static void OnTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_hovered is not { XamlRoot: { } root } element || GetText(element) is not { Length: > 0 } text) return;
        if (element.ActualWidth <= 0 || element.Visibility != Visibility.Visible) return;
        Popup popup = PopupFor(root);
        _label!.Text = text;
        var bubble = (FrameworkElement)popup.Child;
        // The popup is not in the window root's tree: it gets the element's theme at each show.
        bubble.RequestedTheme = element.ActualTheme;
        bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Rect bounds = element.TransformToVisual(null).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        double x = bounds.Right - bubble.DesiredSize.Width;
        popup.HorizontalOffset = x < 0 ? bounds.Left : x;
        popup.VerticalOffset = bounds.Bottom + Gap;
        popup.IsOpen = true;
    }

    /// <summary>The tooltip's Popup for the window of <paramref name="root"/>, made the first time (and after a window change).</summary>
    private static Popup PopupFor(XamlRoot root)
    {
        if (_popup is not null && _popup.XamlRoot == root) return _popup;
        if (_popup is not null) _popup.IsOpen = false;
        var bubble = (Border)XamlReader.Load(BubbleXaml);
        bubble.Padding = new Thickness(8, 5, 8, 7);
        bubble.BorderThickness = new Thickness(1);
        bubble.CornerRadius = Resource<CornerRadius>("OverlayCornerRadius");
        bubble.IsHitTestVisible = false;
        _label = (TextBlock)bubble.Child;
        _label.Style = Resource<Style>("CaptionTextBlockStyle");
        _label.TextWrapping = TextWrapping.Wrap;
        _label.MaxWidth = MaxTextWidth;
        _popup = new Popup { XamlRoot = root, Child = bubble, IsLightDismissEnabled = false, ShouldConstrainToRootBounds = false };
        return _popup;
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];
}
