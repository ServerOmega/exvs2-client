using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-12 server picker] The Leaderboards Server menu lists the player's saved servers by saved name; a server's own board is
/// asked for only when it is picked. The Master list tab gets a "Use this server" button per row.
/// </summary>
[Collection("MasterHandler")]
public class LeaderboardServerPickerTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    /// <summary>Answers each server's public /leaderboard/data. Per-host status or a thrown "down" error.</summary>
    sealed class Boards : HttpMessageHandler
    {
        public readonly List<string> Hosts = new();
        public Dictionary<string, HttpStatusCode> StatusByHost = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Down = new(StringComparer.OrdinalIgnoreCase);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (!uri.AbsolutePath.Equals("/leaderboard/data", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            lock (Hosts) Hosts.Add(uri.Host);
            if (Down.Contains(uri.Host)) throw new HttpRequestException("down");
            if (StatusByHost.TryGetValue(uri.Host, out var st) && st != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(st) { Content = new StringContent("{}") });
            var board = uri.Query.Contains("board=mix") ? "mix" : uri.Query.Contains("board=class-team") ? "class-team" : "class-solo";
            var who = uri.Host.Split('.')[0] + "-pilot";
            var body = "{\"board\":\"" + board + "\",\"minMatches\":5,\"ranked\":1,\"rows\":[{\"rank\":1,\"name\":\"" + who
                + "\",\"hidden\":false,\"classId\":2,\"grade\":3,\"rate\":1400,\"wins\":9,\"losses\":1,\"matches\":10,\"winRate\":90,\"topSuitId\":5,\"key\":\"deadbeef\"}],\"showProvisional\":false,\"provisionalCount\":0,\"provisional\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task One_server_is_asked_alone_and_its_rows_carry_no_address_or_key()
    {
        var h = new Boards();
        using var cb = new CombinedBoards(h);
        var r = await cb.FetchOne("North", "http://north.example.net:28090/match");
        Assert.True(r.Available);
        Assert.Equal(new[] { "class-solo", "class-team", "mix" }, r.Pages.Select(p => p.Board).ToArray());
        Assert.Equal("north-pilot", r.Pages[0].Rows[0].Name);
        Assert.Equal(1, r.Pages[0].Rows[0].Rank);
        Assert.Equal(1, r.Servers.Listed);
        Assert.Equal("", r.Note);
        Assert.All(h.Hosts, x => Assert.Equal("north.example.net", x));
        var json = JsonSerializer.Serialize(r, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ToLowerInvariant();
        Assert.DoesNotContain("example.net", json);
        Assert.DoesNotContain("deadbeef", json);
        Assert.DoesNotContain("http", json);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "North doesn't share its leaderboard publicly.")]
    [InlineData(HttpStatusCode.Unauthorized, "North doesn't share its leaderboard publicly.")]
    [InlineData(HttpStatusCode.NotFound, "North doesn't offer a public leaderboard.")]
    [InlineData(HttpStatusCode.BadGateway, "North didn't return a leaderboard.")]
    public async Task A_server_that_cannot_give_its_board_is_one_plain_line_with_its_saved_name(HttpStatusCode status, string line)
    {
        using var cb = new CombinedBoards(new Boards { StatusByHost = { ["north.example.net"] = status } });
        var r = await cb.FetchOne("North", "http://north.example.net:28090/match");
        Assert.False(r.Available);
        Assert.Equal(line, r.Reason);
        Assert.DoesNotContain("example.net", r.Reason);
    }

    [Fact]
    public async Task A_server_that_is_down_and_a_bad_address_are_one_plain_line()
    {
        using var cb = new CombinedBoards(new Boards { Down = { "north.example.net" } });
        Assert.Equal("North isn't answering right now.", (await cb.FetchOne("North", "http://north.example.net:28090/match")).Reason);
        Assert.Equal("North has no address its leaderboard can be read from.", (await cb.FetchOne("North", "not-a-url")).Reason);
    }

    static ServerBook.Entry E(string id, string label, string url) => new() { Id = id, Label = label, MatchUrl = url };

    [Fact]
    public void The_menu_shows_saved_names_only_never_an_address()
    {
        var picks = ClientLeaderboards.Picks(new[]
        {
            E("1", "North", "http://north.example.net:28090/match"),
            E("2", "mm.example.net", "http://mm.example.net:28090/match"),          // saved without a name: labeled with its host
            E("3", "203.0.113.9", "http://203.0.113.9:28090/match"),
            E("4", "http://x.example.net/match", "http://x.example.net/match"),
            E("5", "North", "http://north2.example.net:28090/match"),                // same saved name twice
        });
        Assert.Equal(new[] { "North", "Unnamed server 1", "Unnamed server 2", "Unnamed server 3", "North 2" }, picks.Select(p => p.Name).ToArray());
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, picks.Select(p => p.Id).ToArray());
        Assert.Equal("Unnamed server", ClientLeaderboards.Picks(new[] { E("9", "10.0.0.5:28090", "http://10.0.0.5:28090/match") })[0].Name);
    }

    [Fact]
    public async Task The_page_lists_every_saved_server_by_name_and_asks_none_of_them_until_one_is_picked()
    {
        var h = new Boards();
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start();
            c.Rt.Settings.SetupComplete = true;
            var n = (await c.Post("api/op/servers/add", new { matchUrl = "north.example.net:28090", label = "North" }))["id"]!.GetValue<string>();
            var e = (await c.Post("api/op/servers/add", new { matchUrl = "east.example.net:28090", label = "East" }))["id"]!.GetValue<string>();
            var raw = await c.Http.GetStringAsync("api/leaderboards");
            var list = JsonNode.Parse(raw)!["servers"]!.AsArray();
            Assert.Equal(new[] { "North", "East" }, list.Select(x => x!["name"]!.GetValue<string>()).ToArray());
            Assert.Equal(new[] { n, e }, list.Select(x => x!["id"]!.GetValue<string>()).ToArray());
            Assert.DoesNotContain("example.net", raw);   // no address in the page data
            Assert.Empty(h.Hosts);                        // nothing asked a listed server for its board
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task Picking_a_server_loads_only_that_servers_board_by_id()
    {
        var h = new Boards();
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start();
            c.Rt.Settings.SetupComplete = true;
            var n = (await c.Post("api/op/servers/add", new { matchUrl = "north.example.net:28090", label = "North" }))["id"]!.GetValue<string>();
            await c.Post("api/op/servers/add", new { matchUrl = "east.example.net:28090", label = "East" });
            var raw = await c.Http.GetStringAsync("api/leaderboards/server?id=" + n);
            var r = JsonNode.Parse(raw)!;
            Assert.True(r["available"]!.GetValue<bool>());
            Assert.Equal("North", r["name"]!.GetValue<string>());
            Assert.Equal("north-pilot", r["boards"]![0]!["rows"]![0]!["name"]!.GetValue<string>());
            Assert.DoesNotContain("example.net", raw);
            Assert.DoesNotContain("deadbeef", raw);
            Assert.NotEmpty(h.Hosts);
            Assert.All(h.Hosts, x => Assert.Equal("north.example.net", x));
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task A_refusing_server_is_a_plain_line_not_an_error_page_and_an_unknown_id_is_404()
    {
        var h = new Boards { StatusByHost = { ["north.example.net"] = HttpStatusCode.Forbidden } };
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start();
            c.Rt.Settings.SetupComplete = true;
            var n = (await c.Post("api/op/servers/add", new { matchUrl = "north.example.net:28090", label = "North" }))["id"]!.GetValue<string>();
            var r = await c.Get("api/leaderboards/server?id=" + n);
            Assert.False(r["available"]!.GetValue<bool>());
            Assert.Equal("North doesn't share its leaderboard publicly.", r["reason"]!.GetValue<string>());
            var missing = await c.Http.GetAsync("api/leaderboards/server?id=nope");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            // an address is never accepted from the browser: only a saved id
            var url = await c.Http.GetAsync("api/leaderboards/server?id=" + Uri.EscapeDataString("http://evil.example.net:28090"));
            Assert.Equal(HttpStatusCode.NotFound, url.StatusCode);
            Assert.DoesNotContain("evil.example.net", h.Hosts);
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task The_active_server_is_named_so_the_page_can_reuse_its_board()
    {
        try
        {
            ClientLeaderboards.MasterHandler = new Boards();
            await using var c = await TestClient.Start();
            c.Rt.Settings.SetupComplete = true;
            var n = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Here" }))["id"]!.GetValue<string>();
            await c.Post("api/op/servers/add", new { matchUrl = "east.example.net:28090", label = "East" });
            await c.Post($"api/op/servers/{n}/use", new { });
            await c.WaitRestart();
            var r = await c.Get("api/leaderboards");
            Assert.Equal(n, r["activeServerId"]!.GetValue<string>());
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public void The_page_builds_the_menu_from_saved_servers_loads_on_pick_and_names_no_server()
    {
        var js = Asset("leaderboard.js");
        Assert.Contains("data.servers", js);
        Assert.Contains("api(\"/api/leaderboards/server?id=\" + encodeURIComponent(x.sid))", js);
        Assert.Contains("boards: null", js);   // a picked server's board is not part of the first answer
        Assert.Contains("label: L(\"extra.lb_all_servers\", \"All servers\")", js);
        Assert.True(js.IndexOf("id: \"all\"", StringComparison.Ordinal) < js.IndexOf("for (const sv of saved)", StringComparison.Ordinal));   // All servers stays first (the default)
        Assert.Contains("src.cur.error", js);
        foreach (var bad in new[] { "roll" + "back", "http://", "https://" })
            Assert.DoesNotContain(bad, js, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_master_list_row_has_a_use_this_server_button_or_says_active()
    {
        var js = Asset("masterlist.js");
        Assert.Contains("text: \"Use this server\"", js);
        Assert.Contains("text: \"Active\"", js);
        Assert.Contains("/api/op/servers/${s.savedId}/use", js);
        Assert.Contains("s.locked", js);
        Assert.Contains("s.inMyList ? useCell(s)", js);
        Assert.DoesNotContain("roll" + "back", js, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_master_list_tells_each_row_its_saved_id_and_which_one_is_active()
    {
        using var master = new LoopbackMaster("""
            {"service":"exvs2-master","servers":[
              {"id":"a","name":"Server A","matchUrl":"http://a.example.net:28090/match"},
              {"id":"b","name":"Server B","matchUrl":"http://b.example.net:28090/match"}
            ]}
            """);
        await using var c = await TestClient.Start();
        await c.Post("api/op/servers/master", new { masters = master.Url });
        await c.Post("api/op/servers/master/import", new { activate = "false" });
        var saved = (await c.Get("api/op/servers"))["servers"]!.AsArray();
        var idA = saved.First(x => x!["label"]!.GetValue<string>() == "Server A")!["id"]!.GetValue<string>();
        var idB = saved.First(x => x!["label"]!.GetValue<string>() == "Server B")!["id"]!.GetValue<string>();

        var before = (await c.Get("api/op/servers/master"))["servers"]!.AsArray();
        var a0 = before.First(x => x!["name"]!.GetValue<string>() == "Server A")!;
        Assert.Equal(idA, a0["savedId"]!.GetValue<string>());
        Assert.False(a0["active"]!.GetValue<bool>());
        Assert.False(a0["locked"]!.GetValue<bool>());

        await c.Post($"api/op/servers/{idA}/use", new { });
        await c.WaitRestart();
        var after = (await c.Get("api/op/servers/master"))["servers"]!.AsArray();
        var a = after.First(x => x!["name"]!.GetValue<string>() == "Server A")!;
        var b = after.First(x => x!["name"]!.GetValue<string>() == "Server B")!;
        Assert.True(a["active"]!.GetValue<bool>());
        Assert.False(b["active"]!.GetValue<bool>());
        Assert.Equal(idB, b["savedId"]!.GetValue<string>());
    }

    private sealed class LoopbackMaster : IDisposable
    {
        readonly HttpListener _l;
        readonly CancellationTokenSource _cts = new();
        public string Url { get; }

        public LoopbackMaster(string json)
        {
            var port = Free();
            _l = new HttpListener();
            Url = $"http://127.0.0.1:{port}";
            _l.Prefixes.Add(Url + "/");
            _l.Start();
            _ = Task.Run(() => Serve(json));
        }

        async Task Serve(string json)
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var ctx = await _l.GetContextAsync();
                    var ok = ctx.Request.Url?.AbsolutePath.TrimEnd('/') == "/api/v1/servers";
                    ctx.Response.StatusCode = ok ? 200 : 404;
                    ctx.Response.ContentType = "application/json";
                    var bytes = Encoding.UTF8.GetBytes(ok ? json : "{}");
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }

        static int Free()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _l.Close(); } catch { }
            _cts.Dispose();
        }
    }
}
