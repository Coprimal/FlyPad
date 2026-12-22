// What FlyPad asks of Windows: the Recycle Bin, Explorer, the browser and mail client, the clipboard and the beep.
using System.Diagnostics;
using FlyPad.Core;
using Microsoft.VisualBasic.FileIO;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FlyPad.Services;

internal static class ShellActions
{
    /// <summary>Moves a file or a folder to the Recycle Bin (TabStore's trash for closed untitled tabs, the Explorer's
    /// delete). Throws on failure.</summary>
    public static void MoveToRecycleBin(string path)
    {
        if (Directory.Exists(path))
            FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        else
            FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
    }

    /// <summary>
    /// Explorer with the file selected, started off the UI thread. Explorer reads its own command line (not the C
    /// runtime's rules), so the path goes in one always-quoted argument, <c>/select,"&lt;path&gt;"</c>, as Histq's
    /// ExplorerReveal does: unquoted, a comma in a name would end the path. No shell; NTFS forbids <c>"</c> in names, so a
    /// path holding one is refused, never escaped.
    /// </summary>
    public static async void ShowInExplorer(string path)
    {
        try
        {
            await Task.Run(() =>
            {
                if (path.Contains('"', StringComparison.Ordinal)) return;
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                using Process? process = Process.Start(new ProcessStartInfo(explorer)
                {
                    UseShellExecute = false,
                    Arguments = "/select,\"" + path + "\"",
                });
            });
            AppLog.Info("show in explorer");
        }
        catch (Exception error)
        {
            AppLog.Info($"show in explorer failed: {error.GetType().Name}");
        }
    }

    /// <summary>
    /// A link the editor page posted (untrusted): opened only when <see cref="LinkPolicy"/> allows it, by the parsed URL's
    /// <see cref="Uri.AbsoluteUri"/> through the system's launcher, never by the raw string.
    /// </summary>
    public static async void OpenLink(string href)
    {
        switch (LinkPolicy.Decide(href))
        {
            case LinkPolicy.Decision.Open(var url):
                AppLog.Info($"link opened scheme={url.Scheme}");
                try
                {
                    await Launcher.LaunchUriAsync(new Uri(url.AbsoluteUri));
                }
                catch (Exception error)
                {
                    AppLog.Info($"link not opened: {error.GetType().Name}");
                }
                break;
            case LinkPolicy.Decision.Refuse(var scheme):
                AppLog.Info($"link refused scheme={scheme}");
                break;
        }
    }

    /// <summary>Puts plain text on the clipboard (the page's <c>copy</c> is untrusted: text only, no other format).</summary>
    public static void CopyText(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (Exception error)
        {
            // Another app holds the clipboard.
            AppLog.Info($"copy failed: {error.GetType().Name}");
        }
    }

    public static void Beep() => PInvoke.MessageBeep(MESSAGEBOX_STYLE.MB_OK);
}
