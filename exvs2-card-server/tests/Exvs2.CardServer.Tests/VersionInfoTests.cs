using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>Version reporting: this Client's version, the game version placeholder, and the versions matchmaking
/// servers and other players report. Fake data only; no network.</summary>
public sealed class VersionInfoTests
{
    private sealed class Reply(string json, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? UserAgent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            UserAgent = r.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public void BuildInfo_IsSemverPlusShortCommit()
    {
        Assert.False(string.IsNullOrEmpty(BuildInfo.Version));
        Assert.DoesNotContain('+', BuildInfo.Version);
        Assert.True(BuildInfo.Commit.Length is 0 or 7);
        Assert.Equal(BuildInfo.Commit.Length > 0 ? BuildInfo.Version + "+" + BuildInfo.Commit : BuildInfo.Version, BuildInfo.Display);
        Assert.Equal(BuildInfo.Display, Exvs2.CardServer.Hosting.ServerContext.Version);
        Assert.EndsWith("/" + BuildInfo.Display, BuildInfo.ClientVersion);
        Assert.Matches("^exvs2-(client|card-server)/", BuildInfo.ClientVersion);
    }

    [Theory]
    [InlineData("0.0.1-proto+993b916c370ed1a7d3dadef83bea21fd33fb3298", null, "0.0.1-proto", "993b916")]
    [InlineData("0.2.0", null, "0.2.0", "")]
    [InlineData("0.2.0+notasha", null, "0.2.0", "")]
    [InlineData(null, "0.0.1", "0.0.1", "")]
    [InlineData("", null, "0.0.0", "")]
    public void BuildInfo_Parse(string? info, string? fallback, string version, string commit)
    {
        Assert.Equal((version, commit), BuildInfo.Parse(info, fallback));
    }

    [Theory]
    [InlineData("0.7.0+e2715a0", "0.7.0+e2715a0")]
    [InlineData(" v29 ", "v29")]
    [InlineData("<script>alert(1)</script>", "scriptalert1/script")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void CleanVersion_KeepsOnlySafeCharacters(string? v, string? expected) => Assert.Equal(expected, BuildInfo.CleanVersion(v));

    [Theory]
    [InlineData("vsac29_Release.exe", "IB-1.13-b106547")]
    [InlineData(@"C:\Games\EXVS2IB_V29\vsac29_Release.exe", "IB-1.13-b106547")]
    [InlineData("vsac28_Release.exe", "v28")]
    [InlineData("VSAC30_RELEASE.EXE", "v30")]
    [InlineData("vsac29_Release_LM.exe", null)]
    [InlineData("Server.exe", null)]
    [InlineData(null, null)]
    public void GameVersion_FromExeName(string? exe, string? expected) => Assert.Equal(expected, GameVersion.FromExeName(exe));

    [Fact]
    public void GameVersion_FromFolders_FallsBackToThePlaceholder()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-gamever-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            Assert.Equal("IB-1.13-b106547", GameVersion.Placeholder);
            Assert.Equal(GameVersion.Placeholder, BuildInfo.CleanVersion(GameVersion.Placeholder));   // survives every matchmaker's cleaning
            Assert.Equal("IB-1.13-b106547", GameVersion.FromFolders(Array.Empty<string?>()));
            Assert.Equal("IB-1.13-b106547", GameVersion.FromFolders(new[] { Path.Combine(root, "missing"), null, "" }));
            var lmOnly = Path.Combine(root, "lm"); Directory.CreateDirectory(lmOnly);
            File.WriteAllBytes(Path.Combine(lmOnly, "vsac29_Release_LM.exe"), Array.Empty<byte>());
            Assert.Equal("IB-1.13-b106547", GameVersion.FromFolders(new[] { lmOnly }));
            var other = Path.Combine(root, "other"); Directory.CreateDirectory(other);
            File.WriteAllBytes(Path.Combine(other, "vsac30_Release.exe"), Array.Empty<byte>());
            Assert.Equal("v30", GameVersion.FromFolders(new[] { lmOnly, other }));
            Assert.Equal("v31b", GameVersion.Resolve("v31b", new[] { other }));
            Assert.Equal("v30", GameVersion.Resolve("  ", new[] { other }));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Probe_ReadsTheServerVersion_OldServersHaveNone()
    {
        var h = new Reply("{\"service\":\"exvs2-matchmaking\",\"version\":\"0.7.0+e2715a0\",\"online\":3,\"searching\":1,\"inMatch\":0}");
        var st = await new MatchmakerProbe(h).CheckAsync("http://mm.example:28090/match");
        Assert.Equal(MatchState.Online, st.State);
        Assert.Equal("0.7.0+e2715a0", st.Version);
        Assert.Equal(BuildInfo.UserAgent, h.UserAgent);

        var old = await new MatchmakerProbe(new Reply("{\"online\":1,\"searching\":0,\"inMatch\":0}")).CheckAsync("http://mm.example:28090/match");
        Assert.Equal(MatchState.Online, old.State);
        Assert.Null(old.Version);

        var odd = await new MatchmakerProbe(new Reply("{\"version\":{\"x\":1},\"online\":1}")).CheckAsync("http://mm.example:28090/match");
        Assert.Null(odd.Version);
    }

    [Fact]
    public async Task PlayerList_RowsCarryVersions_MissingOnesAreUnknown()
    {
        var h = new Reply("{\"players\":[{\"name\":\"New\",\"state\":\"searching\",\"clientVersion\":\"exvs2-client/0.1.0+abc1234\",\"gameVersion\":\"v29\"},{\"name\":\"Old\",\"state\":\"searching\"},{\"name\":\"Odd\",\"clientVersion\":42,\"gameVersion\":\"<b>\"}]}");
        var r = await new PlayerListClient(h).FetchAsync("http://mm.example:28090/match", default);
        Assert.Equal(3, r.Players.Count);
        Assert.Equal("exvs2-client/0.1.0+abc1234", r.Players[0].ClientVersion);
        Assert.Equal("v29", r.Players[0].GameVersion);
        Assert.Equal("unknown", r.Players[1].ClientVersion);
        Assert.Equal("unknown", r.Players[1].GameVersion);
        Assert.Equal("unknown", r.Players[2].ClientVersion);
        Assert.Equal("b", r.Players[2].GameVersion);
        Assert.Equal(BuildInfo.UserAgent, h.UserAgent);
    }

    [Fact]
    public async Task Web_StatusServersAndPlayers_ShowVersions()
    {
        var mm = new StubMatchmaker("{\"players\":[{\"name\":\"Remote\",\"state\":\"searching\",\"clientVersion\":\"exvs2-client/0.1.0\",\"gameVersion\":\"v29\"},{\"name\":\"Older\",\"state\":\"searching\"}]}");
        var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, Exvs2.CardServer.Core.Config.ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"] ??= new JsonObject();
            cfg["matchmaking"]!["matchUrl"] = "http://127.0.0.1:9/match";
            cfg["matchmaking"]!["label"] = "Test MM";
            File.WriteAllText(path, cfg.ToJsonString());
        });
        await using var _ = c;
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        c.Rt.Settings.SetupComplete = true;

        var st = await c.Get("api/status");
        Assert.Equal(BuildInfo.Display, st["version"]!.GetValue<string>());
        Assert.Equal(BuildInfo.Display, st["client"]!["version"]!.GetValue<string>());
        Assert.Equal(BuildInfo.Commit, st["client"]!["commit"]!.GetValue<string>());
        Assert.Equal("IB-1.13-b106547", st["client"]!["game"]!.GetValue<string>());
        Assert.True(st["client"]!["gamePlaceholder"]!.GetValue<bool>());

        // Operator override, then back to automatic.
        await c.Post("api/op/parity", new { gameVersion = "v29x" });
        Assert.Equal("v29x", (await c.Get("api/status"))["client"]!["game"]!.GetValue<string>());
        Assert.False((await c.Get("api/status"))["client"]!["gamePlaceholder"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/parity", new { gameVersion = "v 29!" })).StatusCode);
        await c.Post("api/op/parity", new { gameVersion = "" });
        Assert.Equal("IB-1.13-b106547", (await c.Get("api/op/parity"))["gameVersionInUse"]!.GetValue<string>());

        var players = await c.Get("api/players");
        var rows = players["server"]!["players"]!.AsArray();
        Assert.Equal("exvs2-client/0.1.0", rows[0]!["clientVersion"]!.GetValue<string>());
        Assert.Equal("v29", rows[0]!["gameVersion"]!.GetValue<string>());
        Assert.Equal("unknown", rows[1]!["clientVersion"]!.GetValue<string>());
        Assert.Equal("unknown", rows[1]!["gameVersion"]!.GetValue<string>());

        // Every server in the browser gets a version slot (null when it doesn't answer or doesn't report one).
        await c.Post("api/op/servers/add", new Dictionary<string, string> { ["matchUrl"] = "http://127.0.0.1:9/match", ["label"] = "Nowhere" });
        var servers = (await c.Get("api/op/servers"))["servers"]!.AsArray();
        Assert.All(servers, s => Assert.True(s!.AsObject().ContainsKey("version")));
    }
}
