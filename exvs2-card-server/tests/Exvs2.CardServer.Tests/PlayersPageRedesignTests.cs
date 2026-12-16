using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Players page redesign: activity words, custom rooms on the player list, public-room joins, the new
/// counters, and the Servers page folded into Players. Older matchmakers (none of the new fields) must look like before.</summary>
public sealed class PlayersPageRedesignTests
{
    private const string Url = "http://mm.example.net:28090/match";

    [Fact]
    public async Task New_fields_are_read_and_room_codes_or_private_details_never_come_through()
    {
        var body = """
        {"players":[
          {"name":"ALPHA","state":"searching","mode":"mix-match","connection":"wired","quality":"stable","waiting":true},
          {"name":"BRAVO","state":"idle","connection":"wired","quality":"stable","activity":"menu"},
          {"name":"CHARLIE","state":"in_match","mode":"tag-solo","connection":"wired","quality":"stable","activity":"menu",
           "room":{"kind":"public","id":42,"name":"Friday night","mode":"solo","members":3,"limit":8,"code":"ABCDEF","classMin":1,"classMax":4,"open":true}},
          {"name":"DELTA","state":"searching","mode":"tag-team","connection":"wired","quality":"stable","room":{"kind":"private","id":7,"name":"secret","code":"QWERTY"}},
          {"name":"ECHO","state":"idle","connection":"wired","quality":"stable","activity":"hacking"},
          {"name":"FOXTROT","state":"idle","connection":"wired","quality":"stable","activity":"training"}
        ],
        "publicRooms":[{"kind":"public","id":42,"name":"Friday night","mode":"solo","members":3,"limit":8,"code":"ABCDEF"},{"kind":"private","id":9},{"kind":"public","name":"no id"}],
        "inCustom":2,"atMenu":1}
        """;
        var r = await new PlayerListClient(new Reply(body)).FetchAsync(Url, default);
        var p = r.Players.ToDictionary(x => x.Name!);
        Assert.True(p["ALPHA"].Waiting);
        Assert.Equal("menu", p["BRAVO"].Activity);
        Assert.Null(p["CHARLIE"].Activity);                 // activity only on idle rows
        Assert.Equal("public", p["CHARLIE"].Room!.Kind);
        Assert.Equal(42, p["CHARLIE"].Room!.Id);
        Assert.Equal(new PlayerRoom("private"), p["DELTA"].Room);   // a private room is the kind only: no id, name or code
        Assert.Null(p["ECHO"].Activity);                     // unknown words are dropped
        Assert.Equal("training", p["FOXTROT"].Activity);
        Assert.Single(r.PublicRooms);                        // private and id-less rooms are never joinable
        Assert.Equal(2, r.InCustom);
        Assert.Equal(1, r.AtMenu);
        var json = System.Text.Json.JsonSerializer.Serialize(r, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.DoesNotContain("ABCDEF", json);
        Assert.DoesNotContain("QWERTY", json);
        Assert.DoesNotContain("secret", json);
    }

    [Fact]
    public async Task An_older_matchmaker_reply_reads_exactly_as_before()
    {
        var r = await new PlayerListClient(new Reply("""{"players":[{"name":"ALPHA","state":"idle","connection":"wired","quality":"stable"}]}""")).FetchAsync(Url, default);
        var a = r.Players.Single();
        Assert.Null(a.Activity); Assert.Null(a.Room); Assert.False(a.Waiting);
        Assert.Empty(r.PublicRooms);
        Assert.Null(r.InCustom); Assert.Null(r.AtMenu);
        var json = System.Text.Json.JsonSerializer.Serialize(a, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.DoesNotContain("activity", json); Assert.DoesNotContain("room", json); Assert.DoesNotContain("waiting", json);
    }

    [Fact]
    public void Search_hold_marks_waiting_and_a_main_menu_report_ends_it()
    {
        var hold = new SearchHold();
        var now = DateTimeOffset.UtcNow;
        PlayerRow P(string state, string? mode = null) => new("ALPHA", state, mode, "wired", "stable");
        hold.Apply("s", new[] { P("searching", "mix-match") }, now);
        var mid = hold.Apply("s", new[] { P("idle") with { Activity = "practice" } }, now.AddSeconds(20)).Single();
        Assert.Equal("searching", mid.State);
        Assert.True(mid.Waiting);
        var back = hold.Apply("s", new[] { P("idle") with { Activity = "menu" } }, now.AddSeconds(30)).Single();
        Assert.Equal("idle", back.State);
        hold.Apply("s", new[] { P("searching", "mix-match") }, now.AddSeconds(40));
        var trained = hold.Apply("s", new[] { P("idle") with { Activity = "training" } }, now.AddSeconds(50)).Single();
        Assert.Equal("idle", trained.State);
        Assert.Equal("training", trained.Activity);
        Assert.False(trained.Waiting);
    }

    [Fact]
    public void Own_training_replaces_a_dropped_activity_and_leaves_other_players_alone()
    {
        PlayerRow Row(string name, string state, string? activity = null, string? key = null) =>
            new(name, state, state == "searching" ? "mix-match" : null, "wired", "stable") { Activity = activity, ProfileKey = key, Waiting = state == "searching" };
        var own = new[] { Row("ANN", "card_in", "training", "abc") };
        var remote = new[]
        {
            Row("ANN", "idle", null, "abc"),
            Row("ANN", "searching", null, "abc"),
            Row("BOB", "idle", "offline", "def"),
            Row("CAL", "in_match", null, "ghi"),
        };
        var shown = TrainingList.Apply(remote, own, new HashSet<string>());
        Assert.Equal("training", shown[0].Activity);
        Assert.Equal("idle", shown[0].State);
        Assert.Equal("idle", shown[1].State);
        Assert.Equal("training", shown[1].Activity);
        Assert.False(shown[1].Waiting);
        Assert.Null(shown[1].Mode);
        Assert.Equal("offline", shown[2].Activity);
        Assert.Equal("in_match", shown[3].State);
        Assert.Null(shown[3].Activity);

        var stillSearching = TrainingList.Apply(remote, own, new HashSet<string> { "k:abc" });
        Assert.Equal("searching", stillSearching[1].State);
        Assert.True(stillSearching[1].Waiting);
    }

    [Fact]
    public void Players_page_shows_training_on_the_server_list_and_at_this_client()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("training: \"Training\"", js);
        Assert.Contains("p.state === \"idle\" || p.state === \"card_in\"", js);
    }

    [Theory]
    [InlineData("card_in", "menu")]
    [InlineData("vsm-on", "menu")]
    [InlineData("practice", "practice")]
    [InlineData("vsc", "offline")]
    [InlineData("vst", "training")]
    [InlineData("vsm", "offline")]
    [InlineData("stage", "offline")]
    [InlineData("other", null)]
    public void Card_activity_words(string kind, string? word) => Assert.Equal(word, CardActivityLog.WordOf(kind));

    [Fact]
    public void Card_activity_is_forgotten_after_an_hour_or_on_card_out()
    {
        var t = DateTimeOffset.UtcNow;
        var log = new CardActivityLog(() => t);
        log.Note(5, "card_in");
        Assert.Equal(("menu", 0), log.Of(5));
        t = t.AddMinutes(61);
        Assert.Equal((null, null), log.Of(5));
        log.Note(5, "practice"); log.Forget(5);
        Assert.Equal((null, null), log.Of(5));
    }

    [Fact]
    public void Summary_adds_custom_room_and_main_menu_counts_only_from_servers_that_report_them()
    {
        var on = new MatchmakerStatus(MatchState.Online, "", 4, 1, DateTimeOffset.Now, 0);
        var tot = ServerBrowserSummary.From(new (MatchmakerStatus, IReadOnlyList<PlayerRow>?, int?, int?)[]
            { (on, Array.Empty<PlayerRow>(), 2, 1), (on, Array.Empty<PlayerRow>(), null, null), (on, Array.Empty<PlayerRow>(), 3, 0) });
        Assert.Equal(5, tot.InCustom);
        Assert.Equal(1, tot.AtMenu);
        var old = ServerBrowserSummary.From(new[] { (on, (IReadOnlyList<PlayerRow>?)Array.Empty<PlayerRow>()) });
        Assert.Null(old.InCustom);
        Assert.Null(old.AtMenu);
    }

    [Fact]
    public async Task Joining_a_public_room_posts_its_id_and_an_older_matchmaker_says_unsupported()
    {
        var calls = new List<string>();
        var ok = new RoomRegistryClient(new HttpClient(new Rec(calls, HttpStatusCode.OK, """{"status":"Ok","room":{"roomId":42,"name":"Friday night","code":"ABCDEF","memberLimit":8}}""")), "http://mm.example.net:28090/tag", null, NullLogger.Instance);
        var r = await ok.JoinPublic(42, 1001, "ALPHA", default);
        Assert.True(r.Ok);
        Assert.Contains(calls, c => c.StartsWith("/tag/rooms/join-public ") && c.Contains("\"roomId\":42") && !c.Contains("code"));
        var old = new RoomRegistryClient(new HttpClient(new Rec(new(), HttpStatusCode.NotFound, "")), "http://mm.example.net:28090/tag", null, NullLogger.Instance);
        Assert.Equal(RoomStatus.Unsupported, (await old.JoinPublic(42, 1001, "ALPHA", default)).Status);
        var other = new RoomRegistryClient(new HttpClient(new Rec(new(), HttpStatusCode.OK, """{"status":"NotFound","message":"That room is on a server this one isn't linked with."}""")), "http://mm.example.net:28090/tag", null, NullLogger.Instance);
        var nf = await other.JoinPublic(42, 1001, "ALPHA", default);
        Assert.Equal(RoomStatus.NotFound, nf.Status);
        Assert.Equal("That room is on a server this one isn't linked with.", nf.Error);
    }

    [Fact]
    public async Task Old_servers_links_redirect_to_the_players_page()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        using var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = c.Http.BaseAddress };
        using var resp = await h.GetAsync("servers");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/players?from=servers", resp.Headers.Location!.OriginalString);
        var players = await c.Http.GetStringAsync("players");
        foreach (var tab in new[] { "players", "servers", "connection", "master" }) Assert.Contains($"data-tab=\"{tab}\"", players);
        Assert.Contains("data-plsub=\"server\"", players);
        Assert.Contains("data-plsub=\"here\"", players);
        Assert.Contains("id=\"srvrows\"", players);
        Assert.Contains("id=\"mlsec\"", players);
        Assert.DoesNotContain("<th>Badge</th>", players);
    }

    [Fact]
    public async Task Public_rooms_list_needs_a_card_or_the_operator_and_join_needs_a_card()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.CustomRooms = true;
        c.Rt.Parity.Remote = new PlayerListClient(new Reply("""{"players":[],"publicRooms":[{"kind":"public","id":42,"name":"Friday night","mode":"solo","members":3,"limit":8}]}"""));
        await c.Post("api/op/servers/add", new { matchUrl = "http://127.0.0.1:1/match", label = "Server A" });
        var j = JsonNode.Parse(await c.Http.GetStringAsync("api/rooms/public"))!;   // the test client is the operator
        var room = j["rooms"]!.AsArray().Single()!;
        Assert.Equal(42, room["roomId"]!.GetValue<long>());
        Assert.Equal("Server A", room["serverLabel"]!.GetValue<string>());
        Assert.Null(room["code"]);
        using var resp = await c.Http.PostAsync("api/card/rooms/join-public", new StringContent("""{"roomId":42}""", Encoding.UTF8, "application/json"));
        Assert.True(resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, resp.StatusCode.ToString());
    }

    [Fact]
    public void Matched_and_disconnected_players_highlight_the_whole_row_not_just_the_name()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("cls: \"pl-dropped-row\"", js);
        Assert.Contains("cls: \"pl-matched-row\"", js);
        Assert.Contains("cls: \"pl-connecting-row\"", js);
        Assert.DoesNotContain("\" pl-matched\"", js);   // no name-only box any more
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        Assert.Contains("#here tr.pl-matched-row, #here tr.pl-connecting-row, #here tr.pl-dropped-row { --pl-c: var(--accent); outline: 2px solid var(--pl-c)", css);
        Assert.Contains("#pltbl tr.pl-connecting-row, #here tr.pl-connecting-row { --pl-c: var(--warn); }", css);
        Assert.Contains("#pltbl tr.pl-dropped-row, #here tr.pl-dropped-row { --pl-c: var(--bad); }", css);
        Assert.Contains("prefers-reduced-motion", css);
        Assert.DoesNotContain(".plname.pl-matched", css);
    }

    [Fact]
    public void Players_in_your_room_are_listed_first_in_both_views_after_filtering()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        // matchmaking-server view: filter first, then room players on top
        Assert.Contains("const shown = plRoomFirst(on.size ? rows.filter(x => [...on].some(f => f === \"myroom\" ? plInMyRoom(x.p, myRoom) : plMatches(x.p, f))) : rows, x => !!seatOf(x.p));", js);
        // At this Client view
        Assert.Contains("plRoomFirst(rows, p => !!seatOf(p)).map(p => hereItem(p, r.labels))", js);
    }

    [Fact]
    public void Room_first_sort_is_stable_within_each_group()
    {
        var node = FindNode();
        if (node is null) return;
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        int a = js.IndexOf("// plRoomFirst:begin", StringComparison.Ordinal), b = js.IndexOf("// plRoomFirst:end", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-roomfirst-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "t.js");
            File.WriteAllText(f, js[a..b] + """

                const rows = ["Amuro","Char","Kamille","Sayla","Judau","Bright"].map(n => ({ n }));
                const room = new Set(["Sayla","Char"]);
                const once = plRoomFirst(rows, x => room.has(x.n)).map(x => x.n).join(",");
                const twice = plRoomFirst(plRoomFirst(rows, x => room.has(x.n)), x => room.has(x.n)).map(x => x.n).join(",");
                const none = plRoomFirst(rows, () => false).map(x => x.n).join(",");
                console.log(once); console.log(twice); console.log(none); console.log(plRoomFirst(null, () => true).length);
                """);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(f);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("Char,Sayla,Amuro,Kamille,Judau,Bright", lines[0]);
            Assert.Equal(lines[0], lines[1]);
            Assert.Equal("Amuro,Char,Kamille,Sayla,Judau,Bright", lines[2]);
            Assert.Equal("0", lines[3]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    [Fact]
    public void Heading_and_tab_title_say_Players_and_Servers_but_the_nav_stays_short()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        Assert.Contains("<title>Players and Servers · EXVS2 Client</title>", html);
        Assert.Contains("<h1>Players and Servers</h1>", html);
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("[\"/players\", \"Players\", false, \"playersrv\"]", app);
    }

    [Fact]
    public void Connection_bars_show_once_per_row_in_the_Connection_column_with_the_cab_to_cab_ping()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        // the site-wide name decorator added a second set of bars and the wired/Wi-Fi icon under each name
        Assert.DoesNotContain("exvs2DecorateNames?.($(\"#remote\"))", js);
        Assert.DoesNotContain("exvs2DecorateNames?.($(\"#here\"))", js);
        Assert.Contains("const connCell = (p, seat) => {", js);
        Assert.Contains("const td = el(\"td\", { \"data-label\": \"Connection\" }, badges(p));", js);
        Assert.Contains("() => connCell(p, seat)],\n      ...flairParts(p, labels),", js);
        int a = js.IndexOf("const nameCell = (p, seat) => {", StringComparison.Ordinal), b = js.IndexOf("const connCell", StringComparison.Ordinal);
        Assert.True(a > 0 && b > a);
        Assert.DoesNotContain("cab to cab", js[a..b]);     // the ping moved out of the name cell
        Assert.DoesNotContain("badges(", js[a..b]);
    }

    [Fact]
    public void Nav_icon_for_the_combined_page_is_our_own_svg()
    {
        var skins = Encoding.UTF8.GetString(ClientWeb.Asset("skins.js")!);
        Assert.Contains("playersrv: \"<circle", skins);
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("[\"/players\", \"Players\", false, \"playersrv\"]", app);
        Assert.Contains("\"/servers\": \"/players\"", app);
    }

    private sealed class Reply(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class Rec(List<string> calls, HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            calls.Add(r.RequestUri!.AbsolutePath + " " + (r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
