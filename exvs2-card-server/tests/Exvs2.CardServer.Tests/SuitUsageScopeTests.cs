using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-13 suit usage] Stats > Suit usage has the Leaderboards' server choices: All servers (master list), each saved server
/// by its saved name, This Client and My card. Counts come from each matchmaker's public /leaderboard/usage.
/// </summary>
[Collection("MasterHandler")]
public class SuitUsageScopeTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    /// <summary>Answers /leaderboard/usage per host, and a master list of two servers.</summary>
    sealed class Usage : HttpMessageHandler
    {
        public readonly List<string> Hosts = new();
        public Dictionary<string, HttpStatusCode> StatusByHost = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Down = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> NotEnough = new(StringComparer.OrdinalIgnoreCase);
        public string? Raw;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("/api/v1/servers", StringComparison.OrdinalIgnoreCase))
            {
                const string list = """{"service":"exvs2-master","servers":[{"id":"w","name":"West","matchUrl":"http://west.example.net/match"},{"id":"e","name":"East","matchUrl":"http://east.example.net/match"}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list, Encoding.UTF8, "application/json") });
            }
            if (!uri.AbsolutePath.Equals("/leaderboard/usage", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            lock (Hosts) Hosts.Add(uri.Host);
            if (Down.Contains(uri.Host)) throw new HttpRequestException("down");
            if (StatusByHost.TryGetValue(uri.Host, out var st) && st != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(st) { Content = new StringContent("{}") });
            if (NotEnough.Contains(uri.Host))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"available":false,"reason":"Not enough players have shared suit usage on this server yet.","cards":0,"suits":[],"bursts":[]}""", Encoding.UTF8, "application/json") });
            // west: suit 1101 x10 (6 wins), 3303 x2; east: suit 1101 x5 (1 win)
            var west = uri.Host.StartsWith("west") || uri.Host.StartsWith("north");
            var body = Raw ?? (west
                ? """{"available":true,"cards":4,"battles":12,"updatedUtc":"2026-12-13T20:00:00Z","suits":[{"id":1101,"battles":10,"wins":6,"winRate":60},{"id":3303,"battles":2,"wins":0,"winRate":0}],"bursts":[{"id":1,"battles":12,"wins":6,"winRate":50}]}"""
                : """{"available":true,"cards":3,"battles":5,"updatedUtc":"2026-12-13T21:00:00Z","suits":[{"id":1101,"battles":5,"wins":1,"winRate":20}],"bursts":[{"id":2,"battles":5,"wins":1,"winRate":20}]}""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    static CombinedBoards.Listed A(string name, string url) => new(name, url);

    // ---------------------------------------------------------------- UsageBoards

    [Fact]
    public async Task One_server_answers_with_counts_and_no_address()
    {
        var h = new Usage();
        using var ub = new UsageBoards(h);
        var r = await ub.FetchOne("North", "http://north.example.net:28090/match");
        Assert.True(r.Available);
        Assert.Equal(4, r.Cards);
        Assert.Equal(12, r.Battles);
        Assert.Equal(new uint[] { 1101, 3303 }, r.Suits.Select(x => x.Id).ToArray());
        Assert.Equal((10L, 6L, 60.0), (r.Suits[0].Battles, r.Suits[0].Wins, r.Suits[0].WinRate));
        Assert.Equal(1u, r.Bursts.Single().Id);
        Assert.All(h.Hosts, x => Assert.Equal("north.example.net", x));
        var json = JsonSerializer.Serialize(r, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ToLowerInvariant();
        Assert.DoesNotContain("example.net", json);
        Assert.DoesNotContain("http", json);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "North doesn't have suit usage yet (the server needs an update).", true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, "North doesn't have suit usage yet (the server needs an update).", true)]
    [InlineData(HttpStatusCode.Forbidden, "North doesn't share suit usage publicly.", false)]
    [InlineData(HttpStatusCode.Unauthorized, "North doesn't share suit usage publicly.", false)]
    [InlineData(HttpStatusCode.BadGateway, "North didn't return suit usage.", false)]
    public async Task A_server_that_cannot_answer_is_one_plain_line_with_its_saved_name(HttpStatusCode status, string line, bool tooOld)
    {
        using var ub = new UsageBoards(new Usage { StatusByHost = { ["north.example.net"] = status } });
        var r = await ub.FetchOne("North", "http://north.example.net:28090/match");
        Assert.False(r.Available);
        Assert.Equal(line, r.Reason);
        Assert.Equal(tooOld, r.TooOld);
        Assert.DoesNotContain("example.net", r.Reason);
    }

    [Fact]
    public async Task Down_short_of_data_bad_json_and_a_bad_address_are_plain_lines()
    {
        using var down = new UsageBoards(new Usage { Down = { "north.example.net" } });
        Assert.Equal("North isn't answering right now.", (await down.FetchOne("North", "http://north.example.net:28090/match")).Reason);
        using var few = new UsageBoards(new Usage { NotEnough = { "north.example.net" } });
        var f = await few.FetchOne("North", "http://north.example.net:28090/match");
        Assert.False(f.Available);
        Assert.False(f.TooOld);
        Assert.Equal("Not enough players on North have shared suit usage yet.", f.Reason);
        using var bad = new UsageBoards(new Usage { Raw = "this is not json" });
        Assert.Equal("North didn't return suit usage.", (await bad.FetchOne("North", "http://north.example.net:28090/match")).Reason);
        using var none = new UsageBoards(new Usage());
        Assert.Equal("North has no address its suit usage can be read from.", (await none.FetchOne("North", "not-a-url")).Reason);
    }

    [Fact]
    public async Task A_reply_with_wild_numbers_is_cleaned()
    {
        const string raw = """{"available":true,"cards":-5,"suits":[{"id":0,"battles":5,"wins":5},{"id":100000,"battles":5,"wins":5},{"id":7,"battles":10,"wins":99},{"id":7,"battles":2,"wins":1},{"id":8,"battles":-3,"wins":1}],"bursts":[{"id":9,"battles":4,"wins":1},{"id":0,"battles":4000000000,"wins":1}]}""";
        using var ub = new UsageBoards(new Usage { Raw = raw });
        var r = await ub.FetchOne("North", "http://north.example.net/match");
        Assert.Equal(0, r.Cards);
        var s = r.Suits.Single();   // ids 0 and 100000 and a negative count are dropped
        Assert.Equal((7u, 12L, 11L), (s.Id, s.Battles, s.Wins));   // the same id is added; wins never above battles
        Assert.Equal(new uint[] { 0 }, r.Bursts.Select(x => x.Id).ToArray());   // burst 9 is not a burst type
        Assert.Equal(100_000_000, r.Bursts[0].Battles);
    }

    [Fact]
    public async Task All_servers_adds_the_listed_servers_and_notes_the_skipped_one_by_name()
    {
        var h = new Usage { Down = { "east.example.net" } };
        using var ub = new UsageBoards(h);
        var r = await ub.Fetch(new[] { A("West", "http://west.example.net/match"), A("East", "http://east.example.net/match") });
        Assert.True(r.Available);
        Assert.Equal((2, 1), (r.Servers.Listed, r.Servers.Answered));
        Assert.Equal("1 of 2 servers answered. Skipped: East.", r.Note);
        Assert.Equal(12, r.Battles);
        var all = await new UsageBoards(new Usage()).Fetch(new[] { A("West", "http://west.example.net/match"), A("East", "http://east.example.net/match"), A("West again", "http://west.example.net/match") });
        Assert.Equal("", all.Note);
        Assert.Equal(2, all.Servers.Listed);
        Assert.Equal(7, all.Cards);
        Assert.Equal(17, all.Battles);                       // 12 + 5
        var s1101 = all.Suits.Single(x => x.Id == 1101);
        Assert.Equal((15L, 7L, 46.7), (s1101.Battles, s1101.Wins, s1101.WinRate));
        Assert.Equal(new uint[] { 1, 2 }, all.Bursts.Select(x => x.Id).ToArray());
        var json = JsonSerializer.Serialize(all, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ToLowerInvariant();
        Assert.DoesNotContain("example.net", json);
    }

    [Fact]
    public async Task All_servers_old_or_empty_servers_give_one_line_and_the_answer_is_cached_for_a_minute()
    {
        var old = new Usage { StatusByHost = { ["west.example.net"] = HttpStatusCode.NotFound, ["east.example.net"] = HttpStatusCode.NotFound } };
        var r = await new UsageBoards(old).Fetch(new[] { A("West", "http://west.example.net/match"), A("East", "http://east.example.net/match") });
        Assert.False(r.Available);
        Assert.True(r.TooOld);
        Assert.Equal("None of the servers on your list have suit usage yet (they need an update).", r.Reason);
        var few = await new UsageBoards(new Usage { NotEnough = { "west.example.net", "east.example.net" } }).Fetch(new[] { A("West", "http://west.example.net/match") });
        Assert.Equal("Not enough players have shared suit usage yet.", few.Reason);
        Assert.Equal("None of the listed servers returned suit usage.", (await new UsageBoards(new Usage { Down = { "west.example.net" } }).Fetch(new[] { A("West", "http://west.example.net/match") })).Reason);
        Assert.Equal("No server list is set up, so there is no combined suit usage.", (await new UsageBoards(new Usage()).Fetch(Array.Empty<CombinedBoards.Listed>())).Reason);

        var h = new Usage();
        var now = DateTime.UtcNow;
        using var ub = new UsageBoards(h) { UtcNow = () => now };
        var list = new[] { A("West", "http://west.example.net/match") };
        await ub.Fetch(list); await ub.Fetch(list);
        Assert.Single(h.Hosts);
        now = now.AddSeconds(61);
        await ub.Fetch(list);
        Assert.Equal(2, h.Hosts.Count);
    }

    // ---------------------------------------------------------------- the Client's own page API

    [Fact]
    public async Task Sources_list_saved_names_only_and_the_master_list_comes_first()
    {
        var h = new Usage();
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start(dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "master_list.json"), "{\"url\":\"https://master.example.net\"}");
            });
            c.Rt.Settings.SetupComplete = true;
            var n = (await c.Post("api/op/servers/add", new { matchUrl = "north.example.net:28090", label = "North" }))["id"]!.GetValue<string>();
            var raw = await c.Http.GetStringAsync("api/stats/usage/sources");
            var j = JsonNode.Parse(raw)!;
            Assert.True(j["hasMasterList"]!.GetValue<bool>());
            Assert.Equal(new[] { "North" }, j["servers"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray());
            Assert.Equal(n, j["servers"]![0]!["id"]!.GetValue<string>());
            Assert.DoesNotContain("example.net", raw);
            Assert.Empty(h.Hosts);   // nothing was asked yet
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task Picking_a_saved_server_asks_only_that_server_by_id()
    {
        var h = new Usage();
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start();
            c.Rt.Settings.SetupComplete = true;
            var n = (await c.Post("api/op/servers/add", new { matchUrl = "north.example.net:28090", label = "North" }))["id"]!.GetValue<string>();
            await c.Post("api/op/servers/add", new { matchUrl = "east.example.net:28090", label = "East" });
            var raw = await c.Http.GetStringAsync("api/stats/usage?scope=s:" + n);
            var j = JsonNode.Parse(raw)!;
            Assert.True(j["available"]!.GetValue<bool>());
            Assert.Equal("community", j["source"]!.GetValue<string>());
            Assert.Equal("North", j["label"]!.GetValue<string>());
            Assert.Equal(12, j["battles"]!.GetValue<int>());
            Assert.Equal("MS #1101", j["suits"]![0]!["name"]!.GetValue<string>());   // no suit names on this test Client: the game-table fallback
            Assert.DoesNotContain("example.net", raw);
            Assert.NotEmpty(h.Hosts);
            Assert.All(h.Hosts, x => Assert.Equal("north.example.net", x));
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task All_servers_uses_the_master_list_and_a_missing_list_says_so_in_one_line()
    {
        var h = new Usage();
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using (var none = await TestClient.Start())
            {
                none.Rt.Settings.SetupComplete = true;
                var r0 = await none.Get("api/stats/usage?scope=all");
                Assert.False(r0["available"]!.GetValue<bool>());
                Assert.Equal("No server list is set up, so there is no combined suit usage.", r0["reason"]!.GetValue<string>());
            }
            await using var c = await TestClient.Start(dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "master_list.json"), "{\"url\":\"https://master.example.net\"}");
            });
            c.Rt.Settings.SetupComplete = true;
            var raw = (await c.Http.GetStringAsync("api/stats/usage?scope=all"));
            var j = JsonNode.Parse(raw)!;
            Assert.True(j["available"]!.GetValue<bool>(), j["reason"]?.GetValue<string>() ?? "(no reason)");
            Assert.Equal(17, j["battles"]!.GetValue<int>());
            Assert.Equal(2, j["servers"]!["answered"]!.GetValue<int>());
            Assert.Equal("All servers", j["label"]!.GetValue<string>());
            Assert.DoesNotContain("example.net", raw);
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task A_server_that_is_too_old_is_a_plain_line_not_an_error_and_unknown_sources_are_refused()
    {
        var h = new Usage { StatusByHost = { ["north.example.net"] = HttpStatusCode.NotFound } };
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start();
            c.Rt.Settings.SetupComplete = true;
            var n = (await c.Post("api/op/servers/add", new { matchUrl = "north.example.net:28090", label = "North" }))["id"]!.GetValue<string>();
            var r = await c.Get("api/stats/usage?scope=s:" + n);
            Assert.False(r["available"]!.GetValue<bool>());
            Assert.True(r["tooOld"]!.GetValue<bool>());
            Assert.Equal("North doesn't have suit usage yet (the server needs an update).", r["reason"]!.GetValue<string>());
            Assert.Empty(r["suits"]!.AsArray());
            Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/stats/usage?scope=s:nope")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/stats/usage?scope=" + Uri.EscapeDataString("s:http://evil.example.net:28090"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await c.Http.GetAsync("api/stats/usage?scope=http://evil.example.net")).StatusCode);
            Assert.DoesNotContain("evil.example.net", h.Hosts);
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task This_Client_and_My_card_keep_their_numbers_and_the_old_scope_names_still_work()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var def = await c.Get("api/stats/usage");
        Assert.Equal("local", def["source"]!.GetValue<string>());
        Assert.Equal("client", def["scope"]!.GetValue<string>());
        Assert.Equal("client", (await c.Get("api/stats/usage?scope=server"))["scope"]!.GetValue<string>());   // the old name for This Client
        Assert.Equal("client", (await c.Get("api/stats/usage?scope=client"))["scope"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.GetAsync("api/stats/usage?scope=mine")).StatusCode);   // the operator has no card
        Assert.False((await c.Get("api/stats/usage/sources"))["signedIn"]!.GetValue<bool>());
    }

    // ---------------------------------------------------------------- what the Client shares

    private static byte[] Vsm(uint suit, bool win, uint burst) =>
        new Request.Types.SaveVsmOnResult { Result = new Request.Types.SaveVsmOnResult.Types.PlayResultGroup { MstMobileSuitId = suit, WinFlag = win, BurstType = burst } }.ToByteArray();

    [Fact]
    public async Task Each_cards_usage_in_one_pass_matches_its_own_usage_and_reaches_the_snapshot_as_counts_only()
    {
        await using var c = await TestClient.Start();
        using var f = new LegacyFixture();
        FakeCard a = FakeCard.Make(2601), b = FakeCard.Make(2602);
        var la = f.AddCard(a, "ALPHA", 10, 5, battles: 2);
        f.AddCard(b, "BRAVO", 3, 1, battles: 0);
        f.Exec($"""
            CREATE TABLE exvs2ob_player_burst_statistic (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), BurstType INTEGER, TotalBattle INTEGER, TotalWin INTEGER);
            INSERT INTO exvs2ob_player_burst_statistic(CardId, BurstType, TotalBattle, TotalWin) VALUES({la}, 1, 15, 9);
            """);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var cards = c.Rt.Server!.Context.Cards;
        var ida = cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!.CardId;
        var idb = cards.FindByUid(CardKeys.Derive(b.AccessCode, b.ChipId).Uid)!.CardId;
        var uidA = cards.FindById(ida)!.Uid;
        cards.RecordResult(ida, uidA, "vsm-on", Vsm(1101, true, 1), DateTimeOffset.UtcNow, 1, true, "mm", null);
        cards.RecordResult(ida, uidA, "vsm-on", Vsm(3303, false, 2), DateTimeOffset.UtcNow.AddSeconds(1), 1, false, "mm", null);
        var stats = new PlayStats(c.Rt.Server!.Context.Db);
        var per = stats.UsageByCard();
        foreach (var id in new[] { ida, idb })
        {
            var one = stats.Usage(id);
            if (one.Suits.Count == 0 && one.Bursts.Count == 0) { Assert.False(per.ContainsKey(id)); continue; }
            Assert.Equal(one.Suits.Select(x => (x.Id, x.Battles, x.Wins)), per[id].Suits.Select(x => (x.Id, x.Battles, x.Wins)));
            Assert.Equal(one.Bursts.Select(x => (x.Id, x.Battles, x.Wins)), per[id].Bursts.Select(x => (x.Id, x.Battles, x.Wins)));
        }
        Assert.Equal(1, per[ida].Suits.Single(x => x.Id == 3303).Battles);
        // the whole-Client total is the sum of the cards
        var total = stats.Usage();
        Assert.Equal(total.Suits.Sum(x => x.Battles), per.Values.Sum(u => u.Suits.Sum(x => x.Battles)));

        var rec = new CardRecord { Uid = "u1", Key = new byte[32], PilotId = 2_000_000_001u, Name = "ALPHA", CardId = ida };
        rec.Key[0] = 9;
        rec.Profile.ClassSoloWin = 3; rec.Profile.ClassIdSolo = 1; rec.Profile.RateSolo = 1500;
        rec.User.OpenPlayerLevel = true;
        var entries = LeaderboardSnapshotSubmitter.Build(1, new[] { rec }, usage: per);
        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        var u = doc.RootElement[0].GetProperty("usage");
        Assert.Equal(JsonValueKind.Array, u.GetProperty("suits")[0].ValueKind);
        Assert.Equal(3, u.GetProperty("suits")[0].GetArrayLength());      // [suit id, battles, wins]: counts only
        Assert.Contains(u.GetProperty("bursts").EnumerateArray(), r => r[0].GetInt64() == 1 && r[1].GetInt64() >= 15);
        // a card with no usage, or a Client that doesn't send it, carries no usage field value
        var none = LeaderboardSnapshotSubmitter.Build(1, new[] { rec });
        using var d2 = JsonDocument.Parse(JsonSerializer.Serialize(none, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Assert.Equal(JsonValueKind.Null, d2.RootElement[0].GetProperty("usage").ValueKind);
    }

    [Fact]
    public async Task A_snapshot_too_big_for_the_matchmaker_is_sent_without_usage()
    {
        var calls = new List<JsonObject>();
        var mm = new CaptureHandler(calls);
        var cfg = new Exvs2.CardServer.Core.Config.MatchmakingConfig { TagUrl = "http://mm.example.test:28090/tag", SubmitLeaderboard = true, SubmitAfterResultSeconds = 0, SubmitMinMatches = 1 };
        var cardsList = Enumerable.Range(1, 300).Select(i =>
        {
            var k = new byte[32]; k[0] = (byte)i; k[1] = (byte)(i >> 8);
            var r = new CardRecord { Uid = "u" + i, Key = k, PilotId = 2_000_000_000u + (uint)i, Name = "P" + i, CardId = i };
            r.Profile.ClassSoloWin = 2; r.Profile.ClassIdSolo = 1; r.Profile.RateSolo = 1500; r.User.OpenPlayerLevel = true;
            return r;
        }).ToList();
        var big = cardsList.ToDictionary(x => x.CardId, x => new UsageReport(
            Enumerable.Range(1, 120).Select(s => new UsageRow((uint)(1000 + s), 100_000 + s, 50_000)).ToList(), new[] { new UsageRow(1, 5_000_000, 1) }, 5_000_000, 1));
        await using var s = new LeaderboardSnapshotSubmitter(() => cfg, _ => "tk1.snapshot-test-key-not-real", () => cardsList, mm) { Usage = () => big };
        Assert.True(await s.SendNowAsync());
        var body = Assert.Single(calls);
        Assert.Equal(300, body["entries"]!.AsArray().Count);
        Assert.All(body["entries"]!.AsArray(), e => Assert.Null(e!["usage"]));
        calls.Clear();
        var small = cardsList.Take(5).ToDictionary(x => x.CardId, x => new UsageReport(new[] { new UsageRow(1101, 3, 1) }, new[] { new UsageRow(1, 3, 1) }, 3, 1));
        await using var s2 = new LeaderboardSnapshotSubmitter(() => cfg, _ => "tk1.snapshot-test-key-not-real", () => cardsList, mm) { Usage = () => small };
        Assert.True(await s2.SendNowAsync());
        var withUsage = Assert.Single(calls)["entries"]!.AsArray().Count(e => e!["usage"] is not null);
        Assert.Equal(5, withUsage);
    }

    sealed class CaptureHandler(List<JsonObject> calls) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            calls.Add(JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
        }
    }

    // ---------------------------------------------------------------- the page

    [Fact]
    public void The_page_has_the_leaderboards_server_menu_and_no_hardcoded_server()
    {
        var html = Asset("stats.html");
        var js = Asset("stats.js");
        Assert.Contains("id=\"usagesrc\"", html);
        Assert.DoesNotContain("id=\"scopeserver\"", html);
        Assert.DoesNotContain("Whole server", html);
        Assert.DoesNotContain("Whole server", js.Split("[2026-11-22] Stats tabs:")[0]);
        Assert.Contains("/api/stats/usage/sources", js);
        Assert.Contains("opts.push([\"all\", \"All servers\"])", js);
        Assert.Contains("opts.push([\"client\", \"This Client\"])", js);
        Assert.Contains("opts.push([\"mine\", \"My card\"])", js);
        Assert.True(js.IndexOf("[\"all\", \"All servers\"]", StringComparison.Ordinal) < js.IndexOf("[\"client\", \"This Client\"]", StringComparison.Ordinal));
        Assert.Contains("window.exvs2SuitPics", js);   // suit pictures from the existing image folder
        foreach (var bad in new[] { "roll" + "back", "http://", "https://" })
            Assert.DoesNotContain(bad, js, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("suit usage for one server, every server on your list, this Client's cards or your own card", html);
    }

    [Fact]
    public void Every_language_has_the_new_page_text()
    {
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(Asset($"i18n.{loc}.json"))!.AsObject();
            foreach (var k in new[] { "stats.usage_battles_counted", "stats.usage_hint_all", "stats.usage_hint_client", "stats.usage_source_label", "stats.combat_stats_for_one_card" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]?.GetValue<string>()), loc + " " + k);
        }
        var en = JsonNode.Parse(Asset("i18n.en.json"))!.AsObject();
        Assert.Contains("suit usage for one server", en["stats.combat_stats_for_one_card"]!.GetValue<string>());
        Assert.Contains("{0}", en["stats.usage_battles_counted"]!.GetValue<string>());
        foreach (var loc in new[] { "ja", "ko", "zh-Hans", "zh-Hant" })
            Assert.Contains("{0}", JsonNode.Parse(Asset($"i18n.{loc}.json"))!["stats.usage_battles_counted"]!.GetValue<string>());
    }
}
