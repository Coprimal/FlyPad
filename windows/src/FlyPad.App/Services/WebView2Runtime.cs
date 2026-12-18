// The WebView2 Runtime check at launch: without it, one window says so and no editor starts.
using FlyPad.Editor;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FlyPad.Services;

internal static class WebView2Runtime
{
    private const string DownloadPage = "https://developer.microsoft.com/microsoft-edge/webview2/";

    /// <summary>The window, rooted while it is open.</summary>
    private static Window? _window;

    /// <summary>A runtime is installed: <c>GetAvailableBrowserVersionString</c> gives a version (it is empty or throws
    /// when there is none).</summary>
    public static bool IsAvailable() => EditorHost.RuntimeVersion() is not null;

    /// <summary>The "FlyPad needs the Microsoft Edge WebView2 Runtime" window, with a link to Microsoft's download page.
    /// Closing it ends the app (it is the only window).</summary>
    public static void ShowMissingWindow()
    {
        AppLog.Info("webview2 runtime missing");
        var link = new HyperlinkButton { Content = "Download the WebView2 Runtime", Padding = new Thickness(0) };
        link.Click += async (_, _) =>
        {
            try
            {
                await Launcher.LaunchUriAsync(new Uri(DownloadPage));
            }
            catch (Exception error)
            {
                AppLog.Info($"download page not opened: {error.GetType().Name}");
            }
        };
        var content = new StackPanel { Spacing = 12, Padding = new Thickness(24), VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new TextBlock
        {
            Text = "FlyPad needs the Microsoft Edge WebView2 Runtime",
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(new TextBlock
        {
            Text = "Install it from Microsoft, then start FlyPad again.",
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(link);
        _window = new Window { Title = "FlyPad", Content = content };
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(520, 240));
        _window.Activate();
    }
}
