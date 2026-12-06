using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 combined board] The "All servers" community board and the Community / This Client tabs.</summary>
[Collection("MasterHandler")]
public class CombinedBoardTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    static CombinedBoards.Listed A(string name, string match, string? https = null) => new(name, match, https);


    static string QueryBoard(Uri uri)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = part.IndexOf('=');
            if (i > 0 && part[..i].Equals("board", StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(i + 1)..]);
        }
        return "";
    }


    /// <summary>Answers public /leaderboard/data for one or more listed matchmakers. Optional per-host status or rows.</summary>
    sealed class StubBoards : HttpMessageHandler
    {
        public int Calls;
        public readonly List<string> Paths = new();
        public HttpStatusCode Status = HttpStatusCode.OK;
        public bool Throw;
        public Dictionary<string, HttpStatusCode> StatusByHost = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> RowsByHost = new(StringComparer.OrdinalIgnoreCase);
        public string DefaultRows = "[{\"rank\":1,\"name\":\"Amuro\",\"hidden\":false,\"classId\":3,\"grade\":2,\"rate\":1600.04,\"wins\":40,\"losses\":10,\"matches\":50,\"winRate\":80,\"topSuitId\":326,\"key\":\"deadbeef\"}]";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            lock (Paths) Paths.Add(uri.PathAndQuery);
            if (Throw) throw new HttpRequestException("down");
            var host = uri.Host;
            var status = StatusByHost.TryGetValue(host, out var s) ? s : Status;
            if (status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
            if (!uri.AbsolutePath.Equals("/leaderboard/data", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            var board = QueryBoard(uri);
            var rows = RowsByHost.TryGetValue(host, out var r) ? r : DefaultRows;
            var body = "{\"board\":\"" + board + "\",\"minMatches\":5,\"ranked\":1,\"rows\":" + rows
                + ",\"showProvisional\":false,\"provisionalCount\":0,\"provisional\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public void Board_origin_comes_from_the_match_or_tag_url_and_prefers_https()
    {
        Assert.Equal("https://mm.example.net:28443", CombinedBoards.BoardOrigin("http://mm.example.net:28080/match", "https://mm.example.net:28443/match"));
        Assert.Equal("http://mm.example.net:28080", CombinedBoards.BoardOrigin("http://mm.example.net:28080/match"));
        Assert.Equal("https://mm.example.net:28443", CombinedBoards.BoardOrigin("https://mm.example.net:28443/tag"));
        Assert.Null(CombinedBoards.BoardOrigin("not-a-url"));
        Assert.Null(CombinedBoards.BoardOrigin(""));
    }

    [Fact]
    public async Task No_listed_servers_is_one_plain_line_and_asks_nobody()
    {
        var h = new StubBoards();
        using var cb = new CombinedBoards(h);
        var r = await cb.Fetch(Array.Empty<CombinedBoards.Listed>());
        Assert.False(r.Available);
        Assert.Equal("No server list is set up, so there is no combined board.", r.Reason);
        Assert.Equal(0, h.Calls);
    }

    [Fact]
    public async Task Rows_are_merged_and_re_ranked_once_per_server_and_no_id_or_address_is_kept()
    {
        var h = new StubBoards
        {
            RowsByHost =
            {
                ["west.example.net"] = "[{\"rank\":1,\"name\":\"Amuro\",\"hidden\":false,\"classId\":2,\"grade\":5,\"rate\":1580,\"wins\":59,\"losses\":3,\"matches\":62,\"winRate\":95.2,\"topSuitId\":1}]",
                ["east.example.net"] = "[{\"rank\":1,\"name\":\"Amuro\",\"hidden\":false,\"classId\":1,\"grade\":4,\"rate\":1500,\"wins\":16,\"losses\":41,\"matches\":57,\"winRate\":28.1,\"topSuitId\":2},{\"rank\":2,\"name\":\"\",\"hidden\":true,\"classId\":1,\"grade\":5,\"rate\":1480,\"wins\":8,\"losses\":8,\"matches\":16,\"winRate\":50}]",
            },
        };
        using var cb = new CombinedBoards(h);
        var r = await cb.Fetch(new[]
        {
            A("West", "http://west.example.net/match"),
            A("East", "https://east.example.net/match"),
        });
        Assert.True(r.Available);
        Assert.Equal("", r.Note);
        Assert.Equal(2, r.Servers.Listed);
        Assert.Equal(2, r.Servers.Answered);
        var solo = r.Pages.Single(p => p.Board == "class-solo").Rows;
        Assert.Equal(3, solo.Count);
        Assert.Equal("Amuro", solo[0].Name);
        Assert.Equal("West", solo[0].Server);
        Assert.Equal(1, solo[0].Rank);
        Assert.Equal("Amuro", solo[1].Name);
        Assert.Equal("East", solo[1].Server);
        Assert.Equal(2, solo[1].Rank);
        Assert.True(solo[2].Hidden);
        Assert.Null(solo[2].Name);
        Assert.Equal("East", solo[2].Server);
        var json = JsonSerializer.Serialize(r, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ToLowerInvariant();
        Assert.DoesNotContain("deadbeef", json);
        Assert.DoesNotContain("west.example.net", json);
        Assert.DoesNotContain("east.example.net", json);
        Assert.DoesNotContain("http", json);
        Assert.All(h.Paths, p => Assert.StartsWith("/leaderboard/data?", p));
    }

    [Fact]
    public async Task Hostile_numbers_and_names_are_cleaned()
    {
        var h = new StubBoards
        {
            DefaultRows = "[{\"rank\":-4,\"name\":\"" + new string('N', 300) + "\",\"classId\":99,\"grade\":99,\"rate\":9e9,\"wins\":4000000000,\"losses\":4000000000,\"topSuitId\":4000000000}]",
        };
        using var cb = new CombinedBoards(h);
        var r = await cb.Fetch(new[] { A("North", "http://north.example.net/match") });
        Assert.True(r.Available);
        var row = r.Pages[0].Rows[0];
        Assert.Equal(CombinedBoards.MaxNameChars, row.Name!.Length);
        Assert.Equal(0u, row.ClassId); Assert.Equal(0u, row.Grade);
        Assert.Equal(100_000f, row.Rate);
        Assert.Equal(20_000_000u, row.Matches);
        Assert.Equal(0u, row.TopSuitId);
        Assert.Equal("North", row.Server);
    }

    [Fact]
    public async Task A_silent_server_is_skipped_and_named_in_the_note()
    {
        var h = new StubBoards { StatusByHost = { ["down.example.net"] = HttpStatusCode.NotFound } };
        using var cb = new CombinedBoards(h);
        var r = await cb.Fetch(new[]
        {
            A("West", "http://west.example.net/match"),
            A("Down", "http://down.example.net/match"),
        });
        Assert.True(r.Available);
        Assert.Equal(2, r.Servers.Listed);
        Assert.Equal(1, r.Servers.Answered);
        Assert.Equal(new[] { "Down" }, r.Servers.Skipped.ToArray());
        Assert.Equal("1 of 2 servers answered. Skipped: Down.", r.Note);
        Assert.All(r.Pages[0].Rows, row => Assert.Equal("West", row.Server));
    }

    [Fact]
    public async Task When_every_listed_server_is_silent_the_board_is_unavailable()
    {
        using var cb = new CombinedBoards(new StubBoards { Status = HttpStatusCode.NotFound });
        var r = await cb.Fetch(new[] { A("West", "http://west.example.net/match") });
        Assert.False(r.Available);
        Assert.Equal("None of the listed servers returned a community board.", r.Reason);
    }

    [Fact]
    public async Task A_down_server_is_skipped_like_a_missing_board()
    {
        var h = new StubBoards { Throw = true };
        using var cb = new CombinedBoards(h);
        var r = await cb.Fetch(new[] { A("West", "http://west.example.net/match") });
        Assert.False(r.Available);
        Assert.Equal("None of the listed servers returned a community board.", r.Reason);
    }

    [Fact]
    public async Task A_good_answer_is_cached_for_a_minute_and_a_bad_one_is_not()
    {
        var h = new StubBoards();
        var now = new DateTime(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);
        using var cb = new CombinedBoards(h) { UtcNow = () => now };
        var servers = new[] { A("West", "http://west.example.net/match") };
        await cb.Fetch(servers);
        var first = h.Calls;
        await cb.Fetch(servers);
        Assert.Equal(first, h.Calls);
        now = now.AddSeconds(61);
        await cb.Fetch(servers);
        Assert.Equal(first * 2, h.Calls);

        var bad = new StubBoards { Status = HttpStatusCode.NotFound };
        using var cb2 = new CombinedBoards(bad);
        await cb2.Fetch(servers); var n = bad.Calls;
        await cb2.Fetch(servers);
        Assert.True(bad.Calls > n);
    }

    [Fact]
    public async Task Duplicate_addresses_and_a_blank_name_are_ignored()
    {
        var h = new StubBoards();
        using var cb = new CombinedBoards(h);
        var r = await cb.Fetch(new[]
        {
            A("West", "http://west.example.net/match"),
            A("West HTTPS", "http://west.example.net/match", "https://west.example.net/match"),
            A("", "http://other.example.net/match"),
        });
        Assert.True(r.Available);
        Assert.Equal(1, r.Servers.Listed);
        Assert.Equal(1, r.Servers.Answered);
    }

    sealed class MasterAndBoards : HttpMessageHandler
    {
        public int BoardCalls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("/api/v1/servers", StringComparison.OrdinalIgnoreCase))
            {
                const string body = """{"service":"exvs2-master","servers":[{"id":"w","name":"West","matchUrl":"http://west.example.net/match"},{"id":"e","name":"East","matchUrl":"http://east.example.net/match"}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
            Interlocked.Increment(ref BoardCalls);
            var name = uri.Host.StartsWith("west") ? "W-pilot" : "E-pilot";
            var board = QueryBoard(uri);
            var rows = "[{\"rank\":1,\"name\":\"" + name + "\",\"hidden\":false,\"classId\":1,\"grade\":5,\"rate\":1510,\"wins\":6,\"losses\":0,\"matches\":6,\"winRate\":100}]";
            var body2 = "{\"board\":\"" + board + "\",\"minMatches\":5,\"ranked\":1,\"rows\":" + rows + ",\"showProvisional\":false,\"provisionalCount\":0,\"provisional\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body2, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task The_page_api_combines_every_listed_matchmaker_even_with_no_matchmaker_set()
    {
        var h = new MasterAndBoards();
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start(dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "master_list.json"), "{\"url\":\"https://master.example.net\"}");
            });
            c.Rt.Settings.SetupComplete = true;
            var json = await c.Get("api/leaderboards");
            var combined = json["combined"]!;
            Assert.True(combined["available"]!.GetValue<bool>(), combined["reason"]?.GetValue<string>() ?? "(no reason)");
            Assert.Equal(3, combined["boards"]!.AsArray().Count);
            Assert.Equal(2, combined["listed"]!.GetValue<int>());
            Assert.Equal(2, combined["answered"]!.GetValue<int>());
            Assert.True(h.BoardCalls > 0);
            var solo = combined["boards"]!.AsArray().First(b => b!["board"]!.GetValue<string>() == "class-solo")!;
            var names = solo["rows"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()).OrderBy(x => x).ToArray();
            Assert.Equal(new[] { "E-pilot", "W-pilot" }, names);
            var servers = solo["rows"]!.AsArray().Select(r => r!["server"]!.GetValue<string>()).OrderBy(x => x).ToArray();
            Assert.Equal(new[] { "East", "West" }, servers);
            Assert.Equal(ClientLeaderboards.ConfirmedOnly, json["communityRule"]!.GetValue<string>());
            var mmLabel = json["matchmaker"] is System.Text.Json.Nodes.JsonValue v ? v.GetValue<string?>() : null;
            Assert.True(string.IsNullOrWhiteSpace(mmLabel) || !mmLabel.Contains("://", StringComparison.Ordinal), mmLabel);
            foreach (var b in json["community"]!.AsArray()) Assert.False(b!["available"]!.GetValue<bool>());
            var raw = json.ToJsonString().ToLowerInvariant();
            Assert.DoesNotContain("west.example.net", raw);
            Assert.DoesNotContain("east.example.net", raw);
        }
        finally { ClientLeaderboards.MasterHandler = null; }
    }

    [Fact]
    public async Task Without_a_master_list_the_page_api_says_so_in_one_line()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var json = await c.Get("api/leaderboards");
        Assert.False(json["combined"]!["available"]!.GetValue<bool>());
        Assert.Equal("No server list is set up, so there is no combined board.", json["combined"]!["reason"]!.GetValue<string>());
    }

    [Fact]
    public void Community_is_the_first_and_default_tab_and_This_Client_has_its_own()
    {
        var html = Asset("leaderboard.html");
        var tabs = html[html.IndexOf("id=\"lbtabs\"", StringComparison.Ordinal)..];
        tabs = tabs[..tabs.IndexOf("</div>", StringComparison.Ordinal)];
        Assert.True(tabs.IndexOf("data-tab=\"community\"", StringComparison.Ordinal) < tabs.IndexOf("data-tab=\"client\"", StringComparison.Ordinal));
        Assert.Contains("class=\"tab on\" role=\"tab\" data-tab=\"community\"", tabs);
        Assert.Contains("class=\"tab\" role=\"tab\" data-tab=\"client\"", tabs);
        var client = html.IndexOf("data-lbtab=\"client\"", StringComparison.Ordinal);
        var community = html.IndexOf("data-lbtab=\"community\"", StringComparison.Ordinal);
        Assert.True(client > 0 && community > client);
        Assert.Contains("data-lbtab=\"client\" hidden", html);
        Assert.DoesNotContain("data-lbtab=\"community\" hidden", html);
        Assert.True(html.IndexOf("id=\"levelrows\"", StringComparison.Ordinal) > client && html.IndexOf("id=\"levelrows\"", StringComparison.Ordinal) < community);
        var js = Asset("leaderboard.js");
        Assert.Contains("hashTabs(\"lbtabs\", \"lbtab\"", js);
        Assert.Contains("\"community\");", js);
        Assert.Contains("\"this-client\": \"client\"", js);
        Assert.Contains("extra.lb_confirmed_only", js);
        Assert.Contains("communityRule", js);
    }

    [Fact]
    public void The_page_opens_on_All_servers_and_a_narrow_row_keeps_its_class_on_one_line()
    {
        var js = Asset("leaderboard.js");
        // the first source is the one shown, and "All servers" is first whenever the master offers it
        Assert.Contains("const src = { cur: sources[0] };", js);
        Assert.Contains("const srvSel = el(\"select\"", js);
        Assert.True(js.IndexOf("...sources.map(x => el(\"option\"", StringComparison.Ordinal) > 0);
        Assert.DoesNotContain("srvSel.value =", js);
        // the "N of M servers answered" note goes on the merged board's hint too, not only the per-server fallback's
        Assert.Contains("hint.textContent = base + (cmb.note ? \" \" + cmb.note : \"\")", js);   // nothing moves the picker off the first source on load
        var css = Asset("app.css");
        var narrow = css[css.IndexOf("@media (max-width:799px){.lbx-head{display:none}", StringComparison.Ordinal)..];
        narrow = narrow[..narrow.IndexOf('\n')];
        Assert.Contains(".lbx-row{grid-template-columns:repeat(4,minmax(0,1fr))", narrow);
        Assert.Contains(".lbx-cls{grid-column:1/-1}", narrow);
    }

    [Fact]
    public void The_server_picker_offers_All_servers_first_and_shows_no_address()
    {
        var js = Asset("leaderboard.js");
        Assert.Contains("id: \"all\"", js);
        Assert.Contains("extra.lb_all_servers", js);
        Assert.Contains("\"aria-label\": \"Server\"", js);
        Assert.True(js.IndexOf("id: \"all\"", StringComparison.Ordinal) < js.IndexOf("id: \"server\"", StringComparison.Ordinal));
        Assert.Contains("!/:\\/\\//.test(data.matchmaker)", js);
        Assert.Contains("sources.length > 1", js);
        Assert.Contains("lbx-srv", js);
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            foreach (var k in new[] { "extra.lb_tab_community", "extra.lb_all_servers", "extra.lb_this_server", "extra.lb_all_hint", "extra.lb_confirmed_only" })
                Assert.True(t.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v), $"{loc}: {k}");
        }
    }

    [Fact]
    public void The_word_that_must_never_appear_is_not_in_the_new_files()
    {
        var banned = "roll" + "back";
        foreach (var n in new[] { "leaderboard.js", "leaderboard.html" }) Assert.DoesNotContain(banned, Asset(n), StringComparison.OrdinalIgnoreCase);
        var cs = File.ReadAllText(Path.Combine(Root(), "src", "Exvs2.CardServer.Core", "Matchmaking", "CombinedBoards.cs"));
        Assert.DoesNotContain(banned, cs, StringComparison.OrdinalIgnoreCase);
        var web = File.ReadAllText(Path.Combine(Root(), "src", "Exvs2.CardServer", "Web", "ClientLeaderboards.cs"));
        Assert.DoesNotContain(banned, web, StringComparison.OrdinalIgnoreCase);
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer.Core"))) d = d.Parent;
        return d!.FullName;
    }
}
