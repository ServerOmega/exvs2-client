using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Update;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] "No releases yet" and the single signed release manifest (Client, relay, hub, matchmaker). Synthetic data, throwaway keys.</summary>
public class ReleaseManifestTests
{
    private const string Url = FakeRelease.Base + "manifest.json";

    [Fact]
    public void Pick_PrereleaseHonorsOptionalChannelAndNewerStable()
    {
        ManifestAsset A() => new("linux-x64", "exvs2-client-linux-x64.tar.gz", "https://x/a", new string('a', 64), 1);
        ManifestRelease R(string v, bool pre, string? ch = null) =>
            new("client", AppVersion.Parse(v), pre, "", null, new[] { A() }, null, null, ch);
        var cur = AppVersion.Parse("0.1.0-pre.1");
        var preOnly = new[] { R("0.1.0-pre.1", true), R("0.1.0-pre.2", true) };
        Assert.Equal("0.1.0-pre.2", ReleaseManifest.Pick(preOnly, "client", UpdateChannel.Prerelease, cur, "linux-x64")!.Version.ToString());
        var withStable = new[] { R("0.1.0-pre.1", true), R("0.1.0-pre.2", true), R("0.1.0", false) };
        Assert.Equal("0.1.0", ReleaseManifest.Pick(withStable, "client", UpdateChannel.Prerelease, cur, "linux-x64")!.Version.ToString());
        Assert.Null(ReleaseManifest.Pick(new[] { R("0.2.0-beta.1", true, "beta") }, "client", UpdateChannel.Prerelease, cur, "linux-x64"));
        Assert.Equal("0.2.0-beta.1", ReleaseManifest.Pick(new[] { R("0.2.0-beta.1", true, "beta") }, "client", UpdateChannel.Beta, cur, "linux-x64")!.Version.ToString());
        Assert.Equal("0.1.0-pre.2", ReleaseManifest.Pick(new[] { R("0.1.0-pre.2", true, "prerelease") }, "client", UpdateChannel.Prerelease, cur, "linux-x64")!.Version.ToString());
    }

    private sealed class Dir : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "exvs2-manifest-" + Guid.NewGuid().ToString("N"));
        public string App => Path.Combine(Root, "app");
        public string Data => Path.Combine(App, "data");
        public Dir() { Directory.CreateDirectory(Data); File.WriteAllText(Path.Combine(App, "exvs2-client"), "client v0.1.0"); File.WriteAllText(Path.Combine(App, "cardserver.json"), "{\"keep\":1}"); }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private static (byte[] Manifest, byte[] Archive) Publish(FakeFeed feed, string version, string component = "client", string? signWith = null, bool tamper = false)
    {
        var archive = FakeRelease.TarGz("linux-x64", FakeRelease.Program("v" + version));
        var aurl = FakeRelease.Base + "dl/" + version + ".tar.gz";
        feed.Files[aurl] = archive;
        var doc = new
        {
            schema = 1, published = "2026-12-01T00:00:00Z",
            components = new Dictionary<string, object[]>
            {
                [component] = new object[] { new { version, prerelease = false, notes = "Signed notes.", minPeer = "0.1.0",
                    assets = new[] { new { rid = "linux-x64", name = "exvs2-client-linux-x64.tar.gz", url = aurl, sha256 = Convert.ToHexString(SHA256.HashData(tamper ? new byte[] { 1 } : archive)).ToLowerInvariant(), size = archive.Length } } } },
            },
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc);
        feed.Files[Url] = bytes;
        feed.Files[Url + ".sig"] = Encoding.UTF8.GetBytes(UpdateSignature.Sign(bytes, signWith ?? FakeRelease.Key.Private));
        return (bytes, archive);
    }

    private static Updater Make(Dir d, FakeFeed f) => new(d.App, d.Data, new Guard(), null, AppVersion.Parse("0.1.0"), "linux-x64", f, new[] { FakeRelease.Key.Public });

    [Fact]
    public async Task Built_in_feed_says_no_releases_yet_without_contacting_anything()
    {
        using var d = new Dir();
        var f = new FakeFeed();
        var st = await Make(d, f).CheckAsync(new UpdateSettings());   // default feed, default mode
        Assert.Equal(UpdateState.NoReleases, st.State);
        Assert.Equal("No releases yet.", st.Message);
        Assert.Equal(0, f.Requests);
        Assert.False(ReleaseManifest.ChannelLive);
    }

    [Fact]
    public async Task Empty_feed_or_missing_feed_is_no_releases_not_up_to_date()
    {
        using var d = new Dir();
        var f = new FakeFeed();
        FakeRelease.Publish(f);   // []
        Assert.Equal(UpdateState.NoReleases, (await Make(d, f).CheckAsync(new UpdateSettings { FeedUrl = FakeRelease.FeedUrl })).State);
        Assert.Equal(UpdateState.NoReleases, (await Make(d, f).CheckAsync(new UpdateSettings { FeedUrl = FakeRelease.Base + "nothing-here" })).State);
        Assert.Equal(UpdateState.NoReleases, (await Make(d, f).CheckAsync(new UpdateSettings { FeedUrl = Url })).State);
        var js = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("app.js")!);
        Assert.Contains("u.message", js);   // the Updates page shows the updater's own words
    }

    [Fact]
    public async Task Signed_manifest_offers_downloads_verifies_and_installs_the_client()
    {
        using var d = new Dir();
        var f = new FakeFeed();
        Publish(f, "0.2.0");
        var u = Make(d, f);
        var s = new UpdateSettings { FeedUrl = Url };
        var st = await u.CheckAsync(s);
        Assert.Equal(UpdateState.Available, st.State);
        Assert.Equal("0.2.0", st.Available);
        Assert.Equal("Signed notes.", st.Notes);
        Assert.Equal(UpdateState.Ready, (await u.DownloadAsync()).State);
        Assert.Null(u.InstallAndApply());
        Assert.Equal("client v0.2.0", File.ReadAllText(Path.Combine(d.App, "exvs2-client")));
        Assert.Equal("{\"keep\":1}", File.ReadAllText(Path.Combine(d.App, "cardserver.json")));
    }

    [Fact]
    public async Task Wrong_key_tampered_archive_or_missing_signature_are_refused()
    {
        using var d = new Dir();
        var f = new FakeFeed();
        Publish(f, "0.2.0", signWith: UpdateSignature.NewKeyPair().PrivatePem);
        var st = await Make(d, f).CheckAsync(new UpdateSettings { FeedUrl = Url });
        Assert.Equal(UpdateState.Failed, st.State); Assert.Contains("signature", st.Message);

        Publish(f, "0.2.0", tamper: true);
        var u = Make(d, f);
        Assert.Equal(UpdateState.Available, (await u.CheckAsync(new UpdateSettings { FeedUrl = Url })).State);
        var dl = await u.DownloadAsync();
        Assert.Equal(UpdateState.Failed, dl.State); Assert.Contains("checksum", dl.Message);
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(d.App, "exvs2-client")));

        f.Files.Remove(Url + ".sig");
        Assert.Equal(UpdateState.Failed, (await Make(d, f).CheckAsync(new UpdateSettings { FeedUrl = Url })).State);
        // a signature over different bytes doesn't count either
        var (bytes, _) = Publish(f, "0.2.0");
        f.Files[Url] = bytes.Concat(new byte[] { (byte)' ' }).ToArray();
        Assert.Equal(UpdateState.Failed, (await Make(d, f).CheckAsync(new UpdateSettings { FeedUrl = Url })).State);
    }

    [Fact]
    public async Task Relay_hub_and_matchmaker_check_the_same_manifest()
    {
        var f = new FakeFeed();
        Publish(f, "1.4.0", component: "relay");
        var c = new ManifestChecker(new HttpClient(f), new[] { FakeRelease.Key.Public });
        var relay = await c.CheckAsync(Url, "relay", UpdateChannel.Stable, AppVersion.Parse("1.3.0"), "linux-x64");
        Assert.Equal("available", relay.State); Assert.Equal("1.4.0", relay.Release!.Version.ToString());
        Assert.Equal("up_to_date", (await c.CheckAsync(Url, "relay", UpdateChannel.Stable, AppVersion.Parse("1.4.0"), "linux-x64")).State);
        Assert.Equal("no_releases", (await c.CheckAsync(Url, "matchmaker", UpdateChannel.Stable, AppVersion.Parse("1.0.0"), "linux-x64")).State);
        Assert.Equal("no_releases", (await c.CheckAsync(ReleaseFeed.DefaultFeed, "hub", UpdateChannel.Stable, AppVersion.Parse("1.0.0"), "linux-x64")).State);
        Assert.Equal("failed", (await new ManifestChecker(new HttpClient(f), new[] { UpdateSignature.NewKeyPair().PublicSpki }).CheckAsync(Url, "relay", UpdateChannel.Stable, AppVersion.Parse("1.3.0"), "linux-x64")).State);
        Assert.True(ReleaseManifest.Compatible(relay.Release, AppVersion.Parse("0.1.0")));
        Assert.False(ReleaseManifest.Compatible(relay.Release, AppVersion.Parse("0.0.9")));
    }

    [Fact]
    public void No_private_key_material_in_the_repo()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories).Where(p => !p.Contains("/bin/") && !p.Contains("/obj/")))
            Assert.DoesNotContain("PRIVATE KEY-----", File.ReadAllText(file));
    }
}
