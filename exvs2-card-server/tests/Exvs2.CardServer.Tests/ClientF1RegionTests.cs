using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-20] Federation F1 on the Client (several masters, merge, last-known cache) and region tags.</summary>
public sealed class ClientF1RegionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("f1-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>Several masters by host; Down = refused; Slow = never answers (hits the 3 s timeout).</summary>
    private sealed class Masters : HttpMessageHandler
    {
        public readonly Dictionary<string, string> Lists = new();
        public readonly HashSet<string> Down = new(), Slow = new();
        public readonly List<string> Hits = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var host = r.RequestUri!.Host;
            lock (Hits) Hits.Add(host);
            if (Down.Contains(host)) throw new HttpRequestException("refused");
            if (Slow.Contains(host)) await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Lists[host], Encoding.UTF8, "application/json") };
        }
    }

    private static string List(params object[] servers) => JsonSerializer.Serialize(new { service = "exvs2-master", servers });
    private static object Srv(string id, string name, string match, int online, string lastSeen, string regionCode = "", long seq = 0) =>
        new { id, name, matchUrl = match, online, lastSeen, regionCode, seq };

    private (ClientMasterList L, Masters M) Three()
    {
        var m = new Masters();
        // Server A is on all three (a different phase-1 id on each), Server B on m1 + m3, a test box only on m2
        m.Lists["m1.example.net"] = List(Srv("srv-a1", "Server A", "http://server-a.example.net:28090/match", 5, "2026-11-20T12:00:00Z", "NA"),
                                         Srv("srv-b1", "Server B", "http://server-b.example.net:28090/match", 2, "2026-11-20T12:00:00Z", "EU"));
        m.Lists["m2.example.net"] = List(Srv("srv-a2", "Server A (newer)", "http://SERVER-A.example.net:28090/match", 6, "2026-11-20T12:00:20Z", "NA"),
                                         Srv("srv-tb2", "Test box", "http://tb.example.net:28090/match", 0, "2026-11-20T12:00:00Z"));
        m.Lists["m3.example.net"] = List(Srv("srv-a3", "Server A", "http://server-a.example.net:28090/match", 4, "2026-11-20T11:59:00Z", "NA"),
                                         Srv("srv-b3", "Server B", "http://server-b.example.net:28090/match", 2, "2026-11-20T11:59:50Z", "EU", seq: 0));
        var l = new ClientMasterList(_dir, m);
        l.SetMasters(new[] { "https://m1.example.net", "https://m2.example.net", "https://m3.example.net" });
        return (l, m);
    }

    // ---- settings ---------------------------------------------------------------------------------------

    [Fact]
    public void Old_single_url_file_migrates_to_one_master()
    {
        File.WriteAllText(Path.Combine(_dir, "master_list.json"), "{\"url\":\"https://master.example.net\"}");
        var l = new ClientMasterList(_dir);
        Assert.Equal(new[] { "https://master.example.net" }, l.Masters);
        Assert.Equal("https://master.example.net", l.Url);
    }

    [Fact]
    public void Saving_masters_keeps_url_for_older_clients_and_dedupes()
    {
        var l = new ClientMasterList(_dir);
        l.SetMasters(ClientMasterList.SplitList("m1.example.net\nhttps://m1.example.net/\n m2.example.net, m3.example.net"));
        Assert.Equal(new[] { "https://m1.example.net", "https://m2.example.net", "https://m3.example.net" }, l.Masters);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "master_list.json")));
        Assert.Equal("https://m1.example.net", doc.RootElement.GetProperty("url").GetString());
        Assert.Throws<Exvs2.CardServer.Http.ApiException>(() => l.SetMasters(new[] { "https://ok.example.net", "ftp://bad" }));
        Assert.Equal(3, l.Masters.Count);                       // nothing saved on error
        Assert.Throws<Exvs2.CardServer.Http.ApiException>(() => l.SetMasters(Enumerable.Range(1, 6).Select(i => $"https://m{i}.example.net")));
        l.SetMasters(Array.Empty<string>());
        Assert.Empty(l.Masters);
        Assert.Equal("", l.Url);
    }

    // ---- merge ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Merges_by_match_address_newest_wins_ids_become_aliases_nothing_summed()
    {
        var (l, m) = Three();
        var r = await l.FetchAsync(default);
        Assert.True(r.Ok);
        Assert.False(r.Stale);
        Assert.Equal(3, m.Hits.Distinct().Count());
        Assert.Equal(3, r.Rows.Count);                          // Server A, Server B, Test box: no duplicates
        var serverA = r.Rows.Single(x => x.Name.StartsWith("Server A"));
        Assert.Equal("Server A (newer)", serverA.Name);                     // newest lastSeen
        Assert.Equal(6, serverA.Online);                              // not 5 + 6 + 4
        Assert.Equal("srv-a2", serverA.Id);
        Assert.Equal(new[] { "srv-a1", "srv-a3" }, serverA.Aliases.OrderBy(x => x));
        Assert.Equal(3, serverA.Sources);
        Assert.Equal("NA", serverA.RegionCode);
        var serverB = r.Rows.Single(x => x.Name == "Server B");
        Assert.Equal(2, serverB.Sources);
        Assert.Equal("srv-b1", serverB.Id);                     // m1 saw it last
        Assert.Equal(new[] { "srv-b3" }, serverB.Aliases);
        Assert.Equal(1, r.Rows.Single(x => x.Name == "Test box").Sources);
    }

    [Fact]
    public void Higher_seq_beats_newer_last_seen()
    {
        var a = new ClientMasterList.Row { Id = "a", Name = "Old desc", MatchUrl = "http://x.example.net:28090/match", Seq = 7, LastSeen = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc) };
        var b = new ClientMasterList.Row { Id = "b", Name = "Reverted", MatchUrl = "http://x.example.net:28090/match", Seq = 3, LastSeen = new DateTime(2026, 11, 20, 12, 5, 0, DateTimeKind.Utc) };
        var row = Assert.Single(ClientMasterList.Merge(new[] { new List<ClientMasterList.Row> { b }, new List<ClientMasterList.Row> { a } }));
        Assert.Equal("Old desc", row.Name);
        Assert.Equal(new[] { "b" }, row.Aliases);
    }

    [Fact]
    public void Same_server_twice_on_one_master_counts_one_source()
    {
        var a = new ClientMasterList.Row { Id = "a", Name = "X", MatchUrl = "http://x.example.net:28090/match" };
        var row = Assert.Single(ClientMasterList.Merge(new[] { new List<ClientMasterList.Row> { a, a } }));
        Assert.Equal(1, row.Sources);
    }

    // ---- failures ---------------------------------------------------------------------------------------

    [Fact]
    public async Task One_master_down_others_answer_and_it_is_named()
    {
        var (l, m) = Three();
        m.Down.Add("m2.example.net");
        var r = await l.FetchAsync(default);
        Assert.True(r.Ok);
        Assert.Equal(2, r.Rows.Count);                          // Server A (from m1/m3) + Server B; the test box only lived on m2
        Assert.Contains("1 of 3", r.Message);
        Assert.False(r.Masters!.Single(x => x.Url.Contains("m2")).Ok);
    }

    [Fact]
    public async Task A_hanging_master_costs_three_seconds_not_more()
    {
        var (l, m) = Three();
        m.Slow.Add("m3.example.net");
        var sw = Stopwatch.StartNew();
        var r = await l.FetchAsync(default);
        sw.Stop();
        Assert.True(r.Ok);
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.5, 5.5);
        Assert.Contains("didn't answer in time", r.Masters!.Single(x => x.Url.Contains("m3")).Message);
    }

    [Fact]
    public async Task All_masters_down_shows_the_last_good_list_with_its_age()
    {
        var (l, m) = Three();
        Assert.Equal(3, (await l.FetchAsync(default)).Rows.Count);
        Assert.True(File.Exists(Path.Combine(_dir, "masterlist.cache.json")));
        m.Down.UnionWith(new[] { "m1.example.net", "m2.example.net", "m3.example.net" });
        var fresh = new ClientMasterList(_dir, m);              // no in-memory cache: a restart while all are down
        var r = await fresh.FetchAsync(default);
        Assert.False(r.Ok);
        Assert.True(r.Stale);
        Assert.Equal(3, r.Rows.Count);                          // never empty while a cache exists
        Assert.Contains("less than a minute ago", r.Message);
        Assert.Equal("NA", r.Rows.Single(x => x.Name.StartsWith("Server A")).RegionCode);
    }

    [Fact]
    public async Task Cache_age_is_reported_in_minutes_and_bad_cache_is_ignored()
    {
        var (l, m) = Three();
        await l.FetchAsync(default);
        var path = Path.Combine(_dir, "masterlist.cache.json");
        var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        j["savedAt"] = DateTime.UtcNow.AddMinutes(-17).ToString("O");
        File.WriteAllText(path, j.ToJsonString());
        m.Down.UnionWith(m.Lists.Keys);
        var r = await new ClientMasterList(_dir, m).FetchAsync(default);
        Assert.Contains("17 min ago", r.Message);
        File.WriteAllText(path, "{not json");
        var none = await new ClientMasterList(_dir, m).FetchAsync(default);
        Assert.Empty(none.Rows);
        Assert.False(none.Stale);
    }

    [Fact]
    public async Task Cache_from_masters_no_longer_configured_is_not_shown()
    {
        var (l, m) = Three();
        await l.FetchAsync(default);
        m.Lists["other.example.net"] = List();
        m.Down.Add("other.example.net");
        l.SetMasters(new[] { "https://other.example.net" });
        var r = await l.FetchAsync(default);
        Assert.Empty(r.Rows);
        Assert.False(r.Stale);
    }

    [Fact]
    public async Task Single_master_behaves_as_before()
    {
        var (_, m) = Three();
        var l = new ClientMasterList(_dir, m);
        l.SetUrl("https://m1.example.net");
        var r = await l.FetchAsync(default);
        Assert.True(r.Ok);
        Assert.Equal("", r.Message);
        Assert.Equal(2, r.Rows.Count);
        m.Down.Add("m1.example.net");
        var down = await new ClientMasterList(_dir, m).FetchAsync(default);
        Assert.True(down.Stale);
        Assert.StartsWith("Can't read the master server's list.", down.Message);
    }

    // ---- region on player rows --------------------------------------------------------------------------

    [Fact]
    public void Player_rows_keep_their_own_region_and_do_not_inherit_the_server()
    {
        var o = System.Text.Json.Nodes.JsonNode.Parse("{\"name\":\"Gale\",\"state\":\"idle\"}")!.AsObject();
        var fromEu = PlayerListClient.Clean(o, "eu");
        Assert.Equal("", fromEu.Region); // missing row region is no chip, not the server's EU
        Assert.Equal("EU", fromEu.Via);
        Assert.Equal("", PlayerListClient.Clean(o, "Mars").Region);
        Assert.Equal("", PlayerListClient.Clean(o).Region);
        var own = System.Text.Json.Nodes.JsonNode.Parse("{\"name\":\"Gale\",\"region\":\"JP\"}")!.AsObject();
        var jp = PlayerListClient.Clean(own, "EU");
        Assert.Equal("JP", jp.Region); // a remote player's own chosen region is kept
        Assert.Equal("EU", jp.Via);
        var none = System.Text.Json.Nodes.JsonNode.Parse("{\"name\":\"Gale\",\"region\":\"none\"}")!.AsObject();
        Assert.Equal("", PlayerListClient.Clean(none, "EU").Region);
        var auto = System.Text.Json.Nodes.JsonNode.Parse("{\"name\":\"Gale\",\"region\":\"auto\"}")!.AsObject();
        Assert.Equal("", PlayerListClient.Clean(auto, "EU").Region);
    }

    private sealed class Players(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task Remote_player_list_carries_the_region()
    {
        var c = new PlayerListClient(new Players("{\"region\":\"NA\",\"players\":[{\"name\":\"A\",\"region\":\"NA\"},{\"name\":\"B\"}]}"));
        var r = await c.FetchAsync("http://mm.example/match", default);
        Assert.Equal("NA", r.Region); // list-level region is still the server's
        Assert.Equal(2, r.Players.Count);
        Assert.Equal("NA", r.Players[0].Region); // A's own or already-resolved region is kept
        Assert.Equal("", r.Players[0].Via);
        Assert.Equal("", r.Players[1].Region); // B has no region: no chip, not inherited NA
        Assert.Equal("NA", r.Players[1].Via);
        var old = await new PlayerListClient(new Players("{\"players\":[{\"name\":\"A\"}]}")).FetchAsync("http://mm.example/match", default);
        Assert.Equal("", old.Region);
        Assert.Equal("", Assert.Single(old.Players).Region);
    }

    [Fact]
    public void Region_list_matches_the_page_script()
    {
        var js = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Web", "wwwroot", "app.js"));
        foreach (var r in RegionCodes.All) Assert.Contains($"{r.Code}: \"{r.Name}\"", js);
    }

    [Fact]
    public void Region_chips_have_a_color_per_code()
    {
        var css = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Web", "wwwroot", "app.css"));
        Assert.Contains("var(--rc,var(--accent", css);
        foreach (var r in RegionCodes.All) Assert.Contains(".rchip.r-" + r.Code.ToLowerInvariant() + "{", css);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer"))) d = d.Parent;
        return d!.FullName;
    }
}
