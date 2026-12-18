// Launch at login: the Run value, the registry is the only truth. Mac: SMAppService.mainApp.
using Microsoft.Win32;

namespace FlyPad.Services;

/// <summary>
/// The value <see cref="ValueName"/> under <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>, the quoted path of
/// the Velopack stub when installed (an update replaces <c>current\</c>; the stub starts whichever version is current),
/// else the exe. A value that points at another copy of FlyPad reads as off; turning it on replaces it. Every call may
/// throw <see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>, <see cref="System.Security.SecurityException"/>
/// or <see cref="InvalidOperationException"/> (the process path is unknown).
/// </summary>
internal static class LaunchAtLogin
{
    public const string ValueName = "FlyPad";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string command
            && string.Equals(command.Trim().Trim('"'), CurrentTarget(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Writes the Run value (on) or deletes it (off; nothing when there is none).</summary>
    public static void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            key.SetValue(ValueName, $"\"{CurrentTarget()}\"", RegistryValueKind.String);
        }
        else
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>The stub <c>&lt;LocalAppData&gt;\FlyPad\FlyPad.exe</c> when the process runs from its <c>current\</c> folder, else the process path.</summary>
    internal static string TargetPath(string processPath, string localAppData)
    {
        string install = Path.Combine(localAppData, "FlyPad");
        string current = Path.Combine(install, "current") + Path.DirectorySeparatorChar;
        return processPath.StartsWith(current, StringComparison.OrdinalIgnoreCase) ? Path.Combine(install, "FlyPad.exe") : processPath;
    }

    private static string CurrentTarget()
    {
        string processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The process path is unknown.");
        return TargetPath(Path.GetFullPath(processPath), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    }
}
