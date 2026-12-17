using Microsoft.UI.Xaml;

namespace FlyPad;

public partial class App : Application
{
    // A placeholder until the panel window replaces it (Phase 5).
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
#if DEBUG
        // `FlyPad.exe --spike <seconds>`: the Phase 2 spike harness runs instead of the app and exits at the cap.
        if (FlyPad.Debug.Spike.TryStart(Exit)) return;
#endif
        _window = new Window { Title = "FlyPad" };
        _window.Activate();
    }
}
