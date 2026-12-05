using System.Security.Cryptography;
using Exvs2.CardServer.Local.Update;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04 0.1.0-pre.1] Release public keys and the update feed come from build input (config/release/).</summary>
public class ReleaseInputsTests
{
    static string NewPub()
    {
        using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(k.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public void Keys_skip_comments_blanks_junk_the_test_key_and_duplicates()
    {
        var a = NewPub(); var b = NewPub();
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var raw = "# comment;;" + a + ";MFkwNOTAKEY;" + UpdateSignature.TestKey + "," + a + "\n" + b + "\r\n" + Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo());
        Assert.Equal(new[] { a, b }, UpdateSignature.ParseKeys(raw));
        Assert.Empty(UpdateSignature.ParseKeys(""));
        Assert.Empty(UpdateSignature.ParseKeys(null));
    }

    [Fact]
    public void A_private_key_is_never_a_release_key()
    {
        using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(UpdateSignature.IsP256PublicKey(Convert.ToBase64String(k.ExportPkcs8PrivateKey())));
    }

    [Fact]
    public void Feed_is_the_first_https_line_only()
    {
        Assert.Equal("https://example.invalid/releases", ReleaseFeed.FeedFromBuild("# note;https://example.invalid/releases;https://other.invalid/"));
        Assert.Equal("", ReleaseFeed.FeedFromBuild("# only a comment;"));
        Assert.Equal("", ReleaseFeed.FeedFromBuild("http://example.invalid/releases"));
        Assert.Equal("", ReleaseFeed.FeedFromBuild(null));
    }

    [Fact]
    public void This_test_build_has_no_release_inputs_so_the_channel_is_off()
    {
        // the repository's config/release files hold only comments until the owner adds the real key and feed
        Assert.Empty(UpdateSignature.ReleaseKeys);
        Assert.Equal("", ReleaseFeed.DefaultFeed);
        Assert.False(ReleaseManifest.ChannelLive);
    }

    [Fact]
    public void Signatures_from_an_openssl_style_pkcs8_key_verify_against_its_public_key()
    {
        using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = k.ExportPkcs8PrivateKeyPem();   // what "openssl genpkey -algorithm EC" writes (BEGIN PRIVATE KEY)
        var pub = Convert.ToBase64String(k.ExportSubjectPublicKeyInfo());
        var sums = System.Text.Encoding.UTF8.GetBytes("abc  exvs2-client-win-x64.zip\n");
        Assert.True(UpdateSignature.Verify(sums, UpdateSignature.Sign(sums, pem), UpdateSignature.ParseKeys(pub)));
    }
}
