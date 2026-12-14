using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Full-width server browser, shared player-counter totals, ping, and Get a new key in Edit.</summary>
public class ServerBrowserRedesignTests
{
    [Fact]
    public void Summary_counts_mix_and_class_from_searching_players_only()
    {
        var online = new MatchmakerStatus(MatchState.Online, "", 10, 4, DateTimeOffset.Now, 3, "1.0", 42);
        var down = new MatchmakerStatus(MatchState.Unreachable, "x", null, null, DateTimeOffset.Now);
        PlayerRow P(string state, string? mode) => new("P", state, mode, "wired", "stable");
        var players = new[]
        {
            P("searching", "mix-match"),
            P("searching", "free-mixed"),
            P("searching", "class-match"),
            P("searching", "class-a"),
            P("searching", "shuffle"),
            P("in_match", "mix-match"),   // already in a match: not a searching count
            P("idle", "class-b"),
        };
        var tot = ServerBrowserSummary.From(new[] { (online, (IReadOnlyList<PlayerRow>)players), (down, (IReadOnlyList<PlayerRow>?)null) });
        Assert.Equal(10, tot.Online);
        Assert.Equal(3, tot.InMatch);
        Assert.Equal(1, tot.Answered);
        Assert.Equal(2, tot.InMix);
        Assert.Equal(2, tot.InClass);
        Assert.Equal(5, tot.Searching);
        Assert.Equal(0, tot.ClassPartner); // player list present, no recruit-ranked rows
        Assert.True(ServerBrowserSummary.IsMix("mix-match"));
        Assert.True(ServerBrowserSummary.IsClass("class-x"));
        Assert.True(ServerBrowserSummary.IsClassPartner("recruit-ranked"));
        Assert.False(ServerBrowserSummary.IsClassPartner("recruit-casual"));
        Assert.False(ServerBrowserSummary.IsClass("recruit-ranked"));
        Assert.False(ServerBrowserSummary.IsMix("class-match"));
    }

    [Fact]
    public void Summary_counts_class_partner_from_status_or_player_list_and_is_unknown_without_either()
    {
        PlayerRow P(string state, string? mode) => new("P", state, mode, "wired", "stable");
        var online = new MatchmakerStatus(MatchState.Online, "", 4, 3, DateTimeOffset.Now, 1, "1.0", 10, SearchingClassPartner: 2);
        var listed = new[] { P("searching", "recruit-ranked"), P("searching", "recruit-ranked"), P("searching", "recruit-casual"), P("searching", "class-solo"), P("in_match", "recruit-ranked") };
        // /status field wins (2); the player list also has 2 recruit-ranked searchers, but must not be added on top
        var fromStatus = ServerBrowserSummary.From(new[] { (online, (IReadOnlyList<PlayerRow>?)listed) });
        Assert.Equal(2, fromStatus.ClassPartner);
        Assert.Equal(1, fromStatus.InClass);
        Assert.Equal(4, fromStatus.Searching);

        var oldMm = new MatchmakerStatus(MatchState.Online, "", 4, 3, DateTimeOffset.Now, 1, "0.7.0");
        var fromList = ServerBrowserSummary.From(new[] { (oldMm, (IReadOnlyList<PlayerRow>?)listed) });
        Assert.Equal(2, fromList.ClassPartner); // fallback: two searching recruit-ranked rows

        var noList = ServerBrowserSummary.From(new[] { (oldMm, (IReadOnlyList<PlayerRow>?)null) });
        Assert.Null(noList.ClassPartner); // older matchmaker, no player list: the tile shows a dash

        var down = new MatchmakerStatus(MatchState.Unreachable, "x", null, null, DateTimeOffset.Now, SearchingClassPartner: 9);
        var ignored = ServerBrowserSummary.From(new[] { (down, (IReadOnlyList<PlayerRow>?)listed) });
        Assert.Null(ignored.ClassPartner);
        Assert.Equal(0, ignored.Answered);
    }

    [Fact]
    public async Task Summary_endpoint_is_operator_only_and_returns_totals()
    {
        await using var c = await TestClient.Start();
        var mm = new FakePlayers();
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        await c.Post("api/op/servers/add", new { matchUrl = "http://127.0.0.1:1/match", label = "Server A" });
        var j = JsonNode.Parse(await c.Http.GetStringAsync("api/op/servers/summary"))!;
        Assert.True(j["online"] is JsonValue);
        Assert.True(j["inMix"] is JsonValue);
        Assert.True(j["inClass"] is JsonValue);
        Assert.True(j.AsObject().ContainsKey("classPartner"));
        Assert.True(j["searching"] is JsonValue);
        Assert.True(j["inMatch"] is JsonValue);
        Assert.True(j["answered"] is JsonValue);
        var req = new HttpRequestMessage(HttpMethod.Get, "api/op/servers/summary"); req.Headers.Host = "evil.example";
        Assert.False((await c.Http.SendAsync(req)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Servers_list_includes_ping_when_the_matchmaker_answers()
    {
        var n = 0;
        var h = new DelegateHandler((_, _) =>
        {
            n++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"version":"0.7.0","online":2,"searching":1,"inMatch":1}""", Encoding.UTF8, "application/json")
            });
        });
        var probe = new MatchmakerProbe(h);
        var st = await probe.CheckAsync("http://server-a.example.net:28090/match");
        Assert.Equal(MatchState.Online, st.State);
        Assert.NotNull(st.PingMs);
        Assert.InRange(st.PingMs!.Value, 0, 3000);
        Assert.Equal(2, st.Online);
        Assert.Equal(1, n);
        var down = await new MatchmakerProbe(new DelegateHandler((_, _) => throw new HttpRequestException("down"))).CheckAsync("http://server-b.example.net:28090/match");
        Assert.Equal(MatchState.Unreachable, down.State);
        Assert.Null(down.PingMs);
    }

    [Fact]
    public void New_key_warning_says_stats_stay_and_is_only_in_the_edit_panel()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("id=\"editkeyzone\"", html);
        Assert.Contains("id=\"editnewkey\"", html);
        Assert.Contains("Stats on this Client and existing leaderboard entries are unaffected.", html);
        Assert.Contains("The old key stops working right away.", html);
        Assert.DoesNotContain("Ask ${s.label} for a new key?", js);
        // The main row/menu builder never labels a button "Get a new key"; that label lives in the Edit danger zone and confirm dialog.
        Assert.Contains("id=\"newkeygo\"", html);
        Assert.Contains("dangerzone", html);
    }

    [Fact]
    public void Players_page_has_counter_tiles_and_the_listed_server_picker()
    {
        var players = Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        Assert.Contains("id=\"playercounts-card\"", players);
        Assert.Contains("id=\"srvsum\"", players);
        Assert.Contains("id=\"plserver\"", players);
        Assert.Contains("id=\"plsrvth\"", players);
        Assert.Contains("id=\"remote\"", players);
        Assert.Contains("id=\"here\"", players);
        // [2026-12-08] one page: Players is the first (default) tab, then the old Server browser's tabs
        Assert.Contains("data-tab=\"players\"", players);
        Assert.Contains("data-srvtab=\"players\"", players);
        Assert.Contains("data-tab=\"servers\"", players);
        Assert.Null(ClientWeb.Asset("servers.html"));   // no separate Server browser page any more
        var parity = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("exvs2MountPlayerCounts($(\"#srvsum\"), { onPick: pick })", parity);
        Assert.Contains("/api/op/servers/${s.id}/players", parity);
        Assert.Contains("fillPlayerPicker", parity);
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("window.exvs2PlayersTabs", app);
        var index = Encoding.UTF8.GetString(ClientWeb.Asset("index.html")!);
        Assert.Contains("id=\"playercounts-card\"", index);
        Assert.Contains("href=\"/players\"", index);
        Assert.DoesNotContain("/servers#players", index);
    }

    [Fact]
    public void Players_page_server_picker_defaults_to_all_servers()
    {
        var players = Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        Assert.Contains("<option value=\"\">All servers</option>", players);
        var parity = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        // Fresh or rebuilt picker: All servers (empty value), not the in-use or first listed server.
        Assert.Contains("const want = keep ? cur : \"\";", parity);
        Assert.DoesNotContain("const want = keep ? cur : active;", parity);
        Assert.DoesNotContain("(listed.find(s => s.active) || listed[0]).id", parity);
        // A later pick, including All servers, is kept when the list is redrawn.
        Assert.Contains("const keep = sel.options.length > 1 && (cur === \"\" || listed.some(s => s.id === cur));", parity);
        Assert.Contains("await drawListed($(\"#plserver\") ? $(\"#plserver\").value : \"\", seq);", parity);
        Assert.Contains("On the matchmaking server · all servers", parity);
    }

    [Fact]
    public void Players_column_shows_only_the_online_count()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("class: \"srvplayers-cell\", text: String(s.online ?? 0)", js);
        Assert.DoesNotContain("${o} / ${q} / ${m}", js);
        Assert.DoesNotContain("title: `${o} online · ${q} searching · ${m} in a match`", js);
        Assert.Contains("if (sortKey === \"players\") return s.state === \"online\" ? (s.online ?? 0) : -1", js);
    }

        private sealed class FakePlayers : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = """{"players":[{"name":"ALPHA","state":"searching","mode":"mix-match","connection":"wired","quality":"stable"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
        public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => _send = send;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => _send(r, ct);
    }
}
