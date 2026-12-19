// The network and file side of an update: reads the signed feed, and for an AppImage puts a verified download in place of the
// file the app runs from. Pure decisions (schedule, route) are Core's UpdatePolicy.
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using FlyPad.Linux.Core.Update;

namespace FlyPad.Linux.Platform;

/// <summary>What <see cref="AppImageUpdater.InstallAsync"/> ended with; a download that stopped throws instead.</summary>
internal enum AppImageInstallResult
{
    /// <summary>The new version is the AppImage file now.</summary>
    Installed,

    /// <summary>The AppImage's folder takes no new file, or the file could not be replaced.</summary>
    FolderNotWritable,

    /// <summary>The download is not the file the feed names.</summary>
    Corrupt,
}

/// <summary>
/// Reads the update feed (<see cref="UpdateFeed"/> verifies it) and replaces the AppImage file. Every request sends no header of
/// its own, follows redirects itself (https only) and stops on a timeout. The download goes to a hidden file next to the AppImage
/// that only the user can read; it is renamed over the AppImage only once <see cref="UpdateFeed.CheckDownloadAsync"/> said Ok.
/// Not thread-safe: the service runs one check, then one install, at a time.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed partial class AppImageUpdater(HttpClient http, UpdateFeedSettings feed, Version running, string? appImage)
{
    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A download with no new byte for this long (the response headers included) has stopped.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);

    private const int MaxRedirects = 10;
    private const int BufferSize = 128 * 1024;

    /// <summary>A new AppImage keeps the old one's permissions, never its setuid, setgid or sticky bit.</summary>
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;

    /// <summary>EROFS, an <see cref="IOException"/>'s HResult when the file system is read-only.</summary>
    private const int ReadOnlyFileSystem = 30;

    private volatile string? _failedSha256;
    private volatile string? _installedTarget;

    /// <summary>The version <see cref="InstallAsync"/> put in place of the running one; null when none was.</summary>
    public Version? InstalledVersion { get; private set; }

    public static AppImageUpdater Create(UpdateFeedSettings feed, Version running, string? appImage)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new AppImageUpdater(http, feed, running, appImage);
    }

    /// <summary>Reads the feed and its signature; first deletes what a crash during a download left behind.</summary>
    public async Task<UpdateFeedResult> CheckAsync(CancellationToken cancellationToken)
    {
        DeleteLeftovers();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FeedTimeout);
        try
        {
            var body = await ReadFeedFileAsync(feed.FeedUrl, timeout.Token).ConfigureAwait(false);
            var signature = await ReadFeedFileAsync(feed.SignatureUrl, timeout.Token).ConfigureAwait(false);
            return UpdateFeed.Read(body, signature.Span, running, UpdateFeed.CurrentArchitecture, feed.PublicKey, feed.AssetBase);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The update server did not answer in time.");
        }
    }

    /// <summary>
    /// Downloads <paramref name="offer"/> next to the AppImage and renames it over the AppImage. Whatever happens, the AppImage
    /// stays as it was and the hidden file is deleted. A version already in place, or one that failed its check or could not
    /// replace the file, answers at once.
    /// </summary>
    /// <param name="progress">The percent downloaded, at each change (any thread).</param>
    public async Task<AppImageInstallResult> InstallAsync(UpdateFeedOffer offer, Action<int> progress, CancellationToken cancellationToken)
    {
        if (offer.Version <= InstalledVersion) return AppImageInstallResult.Installed;
        if (_failedSha256 == offer.Sha256) return AppImageInstallResult.Corrupt;
        var target = Target();
        var mode = File.GetUnixFileMode(target); // Throws when the AppImage is gone, before anything is downloaded.
        var partial = Path.Combine(Path.GetDirectoryName(target)!, $".FlyPad-update-{Guid.NewGuid():N}.part");
        FileStream file;
        try
        {
            file = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == ReadOnlyFileSystem)
        {
            Log.Event("update: folder not writable", ("error", e.GetType().Name));
            return AppImageInstallResult.FolderNotWritable;
        }
        try
        {
            await using (file.ConfigureAwait(false))
            {
                var check = await DownloadAsync(offer, file, progress, cancellationToken).ConfigureAwait(false);
                if (check != UpdateDownloadCheck.Ok)
                {
                    Log.Event("update: download refused", ("check", check));
                    _failedSha256 = offer.Sha256;
                    return AppImageInstallResult.Corrupt;
                }
                File.SetUnixFileMode(file.SafeFileHandle, mode & Permissions | UnixFileMode.UserExecute);
                file.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(partial, target, overwrite: true); // rename(2): atomic
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Event("update: could not replace the AppImage", ("error", e.GetType().Name));
                _failedSha256 = offer.Sha256;
                return AppImageInstallResult.FolderNotWritable;
            }
            InstalledVersion = offer.Version;
            _installedTarget = target;
            Log.Event("update: in place", ("version", offer.Version));
            return AppImageInstallResult.Installed;
        }
        finally
        {
            TryDelete(partial); // Already gone once renamed.
        }
    }

    /// <summary>The next <see cref="InstallAsync"/> downloads again what failed (the user asked for it).</summary>
    public void ForgetFailure() => _failedSha256 = null;

    /// <summary>
    /// Starts the AppImage file again once this process is gone (a second FlyPad would only forward to this one) and returns;
    /// the caller quits. The shell polls the pid (at most about 30 s), then execs the file the install replaced.
    /// </summary>
    public void Relaunch()
    {
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("i=0; while kill -0 \"$1\" 2>/dev/null && [ \"$i\" -lt 150 ]; do sleep 0.2; i=$((i+1)); done; exec \"$2\"");
        info.ArgumentList.Add("flypad-relaunch");
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        info.ArgumentList.Add(_installedTarget ?? Target());
        using var process = Process.Start(info);
    }

    /// <summary>Writes the offer's file to <paramref name="file"/>, at most its size, and checks what was written.</summary>
    private async Task<UpdateDownloadCheck> DownloadAsync(UpdateFeedOffer offer, FileStream file, Action<int> progress, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await GetAsync(offer.AssetUrl, stall.Token).ConfigureAwait(false);
            using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            var (written, percent) = (0L, -1);
            int read;
            while ((read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                written += read;
                if (written > offer.Size) return UpdateDownloadCheck.WrongSize;
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                var now = (int)(written * 100 / offer.Size);
                if (now != percent) progress(percent = now);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The server stopped sending.");
        }
        file.Position = 0;
        return await UpdateFeed.CheckDownloadAsync(file, offer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The feed or its signature; one byte more than allowed is enough for <see cref="UpdateFeed.Read"/> to refuse it.</summary>
    private async Task<ReadOnlyMemory<byte>> ReadFeedFileAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await GetAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = new byte[UpdateFeed.MaxFeedBytes + 1];
        var length = await body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        return bytes.AsMemory(0, length);
    }

    /// <summary>A GET that follows redirects itself (GitHub sends a release download to another host), to https only. Any answer
    /// but a success throws, with its status only.</summary>
    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            // A Debug test server may be plain http on this machine; a Release build takes https only.
            if (!AllowedScheme(url)) throw new HttpRequestException("The update server is not https.");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var redirect = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
                if (!redirect || hop == MaxRedirects || response.Headers.Location is not { } location
                    || new Uri(url, location) is not { Scheme: "https" } target)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                url = target;
            }
        }
    }

    private static bool AllowedScheme(Uri url)
    {
        if (url.Scheme == "https") return true;
#if DEBUG
        return url.Scheme == "http" && url.IsLoopback;
#else
        return false;
#endif
    }

    /// <summary>The file to replace: a link to the AppImage stays a link.</summary>
    private string Target() => Path.GetFullPath(File.ResolveLinkTarget(appImage!, returnFinalTarget: true)?.FullName ?? appImage!);

    private void DeleteLeftovers()
    {
        if (appImage is null) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(Target())!))
                if (PartialName().IsMatch(Path.GetFileName(path))) TryDelete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Event("update: could not look for unfinished downloads", ("error", e.GetType().Name));
        }
    }

    [GeneratedRegex(@"\A\.FlyPad-update-[0-9a-f]{32}\.part\z")]
    private static partial Regex PartialName();

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Event("update: could not delete an unfinished download", ("error", e.GetType().Name));
        }
    }
}
