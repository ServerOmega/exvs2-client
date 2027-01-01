using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.Update;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>Serves fixed bytes per URL, like GitHub's release API and asset downloads.</summary>
internal sealed class FakeFeed : HttpMessageHandler
{
    public readonly Dictionary<string, byte[]> Files = new();
    public int Requests;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Interlocked.Increment(ref Requests);
        return Task.FromResult(Files.TryGetValue(req.RequestUri!.ToString(), out var b)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(b) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

internal sealed class Guard : IUpdateGuard { public string? Why; public string? Busy() => Why; }

/// <summary>A signed fake release: archive for one RID + SHA256SUMS + SHA256SUMS.sig, plus the feed JSON.</summary>
internal sealed class FakeRelease
{
    public const string Base = "http://127.0.0.1:9/";
    public const string FeedUrl = Base + "releases";
    public static readonly (string Private, string Public) Key = UpdateSignature.NewKeyPair();

    public static byte[] TarGz(string rid, Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz))
            foreach (var (name, text) in files)
            {
                var e = new PaxTarEntry(TarEntryType.RegularFile, name.Contains('/') ? name : $"exvs2-client-{rid}/{name}") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };
                tar.WriteEntry(e);
            }
        return ms.ToArray();
    }

    public static byte[] Zip(string rid, Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
                using (var w = new StreamWriter(z.CreateEntry(name.Contains('/') ? name : $"exvs2-client-{rid}/{name}").Open())) w.Write(text);
        return ms.ToArray();
    }

    public static string Sums(params (string Name, byte[] Data)[] files) =>
        string.Concat(files.Select(f => Convert.ToHexString(SHA256.HashData(f.Data)).ToLowerInvariant() + "  " + f.Name + "\n"));

    /// <summary>Adds release <paramref name="tag"/> to the feed; returns the release JSON node (object).</summary>
    public static object Add(FakeFeed feed, string tag, bool pre, string rid, byte[]? archive = null, string? sums = null, string? sig = null, string notes = "notes")
    {
        var name = ReleaseFeed.ArchiveName(rid);
        archive ??= rid.StartsWith("win") ? Zip(rid, Program(tag)) : TarGz(rid, Program(tag));
        sums ??= Sums((name, archive));
        sig ??= UpdateSignature.Sign(Encoding.UTF8.GetBytes(sums), Key.Private);
        feed.Files[Base + tag + "/" + name] = archive;
        feed.Files[Base + tag + "/SHA256SUMS"] = Encoding.UTF8.GetBytes(sums);
        feed.Files[Base + tag + "/SHA256SUMS.sig"] = Encoding.UTF8.GetBytes(sig);
        return new
        {
            tag_name = tag, prerelease = pre, draft = false, body = notes, html_url = "https://example.invalid/" + tag, published_at = "2026-11-18T00:00:00Z",
            assets = new[] { name, "SHA256SUMS", "SHA256SUMS.sig" }.Select(n => new { name = n, browser_download_url = Base + tag + "/" + n, size = 1 }).ToArray(),
        };
    }

    public static Dictionary<string, string> Program(string tag) => new()
    {
        ["exvs2-client"] = "client " + tag, ["exvs2-client.exe"] = "client.exe " + tag, ["exvs2-card-server"] = "server " + tag,
        ["exvs2-card-server.runtimeconfig.json"] = "{}", ["README-CLIENT.md"] = "readme " + tag,
        ["VERSION.txt"] = tag.TrimStart('v', 'V'),
    };

    public static void Publish(FakeFeed feed, params object[] releases) => feed.Files[FeedUrl] = JsonSerializer.SerializeToUtf8Bytes(releases);
}

public class UpdateTests
{
    private static ReleaseInfo Rel(string v, bool pre, string rid = "linux-x64", bool sig = true) => new(
        AppVersion.Parse(v), "v" + v, pre, "", null,
        new[] { new ReleaseAsset(ReleaseFeed.ArchiveName(rid), "https://x/a", 1), new ReleaseAsset("SHA256SUMS", "https://x/s", 1) }
            .Concat(sig ? new[] { new ReleaseAsset("SHA256SUMS.sig", "https://x/g", 1) } : Array.Empty<ReleaseAsset>()).ToList(), null);

    [Theory]
    [InlineData("0.1.0", "0.1.1", -1)]
    [InlineData("v1.2.3", "1.2.3", 0)]
    [InlineData("1.0.0-beta.2", "1.0.0", -1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.10", -1)]
    [InlineData("1.0.0-beta", "1.0.0-alpha", 1)]
    [InlineData("1.0.0+build5", "1.0.0", 0)]
    [InlineData("2.0.0", "1.99.99", 1)]
    [InlineData("0.0.1-proto", "0.0.1", -1)]
    [InlineData("0.1.0-pre.1", "0.1.0-pre.2", -1)]
    [InlineData("0.1.0-pre.2", "0.1.0", -1)]
    public void VersionCompare(string a, string b, int sign) => Assert.Equal(sign, Math.Sign(AppVersion.Parse(a).CompareTo(AppVersion.Parse(b))));

    [Fact]
    public void BadVersionsDontParse()
    {
        Assert.Equal(AppVersion.Parse("1.2.0"), AppVersion.Parse("v1.2"));
        foreach (var s in new[] { "", "a.b.c", "1.2.3.4", "1.2.-3", "1.2.3-beta$", "nightly" }) Assert.False(AppVersion.TryParse(s, out _), s);
    }

    [Fact]
    public void ChannelPick_StableIgnoresBeta_BetaTakesNewestOfBoth()
    {
        var list = new[] { Rel("0.2.0", false), Rel("0.3.0-beta.1", true), Rel("0.1.0", false) };
        var cur = AppVersion.Parse("0.1.0");
        Assert.Equal("0.2.0", ReleaseFeed.Pick(list, UpdateChannel.Stable, cur, "linux-x64")!.Version.ToString());
        Assert.Equal("0.3.0-beta.1", ReleaseFeed.Pick(list, UpdateChannel.Beta, cur, "linux-x64")!.Version.ToString());
        // A Beta user gets a Stable that is newer than the latest beta.
        var list2 = new[] { Rel("0.3.0-beta.1", true), Rel("0.3.0", false) };
        Assert.Equal("0.3.0", ReleaseFeed.Pick(list2, UpdateChannel.Beta, cur, "linux-x64")!.Version.ToString());
        // Nothing newer, wrong RID, or unsigned releases are skipped.
        Assert.Null(ReleaseFeed.Pick(list, UpdateChannel.Stable, AppVersion.Parse("0.2.0"), "linux-x64"));
        Assert.Null(ReleaseFeed.Pick(list, UpdateChannel.Stable, cur, "linux-arm64"));
        Assert.Null(ReleaseFeed.Pick(new[] { Rel("9.0.0", false, sig: false) }, UpdateChannel.Stable, cur, "linux-x64"));
    }

    [Fact]
    public void ChannelPick_PrereleaseTakesNewerPreThenLaterStable()
    {
        var cur = AppVersion.Parse("0.1.0-pre.1");
        var preOnly = new[] { Rel("0.1.0-pre.1", true), Rel("0.1.0-pre.2", true) };
        Assert.Equal("0.1.0-pre.2", ReleaseFeed.Pick(preOnly, UpdateChannel.Prerelease, cur, "linux-x64")!.Version.ToString());
        var withStable = new[] { Rel("0.1.0-pre.1", true), Rel("0.1.0-pre.2", true), Rel("0.1.0", false) };
        Assert.Equal("0.1.0", ReleaseFeed.Pick(withStable, UpdateChannel.Prerelease, cur, "linux-x64")!.Version.ToString());
        Assert.Equal("0.1.0", ReleaseFeed.Pick(withStable, UpdateChannel.Stable, cur, "linux-x64")!.Version.ToString());
        Assert.Null(ReleaseFeed.Pick(preOnly, UpdateChannel.Stable, cur, "linux-x64"));
    }

    [Fact]
    public void Load_MovesSavedStableOrBetaToPrerelease()
    {
        var data = Path.Combine(Path.GetTempPath(), "exvs2-ch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        try
        {
            File.WriteAllText(Path.Combine(data, "client.json"), """{"update":{"channel":"stable","mode":"ask"}}""");
            var s = ClientSettings.Load(data);
            Assert.Equal(UpdateChannel.Prerelease, s.Update.Channel);
            Assert.Equal(UpdateMode.Ask, s.Update.Mode);
            using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "client.json")));
            Assert.Equal("prerelease", saved.RootElement.GetProperty("update").GetProperty("channel").GetString());
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }

    [Fact]
    public void UpdatesPage_ListsOnlyPreReleaseChannel()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("updates.html")!);
        Assert.Contains("value=\"prerelease\"", html);
        Assert.Contains("Pre-release", html);
        Assert.DoesNotContain("value=\"stable\"", html);
        Assert.DoesNotContain("value=\"beta\"", html);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("(pre-release)", js);
        Assert.DoesNotContain("(beta)", js);
    }

    [Fact]
    public void FeedParse_SkipsDraftsAndBadTags()
    {
        var json = """[{"tag_name":"v0.2.0","draft":true,"assets":[]},{"tag_name":"nightly","assets":[]},{"tag_name":"v0.1.5","prerelease":true,"body":"x","assets":[{"name":"a","browser_download_url":"https://x/a","size":3}]}]""";
        var r = ReleaseFeed.Parse(json);
        Assert.Single(r); Assert.True(r[0].Prerelease); Assert.Equal("0.1.5", r[0].Version.ToString());
    }

    [Fact]
    public void FeedMustBeHttps_ExceptLoopback()
    {
        Assert.True(Updater.FeedAllowed("https://updates.example.test/releases"));
        Assert.True(Updater.FeedAllowed("http://127.0.0.1:8000/releases.json"));
        Assert.True(Updater.FeedAllowed("http://localhost:8000/r"));
        Assert.False(Updater.FeedAllowed("http://example.com/releases"));
        Assert.False(Updater.FeedAllowed("ftp://example.com/r"));
        Assert.False(Updater.FeedAllowed("not a url"));
    }

    [Fact]
    public void Signature_RoundTrip_AndRejectsTamperOrOtherKey()
    {
        var sums = Encoding.UTF8.GetBytes(new string('a', 64) + "  exvs2-client-linux-x64.tar.gz\n");
        var sig = UpdateSignature.Sign(sums, FakeRelease.Key.Private);
        Assert.True(UpdateSignature.Verify(sums, sig, new[] { FakeRelease.Key.Public }));
        var tampered = (byte[])sums.Clone(); tampered[0] = (byte)'b';
        Assert.False(UpdateSignature.Verify(tampered, sig, new[] { FakeRelease.Key.Public }));
        var other = UpdateSignature.NewKeyPair();
        Assert.False(UpdateSignature.Verify(sums, sig, new[] { other.PublicSpki }));
        Assert.False(UpdateSignature.Verify(sums, "garbage", new[] { FakeRelease.Key.Public }));
        Assert.False(UpdateSignature.Verify(sums, sig, Array.Empty<string>()));
    }

    [Fact]
    public void BuiltInKey_IsARealP256Key_NotAPlaceholder()
    {
        Assert.NotEmpty(UpdateSignature.TrustedKeys);   // tests build Debug: the test key is in
        foreach (var k in UpdateSignature.TrustedKeys.Append(UpdateSignature.TestKey))
        {
            Assert.False(k.StartsWith("__"));
            using var e = ECDsa.Create(); e.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k), out _);
            Assert.Equal(256, e.KeySize);
        }
    }

    [Fact]
    public void ParseSums_RefusesPathsInNames()
    {
        var h = new string('0', 64);
        var m = UpdateSignature.ParseSums(Encoding.UTF8.GetBytes($"{h}  ok.tar.gz\n{h}  ../evil\n{h} *bin.zip\n{h}  a/b\nzz  short\n"));
        Assert.True(m.ContainsKey("ok.tar.gz")); Assert.True(m.ContainsKey("bin.zip"));
        Assert.False(m.ContainsKey("../evil")); Assert.False(m.ContainsKey("a/b")); Assert.Equal(2, m.Count);
    }

    [Fact]
    public void Extract_TakesOnlyProgramFiles_FromTheTopFolder()
    {
        var dir = Tmp();
        try
        {
            var files = FakeRelease.Program("v1");
            files["cardserver.json"] = "must not be shipped"; files["data/cards.db"] = "no"; files["exvs2-client-linux-x64/../../escape"] = "no";
            files["exvs2-client-linux-x64/sub/exvs2-client"] = "nested, no"; files["other"] = "no";
            files["exvs2-client-linux-x64/patches"] = "no"; files["patches/secret.exvs2patch.json"] = "no"; files["data/patches/secret.exvs2patch.json"] = "no";
            Updater.Extract("exvs2-client-linux-x64.tar.gz", FakeRelease.TarGz("linux-x64", files), Path.Combine(dir, "t"));
            Updater.Extract("exvs2-client-win-x64.zip", FakeRelease.Zip("win-x64", files), Path.Combine(dir, "z"));
            foreach (var sub in new[] { "t", "z" })
            {
                var got = Directory.GetFiles(Path.Combine(dir, sub)).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { "README-CLIENT.md", "VERSION.txt", "exvs2-card-server", "exvs2-card-server.runtimeconfig.json", "exvs2-client", "exvs2-client.exe" }, got);
                Assert.Equal("client v1", File.ReadAllText(Path.Combine(dir, sub, "exvs2-client")));
            }
            Assert.False(File.Exists(Path.Combine(dir, "escape")));
            if (!OperatingSystem.IsWindows()) Assert.True((File.GetUnixFileMode(Path.Combine(dir, "t", "exvs2-client")) & UnixFileMode.UserExecute) != 0);
            Assert.Throws<InvalidDataException>(() => Updater.Extract("x.tar.gz", FakeRelease.TarGz("linux-x64", new() { ["README-CLIENT.md"] = "only" }), Path.Combine(dir, "e")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "exvs2upd-" + Guid.NewGuid().ToString("n")[..10]); Directory.CreateDirectory(d); return d; }

    /// <summary>An installed "0.1.0" in a temp app folder, with settings/data that an update must never touch.</summary>
    private sealed class Install : IDisposable
    {
        public readonly string Root = Tmp();
        public string App => Path.Combine(Root, "app");
        public string Data => Path.Combine(App, "data");
        public readonly FakeFeed Feed = new();
        public readonly Guard Guard = new();
        public Install()
        {
            Directory.CreateDirectory(Data);
            foreach (var (n, t) in FakeRelease.Program("v0.1.0")) File.WriteAllText(Path.Combine(App, n), t);
            File.WriteAllText(Path.Combine(App, "cardserver.json"), "{\"settings\":\"keep\"}");
            File.WriteAllText(Path.Combine(Data, "cards.db"), "cards");
            File.WriteAllText(Path.Combine(Data, "client.json"), "{}");
            Directory.CreateDirectory(Path.Combine(Data, "patches"));
            File.WriteAllText(Path.Combine(Data, "patches", "secret.exvs2patch.json"), "private-patch");
            Directory.CreateDirectory(Path.Combine(App, "patches"));
            File.WriteAllText(Path.Combine(App, "patches", "also-private.exvs2patch.json"), "private-app-patch");
        }
        public Updater Make(string current = "0.1.0") => new(App, Data, Guard, null, AppVersion.Parse(current), "linux-x64", Feed, new[] { FakeRelease.Key.Public });
        public string Client => File.ReadAllText(Path.Combine(App, "exvs2-client"));
        public void Untouched()
        {
            Assert.Equal("{\"settings\":\"keep\"}", File.ReadAllText(Path.Combine(App, "cardserver.json")));
            Assert.Equal("cards", File.ReadAllText(Path.Combine(Data, "cards.db")));
            Assert.Equal("{}", File.ReadAllText(Path.Combine(Data, "client.json")));
            Assert.Equal("private-patch", File.ReadAllText(Path.Combine(Data, "patches", "secret.exvs2patch.json")));
            Assert.Equal("private-app-patch", File.ReadAllText(Path.Combine(App, "patches", "also-private.exvs2patch.json")));
        }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private static readonly UpdateSettings Ask = new() { FeedUrl = FakeRelease.FeedUrl, Mode = UpdateMode.Ask, Channel = UpdateChannel.Stable };

    [Fact]
    public async Task CheckDownloadInstallRevert_KeepsSettingsAndData()
    {
        using var t = new Install();
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.1.1", false, "linux-x64", notes: "Fixed the thing."));
        var u = t.Make();
        var st = await u.CheckAsync(Ask);
        Assert.Equal(UpdateState.Available, st.State); Assert.Equal("0.1.1", st.Available); Assert.Equal("Fixed the thing.", st.Notes);
        st = await u.DownloadAsync();
        Assert.Equal(UpdateState.Ready, st.State);
        Assert.Equal("client v0.1.0", t.Client); // nothing changes before install

        // A restarted updater remembers the verified download.
        Assert.Equal(UpdateState.Ready, t.Make().Status.State);

        Assert.Null(u.InstallAndApply());
        Assert.Equal("client v0.1.1", t.Client);
        Assert.Equal("0.1.0", u.PreviousVersion());
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(t.App, "previous", "exvs2-client")));
        t.Untouched();

        // Now running 0.1.1: go back.
        var u2 = t.Make("0.1.1");
        Assert.Null(u2.RevertAndApply());
        Assert.Equal("client v0.1.0", t.Client);
        Assert.Equal("0.1.1", u2.PreviousVersion());
        t.Untouched();

        // The reverted version isn't offered again (no auto-reinstall loop); a newer one is.
        var u3 = t.Make("0.1.0");
        Assert.Equal(UpdateState.UpToDate, (await u3.CheckAsync(Ask)).State);
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.1.1", false, "linux-x64"), FakeRelease.Add(t.Feed, "v0.1.2", false, "linux-x64"));
        Assert.Equal("0.1.2", (await u3.CheckAsync(Ask)).Available);
    }

    [Fact]
    public async Task BadSignature_IsRejected_AndNothingStaged()
    {
        using var t = new Install();
        var other = UpdateSignature.NewKeyPair();
        var arch = FakeRelease.TarGz("linux-x64", FakeRelease.Program("v0.2.0"));
        var sums = FakeRelease.Sums(("exvs2-client-linux-x64.tar.gz", arch));
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.2.0", false, "linux-x64", arch, sums, UpdateSignature.Sign(Encoding.UTF8.GetBytes(sums), other.PrivatePem)));
        var u = t.Make();
        await u.CheckAsync(Ask);
        var st = await u.DownloadAsync();
        Assert.Equal(UpdateState.Failed, st.State); Assert.Contains("signature", st.Message);
        Assert.False(File.Exists(Path.Combine(t.Data, "updates", "ready.json")));
        Assert.NotNull(u.InstallAndApply());
        Assert.Equal("client v0.1.0", t.Client);
    }

    [Fact]
    public async Task TamperedArchive_FailsChecksum()
    {
        using var t = new Install();
        var good = FakeRelease.TarGz("linux-x64", FakeRelease.Program("v0.2.0"));
        var sums = FakeRelease.Sums(("exvs2-client-linux-x64.tar.gz", good));
        var evil = FakeRelease.TarGz("linux-x64", FakeRelease.Program("EVIL"));
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.2.0", false, "linux-x64", evil, sums)); // signed sums, swapped archive
        var u = t.Make();
        await u.CheckAsync(Ask);
        var st = await u.DownloadAsync();
        Assert.Equal(UpdateState.Failed, st.State); Assert.Contains("checksum", st.Message);
        Assert.Equal("client v0.1.0", t.Client);
    }

    [Fact]
    public async Task TamperedChecksumList_FailsSignature()
    {
        using var t = new Install();
        var evil = FakeRelease.TarGz("linux-x64", FakeRelease.Program("EVIL"));
        var realSums = FakeRelease.Sums(("exvs2-client-linux-x64.tar.gz", FakeRelease.TarGz("linux-x64", FakeRelease.Program("v0.2.0"))));
        var sig = UpdateSignature.Sign(Encoding.UTF8.GetBytes(realSums), FakeRelease.Key.Private);
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.2.0", false, "linux-x64", evil, FakeRelease.Sums(("exvs2-client-linux-x64.tar.gz", evil)), sig));
        var u = t.Make();
        await u.CheckAsync(Ask);
        Assert.Contains("signature", (await u.DownloadAsync()).Message);
    }

    [Fact]
    public async Task Guard_BlocksInstallAndRevert_WhileACabRuns()
    {
        using var t = new Install();
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.1.1", false, "linux-x64"));
        var u = t.Make();
        await u.CheckAsync(Ask); await u.DownloadAsync();
        t.Guard.Why = "a game is running";
        Assert.Equal("Not now: a game is running.", u.InstallAndApply());
        Assert.Equal("client v0.1.0", t.Client);
        t.Guard.Why = null;
        Assert.Null(u.InstallAndApply());
        t.Guard.Why = "a game folder is being saved";
        Assert.NotNull(t.Make("0.1.1").RevertAndApply());
        Assert.Equal("client v0.1.1", t.Client);
    }

    /// <summary>[2026-11-24 security audit M4] A release build has no test key and (until the real key is made) no
    /// release key: it says so and never contacts the feed.</summary>
    [Fact]
    public async Task NoTrustedKeys_SaysSo_AndNeverFetches()
    {
        using var t = new Install();
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.2.0", false, "linux-x64"));
        var u = new Updater(t.App, t.Data, t.Guard, null, AppVersion.Parse("0.1.0"), "linux-x64", t.Feed, Array.Empty<string>());
        var st = await u.CheckAsync(Ask);
        Assert.Equal(UpdateState.Failed, st.State);
        Assert.Equal(UpdateSignature.NoKeyMessage, st.Message);
        Assert.Equal(0, t.Feed.Requests);
    }

    [Fact]
    public void TestKey_IsTrustedOnlyInDevBuilds()
    {
        Assert.Equal(UpdateSignature.TestKeyTrusted, UpdateSignature.TrustedKeys.Contains(UpdateSignature.TestKey));
        Assert.DoesNotContain(UpdateSignature.TestKey, UpdateSignature.ReleaseKeys);
        var csproj = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer.Local", "Exvs2.CardServer.Local.csproj"));
        Assert.Contains("'$(Configuration)' == 'Debug'", csproj);   // Release never defines EXVS2_UPDATE_TEST_KEY by itself
    }

    [Fact]
    public async Task ModeOff_AndStableChannel_DontDownloadBeta()
    {
        using var t = new Install();
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.2.0-beta.1", true, "linux-x64"));
        var u = t.Make();
        Assert.Equal(UpdateState.Off, (await u.CheckAsync(new UpdateSettings { FeedUrl = FakeRelease.FeedUrl, Mode = UpdateMode.Off })).State);
        Assert.Equal(0, t.Feed.Requests);
        Assert.Equal(UpdateState.UpToDate, (await u.CheckAsync(Ask)).State);
        var beta = await u.CheckAsync(new UpdateSettings { FeedUrl = FakeRelease.FeedUrl, Channel = UpdateChannel.Beta });
        Assert.Equal("0.2.0-beta.1", beta.Available); Assert.True(beta.Prerelease);
        Assert.Equal(UpdateState.Failed, (await u.CheckAsync(new UpdateSettings { FeedUrl = "http://example.com/releases" })).State);
    }

    [Fact]
    public async Task FailedSwap_PutsEverythingBack()
    {
        using var t = new Install();
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.1.1", false, "linux-x64"));
        var u = t.Make();
        await u.CheckAsync(Ask); await u.DownloadAsync();
        // Make one incoming file collide: a directory where a program file must go can't be overwritten.
        var staged = Directory.GetDirectories(Path.Combine(t.Data, "updates")).Single(d => Path.GetFileName(d) == "0.1.1");
        File.Delete(Path.Combine(t.App, "exvs2-client.exe"));
        Directory.CreateDirectory(Path.Combine(t.App, "exvs2-client.exe"));
        var err = u.InstallAndApply();
        Assert.NotNull(err);
        Assert.Equal("client v0.1.0", t.Client);
        Assert.False(Directory.Exists(Path.Combine(t.App, "previous")));
        Assert.True(Directory.Exists(Path.Combine(staged, "staged")));
        t.Untouched();
    }
}

public class UpdateApiTests
{
    [Fact]
    public async Task UpdateEndpoints_AreOperatorOnly_AndSettingsPersist()
    {
        await using var c = await TestClient.Start();
        var s = await c.Get("api/op/settings");
        // [2026-12-04] a new Client starts on Pre-release with Auto updates
        Assert.Equal("prerelease", s["update"]!["channel"]!.GetValue<string>());
        Assert.Equal("auto", s["update"]!["mode"]!.GetValue<string>());
        Assert.False(s["selfUpdate"]!.GetValue<bool>()); // test host isn't a published single-file build

        await c.Post("api/op/settings", new { update = new { channel = "beta", mode = "ask", feedUrl = "" } });
        // While only Pre-release is shown, a posted Beta or Stable choice is moved to Pre-release. Mode stays.
        Assert.Equal(UpdateChannel.Prerelease, c.Rt.Settings.Update.Channel);
        Assert.Equal(UpdateMode.Ask, c.Rt.Settings.Update.Mode);
        Assert.Equal(ReleaseFeed.DefaultFeed, c.Rt.Settings.Update.FeedUrl);
        Assert.Contains("\"prerelease\"", File.ReadAllText(Path.Combine(c.Data, "client.json")).ToLowerInvariant().Replace(" ", ""));

        var bad = await c.PostRaw("api/op/settings", new { update = new { feedUrl = "http://example.com/feed" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await c.PostRaw("api/op/update/install", new { })).StatusCode);

        // Not this PC (foreign Host = not operator) and no CSRF header: refused.
        foreach (var path in new[] { "api/op/update/install", "api/op/update/revert", "api/op/update/check" })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") }; req.Headers.Host = "evil.example";
            Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(req)).StatusCode);
            using var bare = new HttpClient { BaseAddress = c.Http.BaseAddress };
            Assert.Equal(HttpStatusCode.Forbidden, (await bare.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        }
        var st = new HttpRequestMessage(HttpMethod.Get, "api/status"); st.Headers.Host = "evil.example";
        var stj = System.Text.Json.Nodes.JsonNode.Parse(await (await c.Http.SendAsync(st)).Content.ReadAsStringAsync())!;
        Assert.False(stj["operatorAccess"]!.GetValue<bool>());

        Assert.Null(c.Rt.Busy());
        c.Rt.Importing = true;
        Assert.Equal("cards are being imported", c.Rt.Busy());
        c.Rt.Importing = false;

        c.Rt.Patches.MarkApplyingForTest(true);
        Assert.Equal("an exe is being patched", c.Rt.Busy());
        c.Rt.Patches.MarkApplyingForTest(false);
        Assert.Null(c.Rt.Busy());

        var folder = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = folder, name = "V29" });
        var exe = Path.Combine(folder, ExactExeRunningCheck.CabExe);
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => new string?[] { exe }));
        Assert.Equal("a cab is running", c.Rt.Busy());
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => Array.Empty<string?>()));
        Assert.Null(c.Rt.Busy());

        // Sibling folder names must not collide (same exact-path rule the patcher and launcher share).
        var p2 = Path.Combine(Path.GetDirectoryName(folder)!, "EXVS2IB_V29_P2", ExactExeRunningCheck.CabExe);
        Assert.Null(new ExactExeRunningCheck(() => new string?[] { exe }).Running(p2));
        Assert.NotNull(new ExactExeRunningCheck(() => new string?[] { exe }).Running(exe));
    }

    [Fact]
    public async Task Status_ShowsUpdateNotice_WithNotes()
    {
        await using var c = await TestClient.Start();
        var feed = new FakeFeed(); var guard = new Guard();
        FakeRelease.Publish(feed, FakeRelease.Add(feed, "v9.9.9", false, "linux-x64", notes: "Big fix."));
        var app = Path.Combine(c.Dir, "app"); Directory.CreateDirectory(app);
        c.Rt.UseUpdater(new Updater(app, c.Data, c.Rt, null, AppVersion.Parse("0.1.0"), "linux-x64", feed, new[] { FakeRelease.Key.Public }));
        c.Rt.Settings.Update.FeedUrl = FakeRelease.FeedUrl;
        await c.Post("api/op/update/check", new { });
        var st = await c.Get("api/status");
        Assert.Equal("9.9.9", st["update"]!["available"]!.GetValue<string>());
        Assert.Equal("ready", st["update"]!["state"]!.GetValue<string>());
        Assert.Equal("Big fix.", st["update"]!["notes"]!.GetValue<string>());
    }

    [Fact]
    public async Task IntegratedPages_Respond()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        foreach (var page in new[] { "setup", "players", "cabs", "replays", "home", "updates", "parity.js", "parity.css", "settings" })
            Assert.True((await c.Http.GetAsync(page)).IsSuccessStatusCode, page);
    }

}
