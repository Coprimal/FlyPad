// About FlyPad, opened from the tray and from the button's right-click menu. Mac: App/AboutPanel.swift.
using FlyPad.Core.Settings;
using FlyPad.Float;
using FlyPad.Panel;
using FlyPad.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;

namespace FlyPad;

/// <summary>
/// One instance: the logo, the name, the version, "© 2026 Coprimal" and links to the author, GitHub and the license.
/// Always on top, so the panel never covers it; a FlyPad window, so opening it or clicking in it never closes the panel
/// as an outside click. Esc closes it. UI thread only.
/// </summary>
public sealed partial class AboutWindow : Window
{
    internal const string RepositoryUrl = "https://github.com/Coprimal/FlyPad";
    internal const string AuthorUrl = "https://coprimal.dev";

    /// <summary>The window's size in DIPs.</summary>
    private const double WindowWidth = 320;
    private const double WindowHeight = 300;

    private static AboutWindow? _current;

    private AboutWindow(AppearanceMode appearance)
    {
        InitializeComponent();
        Title = "About FlyPad";
        ApplyAppearance(appearance);
        PanelBackdrop.Apply(this, Root);
        string logo = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
        if (File.Exists(logo)) Logo.Source = new BitmapImage(new Uri(logo)) { DecodePixelWidth = 128 };
        Version? version = typeof(AboutWindow).Assembly.GetName().Version;
        VersionText.Text = version is null ? "" : $"Version {version.ToString(3)}";
        CopyrightText.Text = "\u00A9 2026 Coprimal";
        Links.Children.Add(Link("Author", "Coprimal", AuthorUrl));
        Links.Children.Add(Link("GitHub", "Coprimal/FlyPad", RepositoryUrl));
        Links.Children.Add(Link("License", "MIT", RepositoryUrl + "/blob/main/LICENSE"));
        Root.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape) return;
            e.Handled = true;
            Close();
        };
        SetUpChrome();
    }

    /// <summary>The theme of the open window, if any (the theme changed).</summary>
    internal static void Retheme(AppearanceMode appearance) => _current?.ApplyAppearance(appearance);

    private void ApplyAppearance(AppearanceMode appearance)
    {
        Root.RequestedTheme = appearance switch
        {
            AppearanceMode.Dark => ElementTheme.Dark,
            AppearanceMode.Light => ElementTheme.Light,
            _ => ElementTheme.Default,
        };
        AppWindow.TitleBar.PreferredTheme = appearance switch
        {
            AppearanceMode.Dark => TitleBarTheme.Dark,
            AppearanceMode.Light => TitleBarTheme.Light,
            _ => TitleBarTheme.UseDefaultAppMode,
        };
    }

    /// <summary>Shows the window, or brings the open one to the front.</summary>
    internal static void ShowOrActivate(AppearanceMode appearance)
    {
        if (_current is null)
        {
            var window = new AboutWindow(appearance);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_current, window)) _current = null;
            };
            _current = window;
        }
        _current.Activate();
        AppLog.Info("about shown");
    }

    /// <summary>Fixed size, centred on the work area under the cursor, above other windows (the panel too).</summary>
    private void SetUpChrome()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "FlyPad.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        DisplayInfo display = Displays.UnderCursor() ?? Displays.Primary();
        int width = display.Pixels(WindowWidth);
        int height = display.Pixels(WindowHeight);
        var work = display.WorkPixels;
        AppWindow.MoveAndResize(new RectInt32(
            work.left + Math.Max((work.right - work.left - width) / 2, 0),
            work.top + Math.Max((work.bottom - work.top - height) / 2, 0),
            width, height));
    }

    /// <summary>"Label: value", the value a link that opens in the browser.</summary>
    private StackPanel Link(string label, string text, string url)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        row.Children.Add(new TextBlock
        {
            Text = $"{label}: ",
            VerticalAlignment = VerticalAlignment.Center,
            // The window's theme, not the app's: Application resources would give the light brush on a dark window.
            Foreground = VersionText.Foreground,
        });
        var link = new HyperlinkButton { Content = text, Padding = new Thickness(2, 0, 2, 0), MinHeight = 0 };
        link.Click += async (_, _) =>
        {
            try
            {
                await Launcher.LaunchUriAsync(new Uri(url));
                AppLog.Info("about link opened");
            }
            catch (Exception error)
            {
                AppLog.Info($"about link not opened: {error.GetType().Name}");
            }
        };
        row.Children.Add(link);
        return row;
    }
}
