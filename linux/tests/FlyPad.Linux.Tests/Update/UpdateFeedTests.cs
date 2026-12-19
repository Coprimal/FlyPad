using System.Text;
using FlyPad.Linux.Core.Update;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace FlyPad.Linux.Tests.Update;

public sealed class UpdateFeedTests
{
    private const string Base = UpdateFeed.ProductionAssetBase;

    private static readonly string Hash = new('a', 64);

    // A fresh keypair per run: no secret is committed.
    private static (string PublicKey, Func<byte[], byte[]> Sign) NewKey()
    {
        var generator = new Ed25519PrivateKeyParameters(new SecureRandom());
        var publicKey = Convert.ToBase64String(generator.GeneratePublicKey().GetEncoded());
        byte[] Sign(byte[] data)
        {
            var signer = new Ed25519Signer();
            signer.Init(forSigning: true, generator);
            signer.BlockUpdate(data, 0, data.Length);
            return Encoding.ASCII.GetBytes(Convert.ToBase64String(signer.GenerateSignature()) + "\n");
        }
        return (publicKey, Sign);
    }

    private static byte[] Feed(string url) => Encoding.UTF8.GetBytes("""
        {"version":"1.9.0","build":26,"pub_date":"2026-12-15T10:00:00Z",
         "notes_url":"https://github.com/Coprimal/FlyPad/releases/tag/v1.9.0",
         "assets":{"x86_64":{"url":"@URL@","sha256":"@HASH@","size":1234},
                   "aarch64":{"url":"@URL@","sha256":"@HASH@","size":1234}}}
        """.Replace("@URL@", url).Replace("@HASH@", Hash));

    private static UpdateFeedResult Read(byte[] feed, byte[] sig, string key) =>
        UpdateFeed.Read(feed, sig, new Version(1, 8, 0), "x86_64", key, Base);

    [Fact]
    public void ASignedFeedVerifiesAndOffersTheNewerVersion()
    {
        var (key, sign) = NewKey();
        var feed = Feed(Base + "v1.9.0/FlyPad-1.9.0-x86_64.AppImage");
        var offer = Assert.IsType<UpdateFeedOffer>(Read(feed, sign(feed), key));
        Assert.Equal(new Version(1, 9, 0), offer.Version);
        Assert.Equal(1234, offer.Size);
    }

    [Fact]
    public void OneTamperedByteIsRefused()
    {
        var (key, sign) = NewKey();
        var feed = Feed(Base + "v1.9.0/FlyPad-1.9.0-x86_64.AppImage");
        var sig = sign(feed);
        feed[feed.Length / 2] ^= 1;
        var rejected = Assert.IsType<UpdateFeedRejected>(Read(feed, sig, key));
        Assert.Equal(UpdateFeedError.BadSignature, rejected.Error);
    }

    [Fact]
    public void TheWrongKeyIsRefused()
    {
        var (_, sign) = NewKey();
        var (otherKey, _) = NewKey();
        var feed = Feed(Base + "v1.9.0/FlyPad-1.9.0-x86_64.AppImage");
        var rejected = Assert.IsType<UpdateFeedRejected>(Read(feed, sign(feed), otherKey));
        Assert.Equal(UpdateFeedError.BadSignature, rejected.Error);
    }

    [Theory]
    [InlineData("https://evil.example/FlyPad.AppImage")]
    [InlineData("https://github.com/Coprimal/Other/releases/download/v1/x.AppImage")]
    [InlineData("https://github.com/Coprimal/FlyPad/releases/download/../x.AppImage")]
    public void AnAssetUrlOutsideTheReleasePrefixIsRefused(string url)
    {
        var (key, sign) = NewKey();
        var feed = Feed(url);
        var rejected = Assert.IsType<UpdateFeedRejected>(Read(feed, sign(feed), key));
        Assert.Equal(UpdateFeedError.ForeignAssetUrl, rejected.Error);
    }

    [Fact]
    public void AnEmptyProductionKeyMeansTheUpdaterIsOff()
    {
        Assert.False(new UpdateFeedSettings("u", "", Base).Enabled);
    }
}
