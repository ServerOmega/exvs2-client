using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-07] The Home "N of 4 players searching ..." lines, and keeping a cab that waits in practice between two searches shown as searching.</summary>
public class SearchingCountTests
{
    static PlayerRow P(string? name, string state, string? mode = null) => new(name, state, mode, "wired", "stable");
    static MatchmakerStatus Online() => new(MatchState.Online, "", 10, 4, DateTimeOffset.Now, 3, "1.0", 42);

    static ServerBrowserSummary.Totals Totals(params PlayerRow[] rows) =>
        ServerBrowserSummary.From(new[] { (Online(), (IReadOnlyList<PlayerRow>?)rows) });

    [Fact]
    public void Rotating_discovered_servers_does_not_keep_unbounded_search_history()
    {
        var hold = new SearchHold();
        var now = DateTimeOffset.UtcNow;
        hold.Apply("first", new[] { P("A", "searching") }, now);
        for (var i = 0; i < 1024; i++) hold.Apply("server-" + i, new[] { P("B", "searching") }, now);
        Assert.Equal("idle", Assert.Single(hold.Apply("first", new[] { P("A", "idle") }, now)).State);
        Assert.Equal("searching", Assert.Single(hold.Apply("server-1023", new[] { P("B", "idle") }, now)).State);
    }

    [Fact]
    public void Lines_use_the_plain_wording_for_each_mode_with_searchers()
    {
        var t = Totals(P("A", "searching", "mix-match"), P("B", "searching", "mix-match"), P("C", "searching", "free-mixed"),
            P("D", "searching", "class-solo"), P("E", "in_match", "mix-match"), P("F", "idle"));
        Assert.Equal(new[] { "3 of 4 players searching Mix Match", "1 of 4 players searching Class Match" }, ServerBrowserSummary.SearchingLines(t, false));
    }

    [Fact]
    public void A_paired_team_counts_as_two_humans_because_each_cab_is_a_row()
    {
        var t = Totals(P("TeamA", "searching", "class-team"), P("TeamB", "searching", "class-team"), P("Solo", "searching", "class-solo"));
        Assert.Equal(new[] { "3 of 4 players searching Class Match" }, ServerBrowserSummary.SearchingLines(t, false));
    }

    [Fact]
    public void One_on_one_event_line_shows_when_someone_searches_it_or_it_is_todays_event()
    {
        var some = Totals(P("A", "searching", "fes-1on1"));
        Assert.Equal(new[] { "1 of 2 players searching the 1-on-1 event" }, ServerBrowserSummary.SearchingLines(some, false));
        var withMix = Totals(P("A", "searching", "mix-match"));
        Assert.Equal(new[] { "1 of 4 players searching Mix Match" }, ServerBrowserSummary.SearchingLines(withMix, false));
        Assert.Equal(new[] { "1 of 4 players searching Mix Match", "0 of 2 players searching the 1-on-1 event" }, ServerBrowserSummary.SearchingLines(withMix, true));
    }

    [Fact]
    public void Counts_stop_at_the_number_that_starts_a_match()
    {
        var rows = Enumerable.Range(0, 6).Select(i => P("P" + i, "searching", "mix-match")).Concat(new[] { P("Q", "searching", "fes-1on1"), P("R", "searching", "fes-1on1"), P("S", "searching", "fes-1on1") }).ToArray();
        Assert.Equal(new[] { "4 of 4 players searching Mix Match", "2 of 2 players searching the 1-on-1 event" }, ServerBrowserSummary.SearchingLines(Totals(rows), false));
    }

    [Fact]
    public void Nobody_searching_says_so_in_one_line()
    {
        var t = Totals(P("A", "idle"), P("B", "in_match", "mix-match"));
        Assert.Equal(new[] { "No players are searching right now" }, ServerBrowserSummary.SearchingLines(t, true));
    }

    [Fact]
    public void Unknown_counts_show_nothing_at_all()
    {
        // no player list from any server (down, older matchmaker without a list, or none saved): no lines and no error text
        var down = new MatchmakerStatus(MatchState.Unreachable, "x", null, null, DateTimeOffset.Now);
        Assert.Empty(ServerBrowserSummary.SearchingLines(ServerBrowserSummary.From(new[] { (down, (IReadOnlyList<PlayerRow>?)new[] { P("A", "searching", "mix-match") }) }), true));
        Assert.Empty(ServerBrowserSummary.SearchingLines(ServerBrowserSummary.From(new[] { (Online(), (IReadOnlyList<PlayerRow>?)null) }), true));
        Assert.Empty(ServerBrowserSummary.SearchingLines(ServerBrowserSummary.From(Array.Empty<(MatchmakerStatus, IReadOnlyList<PlayerRow>?)>()), false));
    }

    [Fact]
    public void Counts_are_pooled_over_every_server_that_answered()
    {
        var t = ServerBrowserSummary.From(new[]
        {
            (Online(), (IReadOnlyList<PlayerRow>?)new[] { P("A", "searching", "mix-match"), P("B", "searching", "mix-match") }),
            (Online(), (IReadOnlyList<PlayerRow>?)new[] { P("C", "searching", "mix-match") }),
        });
        Assert.Equal(new[] { "3 of 4 players searching Mix Match" }, ServerBrowserSummary.SearchingLines(t, false));
    }

    [Fact]
    public void Lines_never_name_a_server_a_place_or_an_address_and_never_mention_the_secret_feature()
    {
        var all = string.Join(" ", ServerBrowserSummary.SearchingLines(Totals(P("A", "searching", "mix-match"), P("B", "searching", "class-solo"), P("C", "searching", "fes-1on1")), true)).ToLowerInvariant();
        Assert.DoesNotContain("server", all);
        Assert.DoesNotContain("http", all);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        var home = Encoding.UTF8.GetString(ClientWeb.Asset("home.html")!);
        Assert.Contains("id=\"h-searching\"", home);
        Assert.Contains("exvs2MountSearchLine", js);
    }

    // ---- waiting practice: searching rows stay "searching" between two searches ----

    [Fact]
    public void A_searching_row_that_goes_idle_stays_searching_for_the_grace_window_then_goes_idle()
    {
        var hold = new SearchHold();
        var t0 = DateTimeOffset.UtcNow;
        Assert.Equal("searching", hold.Apply("s", new[] { P("Amuro", "searching", "mix-match") }, t0)[0].State);
        var gap = hold.Apply("s", new[] { P("Amuro", "idle") }, t0.AddSeconds(40))[0];
        Assert.Equal("searching", gap.State);
        Assert.Equal("mix-match", gap.Mode);
        Assert.Equal("idle", hold.Apply("s", new[] { P("Amuro", "idle") }, t0.AddSeconds(SearchHold.GraceSeconds + 1))[0].State);
    }

    [Fact]
    public void The_grace_window_is_longer_than_the_gap_between_two_searches_plus_a_refresh()
    {
        Assert.True(SearchHold.GraceSeconds >= 45 + 15);
    }

    [Fact]
    public void A_cab_that_never_searched_stays_idle()
    {
        var hold = new SearchHold();
        var now = DateTimeOffset.UtcNow;
        Assert.Equal("idle", hold.Apply("s", new[] { P("Char", "idle") }, now)[0].State);
        Assert.Equal("idle", hold.Apply("s", new[] { P("Char", "idle") }, now.AddSeconds(5))[0].State);
        Assert.Equal("card_in", hold.Apply("s", new[] { P("Char", "card_in") }, now.AddSeconds(6))[0].State);
    }

    [Fact]
    public void Going_into_a_match_ends_the_hold()
    {
        var hold = new SearchHold();
        var now = DateTimeOffset.UtcNow;
        hold.Apply("s", new[] { P("Kai", "searching", "class-solo") }, now);
        Assert.Equal("in_match", hold.Apply("s", new[] { P("Kai", "in_match", "class-solo") }, now.AddSeconds(10))[0].State);
        Assert.Equal("idle", hold.Apply("s", new[] { P("Kai", "idle") }, now.AddSeconds(30))[0].State);
    }

    [Fact]
    public void The_hold_is_per_server_and_never_applied_to_a_name_that_appears_twice()
    {
        var hold = new SearchHold();
        var now = DateTimeOffset.UtcNow;
        hold.Apply("a", new[] { P("Sayla", "searching", "mix-match") }, now);
        Assert.Equal("idle", hold.Apply("b", new[] { P("Sayla", "idle") }, now.AddSeconds(5))[0].State);
        var two = hold.Apply("a", new[] { P("Sayla", "idle"), P("Sayla", "idle") }, now.AddSeconds(5));
        Assert.All(two, r => Assert.Equal("idle", r.State));
        Assert.Equal("idle", hold.Apply("a", new[] { P(null, "idle") }, now.AddSeconds(6))[0].State);
    }

    [Fact]
    public void A_profile_key_keeps_two_players_with_the_same_name_apart()
    {
        var hold = new SearchHold();
        var now = DateTimeOffset.UtcNow;
        hold.Apply("s", new[] { P("Same", "searching", "mix-match") with { ProfileKey = "key1" }, P("Same", "idle") with { ProfileKey = "key2" } }, now);
        var next = hold.Apply("s", new[] { P("Same", "idle") with { ProfileKey = "key1" }, P("Same", "idle") with { ProfileKey = "key2" } }, now.AddSeconds(10));
        Assert.Equal("searching", next[0].State);
        Assert.Equal("idle", next[1].State);
    }

    [Fact]
    public async Task The_player_list_client_holds_searching_across_two_fetches()
    {
        var replies = new Queue<string>(new[]
        {
            """{"players":[{"name":"ALPHA","state":"searching","mode":"mix-match","connection":"wired","quality":"stable"},{"name":"BRAVO","state":"idle","connection":"wired","quality":"stable"}]}""",
            """{"players":[{"name":"ALPHA","state":"idle","connection":"wired","quality":"stable"},{"name":"BRAVO","state":"idle","connection":"wired","quality":"stable"}]}""",
        });
        var client = new PlayerListClient(new Handler(() => replies.Dequeue()));
        await client.FetchAsync("http://mm.example.net:28090/match", CancellationToken.None);
        var second = await client.FetchAsync("http://mm.example.net:28090/match", CancellationToken.None);
        Assert.Equal("searching", second.Players.Single(p => p.Name == "ALPHA").State);
        Assert.Equal("mix-match", second.Players.Single(p => p.Name == "ALPHA").Mode);
        Assert.Equal("idle", second.Players.Single(p => p.Name == "BRAVO").State);
    }

    [Fact]
    public async Task Summary_endpoint_returns_plain_lines_and_nothing_when_counts_are_unknown()
    {
        await using var c = await TestClient.Start();
        c.Rt.Parity.Remote = new PlayerListClient(new Handler(() => """{"players":[]}"""));
        await c.Post("api/op/servers/add", new { matchUrl = "http://127.0.0.1:1/match", label = "Server A" });
        var j = JsonNode.Parse(await c.Http.GetStringAsync("api/op/servers/summary"))!;
        Assert.True(j["searchLines"] is JsonArray);
        Assert.Empty(j["searchLines"]!.AsArray());
        Assert.True(j["inOneOnOne"] is JsonValue);
    }

    private sealed class Handler(Func<string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body(), Encoding.UTF8, "application/json") });
    }
}
