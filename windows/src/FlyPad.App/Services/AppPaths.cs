// Where FlyPad keeps its files: %APPDATA%\FlyPad (settings.json, session.json, Scratch, Drafts) and its Logs folder.
namespace FlyPad.Services;

internal static class AppPaths
{
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlyPad");

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string LogsDirectory => Path.Combine(DataDirectory, "Logs");
}
