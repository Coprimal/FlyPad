using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FlyPad.Linux.Core.Update;
using FlyPad.Linux.Platform;

namespace FlyPad.Linux.Tests.Update;

[UnsupportedOSPlatform("windows")]
public sealed class AppImageUpdaterTests : IDisposable
{
    private static readonly byte[] NewBytes = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();
    private static readonly byte[] OldBytes = [1, 2, 3];

    private readonly string _dir = Directory.CreateTempSubdirectory("flypad-updater-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Handler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    private string MakeAppImage()
    {
        var path = Path.Combine(_dir, "FlyPad.AppImage");
        File.WriteAllBytes(path, OldBytes);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static AppImageUpdater Updater(string appImage) =>
        new(new HttpClient(new Handler(NewBytes)), new UpdateFeedSettings("https://example.test/feed", "key", "https://example.test/"),
            new Version(1, 0, 0), appImage);

    private static UpdateFeedOffer Offer(string sha256) =>
        new(new Version(1, 1, 0), 1, DateTimeOffset.UtcNow, null, new Uri("https://example.test/FlyPad.AppImage"), sha256, NewBytes.Length);

    private bool HasPartial() => Directory.EnumerateFiles(_dir, ".FlyPad-update-*.part").Any();

    [Fact]
    public async Task Verified_download_replaces_the_file_with_the_execute_bit()
    {
        var path = MakeAppImage();
        var hash = Convert.ToHexStringLower(SHA256.HashData(NewBytes));

        var result = await Updater(path).InstallAsync(Offer(hash), _ => { }, CancellationToken.None);

        Assert.Equal(AppImageInstallResult.Installed, result);
        Assert.Equal(NewBytes, File.ReadAllBytes(path));
        Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute));
        Assert.False(HasPartial());
    }

    [Fact]
    public async Task Wrong_hash_keeps_the_file_and_removes_the_partial()
    {
        var path = MakeAppImage();

        var result = await Updater(path).InstallAsync(Offer(new string('0', 64)), _ => { }, CancellationToken.None);

        Assert.Equal(AppImageInstallResult.Corrupt, result);
        Assert.Equal(OldBytes, File.ReadAllBytes(path));
        Assert.False(HasPartial());
    }
}
