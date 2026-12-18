// The panel's material: Mica (Windows 11), else Desktop Acrylic (Windows 10 1809 and later), else a solid theme colour.
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FlyPad.Panel;

internal static class PanelBackdrop
{
    /// <summary>Sets the window's backdrop; with none supported, <paramref name="root"/> gets the solid base colour.
    /// Returns the kind used, for the log.</summary>
    public static string Apply(Window window, Grid root)
    {
        if (MicaController.IsSupported())
        {
            window.SystemBackdrop = new MicaBackdrop();
            return "mica";
        }
        if (DesktopAcrylicController.IsSupported())
        {
            window.SystemBackdrop = new DesktopAcrylicBackdrop();
            return "acrylic";
        }
        root.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"];
        return "solid";
    }
}
