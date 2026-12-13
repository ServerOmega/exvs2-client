using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Threshold = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] Players page: the class and grade a card reports (the grade is worked out from the rate, like the leaderboards,
/// because the cabs store none), the player level, and the page's cheaper refresh. Synthetic bands and fake cards only.</summary>
public sealed class PlayersGradeLevelTests
{
    // Synthetic bands, NOT the arcade's numbers: solo Ace grade 4 = 1500..1599, grade 3 = 1600..1699; team Valiant grade 7 = 1000..1099.
    private static readonly Threshold[] Bands =
    [
        new() { TeamType = 0, ClassId = 3, GradeId = 4, MinRate = 1500, MaxRate = 1599 },
        new() { TeamType = 0, ClassId = 3, GradeId = 3, MinRate = 1600, MaxRate = 1699 },
        new() { TeamType = 1, ClassId = 2, GradeId = 7, MinRate = 1000, MaxRate = 1099 },
        new() { TeamType = 1, ClassId = 3, GradeId = 6, MinRate = 1400, MaxRate = 1499 },
    ];

    private static CardRecord Card()
    {
        var c = new CardRecord { Uid = "fake-uid", Key = new byte[16], PilotId = 1000001, Name = "ANN" };
        c.Profile.ClassIdSolo = 3; c.Profile.RateSolo = 1550; c.Profile.GradeSolo = 0;   // what a cab leaves on the card: a grade of 0
        return c;
    }

    [Fact]
    public void A_card_with_no_stored_grade_shows_the_grade_its_rate_gives_like_the_leaderboards()
    {
        var c = Card();
        Assert.Equal(new CardFlair(0, 0, 3, 0), CardFlair.From(c));            // before: no grade could ever show
        Assert.Equal(new CardFlair(0, 0, 3, 4), CardFlair.From(c, Bands));
        c.Profile.RateSolo = 1650;
        Assert.Equal(3u, CardFlair.From(c, Bands).Grade);
        c.Profile.GradeSolo = 2;                                                 // a grade the cab did report wins
        Assert.Equal(2u, CardFlair.From(c, Bands).Grade);
        // the same number the leaderboards use
        Assert.Equal(ClassRank.Shown(2, Bands, false, 3, 1650), CardFlair.From(c, Bands).Grade);
    }

    [Fact]
    public void The_better_of_the_solo_and_team_boards_is_shown_and_the_other_one_rides_along()
    {
        var c = Card();                                    // solo Ace (3), grade 4 from the rate
        c.Profile.ClassIdTeam = 2; c.Profile.RateTeam = 1050;
        var (fl, more) = CardFlair.FromWithMore(c, Bands);
        Assert.Equal((3u, 4u), (fl.ClassId, fl.Grade));
        Assert.Equal((2u, 7u), (more.AltClassId, more.AltGrade));

        // a team-only player: the solo board never left Pilot, the team board is Ace: Ace shows (before, it read Pilot for good)
        var t = Card();
        t.Profile.ClassIdSolo = 1; t.Profile.RateSolo = 1500;
        t.Profile.ClassIdTeam = 3; t.Profile.RateTeam = 1450;
        var (tf, tm) = CardFlair.FromWithMore(t, Bands);
        Assert.Equal((3u, 6u), (tf.ClassId, tf.Grade));
        Assert.Equal((1u, 0u), (tm.AltClassId, tm.AltGrade));

        // same class on both boards: the better grade, solo on a tie
        var s = Card();
        s.Profile.ClassIdTeam = 3; s.Profile.RateTeam = 1450;       // team grade 6 vs solo grade 4: solo is better (4 < 6)
        Assert.Equal(4u, CardFlair.From(s, Bands).Grade);
        s.Profile.RateSolo = 1450;                                    // solo has no band now: 0 loses to team's 6
        Assert.Equal(0u, ClassRank.GradeFromRate(Bands, false, 3, 1450));
        Assert.Equal(6u, CardFlair.From(s, Bands).Grade);
    }

    [Fact]
    public void Player_level_comes_from_the_card_and_out_of_range_is_blank()
    {
        var c = Card();
        c.Profile.PlayerLevelId = 42;
        Assert.Equal(42u, CardFlair.FromWithMore(c, Bands).More.Level);
        c.Profile.PlayerLevelId = 70_000;
        Assert.Equal(0u, CardFlair.FromWithMore(c, Bands).More.Level);
        Assert.Equal(CardFlair.More.None, CardFlair.FromWithMore(null).More);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.Content is not null) Body = await r.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Presence_sends_level_and_the_other_board_and_nothing_for_a_hidden_player()
    {
        var h = new Capture();
        var pl = new PlayerListClient(h);
        Assert.True(await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", false, "wired", "stable", 3,
            Grade: 4) { Level = 42, AltClassId = 2, AltGrade = 7 }, default));
        var b = JsonNode.Parse(h.Body!)!;
        Assert.Equal((42u, 2u, 7u), (b["level"]!.GetValue<uint>(), b["altClassId"]!.GetValue<uint>(), b["altGrade"]!.GetValue<uint>()));

        await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", true, "wired", "stable", 3,
            Grade: 4) { Level = 42, AltClassId = 2, AltGrade = 7 }, default);
        var hid = JsonNode.Parse(h.Body!)!;
        Assert.Equal((0u, 0u, 0u), (hid["level"]!.GetValue<uint>(), hid["altClassId"]!.GetValue<uint>(), hid["altGrade"]!.GetValue<uint>()));

        // out of range is blanked on the way out; a grade needs its class
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", false, "wired", "stable", 3) { Level = 70_000, AltClassId = 0, AltGrade = 5 }, default);
        var odd = JsonNode.Parse(h.Body!)!;
        Assert.Equal((0u, 0u, 0u), (odd["level"]!.GetValue<uint>(), odd["altClassId"]!.GetValue<uint>(), odd["altGrade"]!.GetValue<uint>()));
    }

    [Fact]
    public async Task A_cards_presence_carries_the_grade_from_its_rate_and_its_level_unless_the_card_hides_the_level()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        c.Rt.Parity.GradeTableOverride = () => Bands;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(71));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        c.Rt.Server!.Context.Cards.Update(id, x =>
        {
            x.Profile.ClassIdSolo = 3; x.Profile.RateSolo = 1550; x.Profile.GradeSolo = 0;
            x.Profile.ClassIdTeam = 2; x.Profile.RateTeam = 1050; x.Profile.GradeTeam = 0;
            x.Profile.PlayerLevelId = 42; x.User.OpenPlayerLevel = true;
            return true;
        });
        JsonNode Last() => JsonNode.Parse(mm.Snapshot().Last(x => x.Path == "/tag/presence" && JsonNode.Parse(x.Body)!["leave"] is null).Body)!;

        await c.Rt.Parity.SendAsync(new[] { id }, default);
        var b = Last();
        Assert.Equal((3u, 4u, 42u), (b["classId"]!.GetValue<uint>(), b["grade"]!.GetValue<uint>(), b["level"]!.GetValue<uint>()));
        Assert.Equal((2u, 7u), (b["altClassId"]!.GetValue<uint>(), b["altGrade"]!.GetValue<uint>()));
        // the profile (page and the summary sent with presence) shows the same grades
        var profile = Exvs2.CardServer.Core.Stats.PlayerProfiles.For(c.Rt.Server!.Context.Db).Build(id)!;
        Assert.Equal((3u, 4u), (profile.Solo!.ClassId, profile.Solo.Grade));
        Assert.Equal((2u, 7u), (profile.Team!.ClassId, profile.Team.Grade));
        // this Client's own list shows the same grade and level
        var here = c.Rt.Parity.HereRows().Single();
        Assert.Equal((3u, 4u, 42u), (here.ClassId, here.Grade, here.Level));

        // the game's own "Show player level" setting off: others get no level
        c.Rt.Server!.Context.Cards.Update(id, x => { x.User.OpenPlayerLevel = false; return true; });
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        Assert.Equal(0u, Last()["level"]!.GetValue<uint>());
        Assert.Equal(4u, Last()["grade"]!.GetValue<uint>());
    }

    [Fact]
    public async Task A_matchmaker_row_reads_level_and_an_older_one_reads_none()
    {
        var h = new ReplyHandler("""{"players":[{"name":"A","state":"idle","classId":3,"grade":4,"level":45},{"name":"B","state":"idle","level":70000},{"name":"C","state":"idle","level":-3},{"name":"D","state":"idle"}]}""");
        var r = await new PlayerListClient(h).FetchAsync("http://mm.example:28090/match", default);
        Assert.Equal(new uint[] { 45, 0, 0, 0 }, r.Players.Select(p => p.Level).ToArray());
        var json = JsonSerializer.Serialize(r.Players, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "\"level\":"));   // blank is left out
    }

    private sealed class ReplyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    // ---- the keyed table and the debounce, run in node on a tiny fake DOM ----
    private static string? NodeExe()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    private static string RunNode(string script)
    {
        var node = NodeExe()!;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-plkeyed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "t.js");
            File.WriteAllText(f, script);
            var psi = new System.Diagnostics.ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(f);
            using var p = System.Diagnostics.Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            return o.Replace("\r", "");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static string Region(string js, string name)
    {
        int a = js.IndexOf("// " + name + ":begin", StringComparison.Ordinal), b = js.IndexOf("// " + name + ":end", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a, name);
        return js[a..b];
    }

    [Fact]
    public void Keyed_table_only_rebuilds_the_cells_that_changed_and_keeps_row_elements()
    {
        if (NodeExe() is null) return;
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        var o = RunNode(Region(js, "plKeyedTable") + """

            let muts = 0;
            const detach = n => { if (n.parent) { n.parent.kids.splice(n.parent.kids.indexOf(n), 1); n.parent = null; muts++; } };
            class N {
                constructor(tag) { this.tag = tag; this.kids = []; this.parent = null; this.attrs = {}; this.className = ""; }
                get firstChild() { return this.kids[0] || null; }
                get nextSibling() { return this.parent ? this.parent.kids[this.parent.kids.indexOf(this) + 1] || null : null; }
                append(...c) { for (const x of c) { detach(x); x.parent = this; this.kids.push(x); muts++; } }
                insertBefore(n, ref) { detach(n); n.parent = this; const i = ref ? this.kids.indexOf(ref) : this.kids.length; this.kids.splice(i, 0, n); muts++; return n; }
                remove() { detach(this); }
                replaceWith(n) { const p = this.parent; detach(n); p.kids.splice(p.kids.indexOf(this), 1, n); n.parent = p; this.parent = null; muts++; }
                setAttribute(k, v) { this.attrs[k] = v; muts++; }
                removeAttribute(k) { delete this.attrs[k]; muts++; }
            }
            const document = { createElement: t => new N(t) };
            const built = [];
            const item = (key, a, b, cls) => ({ key, cls, cells: [[a, () => { built.push(key + ":a"); const t = new N("td"); t.v = a; return t; }], [b, () => { built.push(key + ":b"); const t = new N("td"); t.v = b; return t; }]] });
            const tbody = new N("tbody");
            const t = plKeyedTable(tbody);
            const order = () => tbody.kids.map(tr => tr.kids.map(td => td.v).join("/")).join(" | ");
            const out = [];
            const step = (label, items) => { built.length = 0; muts = 0; const r = t.update(items); out.push(label + "=" + JSON.stringify({ built: built.join(","), kept: r.kept, muts, rows: tbody.kids.length, order: order() })); };
            step("first", [item("a", "A1", "x"), item("b", "B1", "y"), item("c", "C1", "z")]);
            const trs = [...tbody.kids];
            step("same", [item("a", "A1", "x"), item("b", "B1", "y"), item("c", "C1", "z")]);
            step("oneCell", [item("a", "A1", "x"), item("b", "B1", "Y2"), item("c", "C1", "z")]);
            out.push("sameRowNodes=" + (trs.every((tr, i) => tbody.kids[i] === tr)));
            step("reorder", [item("c", "C1", "z"), item("a", "A1", "x"), item("b", "B1", "Y2")]);
            out.push("reorderKeptNodes=" + (tbody.kids[0] === trs[2] && tbody.kids[1] === trs[0] && tbody.kids[2] === trs[1]));
            step("drop", [item("c", "C1", "z"), item("b", "B1", "Y2")]);
            step("dupKeys", [item("c", "C1", "z"), item("c", "C2", "z"), item("b", "B1", "Y2")]);
            step("class", [Object.assign(item("c", "C1", "z"), { cls: "hl", title: "t" }), item("c", "C2", "z"), item("b", "B1", "Y2")]);
            out.push("cls=" + tbody.kids[0].className + "," + tbody.kids[0].attrs.title);
            step("empty", []);
            console.log(out.join("\n"));
            """);
        var l = o.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("first={\"built\":\"a:a,a:b,b:a,b:b,c:a,c:b\"", l[0]);
        Assert.Equal("same={\"built\":\"\",\"kept\":6,\"muts\":0,\"rows\":3,\"order\":\"A1/x | B1/y | C1/z\"}", l[1]);            // nothing changed: nothing touched
        Assert.Equal("oneCell={\"built\":\"b:b\",\"kept\":5,\"muts\":1,\"rows\":3,\"order\":\"A1/x | B1/Y2 | C1/z\"}", l[2]);    // one cell swapped
        Assert.Equal("sameRowNodes=true", l[3]);
        Assert.StartsWith("reorder={\"built\":\"\"", l[4]);
        Assert.Equal("reorderKeptNodes=true", l[5]);
        Assert.Contains("\"rows\":2", l[6]);
        Assert.Contains("\"built\":\"c:a,c:b\"", l[7]);            // the second "c" is a new row, the first is untouched
        Assert.Contains("C1/z | C2/z | B1/Y2", l[7]);
        Assert.Contains("\"built\":\"\"", l[8]);
        Assert.Equal("cls=hl,t", l[9]);
        Assert.Contains("\"rows\":0", l[10]);
    }

    [Fact]
    public void Debounce_runs_once_after_a_burst_and_now_runs_it_at_once()
    {
        if (NodeExe() is null) return;
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        var o = RunNode(Region(js, "plDebounce") + """

            let n = 0;
            const f = plDebounce(() => n++, 25);
            for (let i = 0; i < 6; i++) f();
            const before = n;
            f.now();
            const afterNow = n;
            setTimeout(() => { console.log([before, afterNow, n].join(",")); const g = plDebounce(() => n++, 10); g(); g(); g(); setTimeout(() => console.log(n), 80); }, 80);
            """);
        var l = o.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("0,1,1", l[0]);      // a burst before the delay runs nothing; .now() runs once and cancels the pending run
        Assert.Equal("2", l[1]);          // another burst runs once
    }

    [Fact]
    public void Players_page_polls_only_while_visible_and_fetches_only_what_it_shows()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        int a = js.IndexOf("pages.players = ", StringComparison.Ordinal);
        Assert.True(a > 0);
        var page = js[a..];
        // the poll pauses while the tab is hidden or another page tab is open (pollVisible) and is rate limited
        Assert.Contains("pollVisible(", page);
        Assert.Contains("tabOn", page);
        Assert.Contains("2500", page);
        // the heavy extras are cached, not fetched on every refresh
        Assert.Contains("wantHere ? api(\"/api/players\") : null", page);
        Assert.Contains("wantCross ? loadCrossRel()", page);
        Assert.Contains("drawSeq", page);                  // a slow answer never paints over a newer one
        // rows are keyed, never rebuilt wholesale
        Assert.Contains("plKeyedTable($(\"#remote\"))", page);
        Assert.Contains("plKeyedTable($(\"#here\"))", page);
        Assert.DoesNotContain("$(\"#remote\").replaceChildren", page);
        Assert.DoesNotContain("$(\"#here\").replaceChildren", page);
    }

    [Fact]
    public void Players_page_shows_the_level_picture_with_the_level_number_after_Class_and_Grade()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        Assert.Equal(2, html.Split("<th>Level</th>").Length - 1);              // server view and "At this Client"
        Assert.True(html.IndexOf("<th>Level</th>", StringComparison.Ordinal) > html.IndexOf("Class/Grade", StringComparison.Ordinal));
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("const levelCell", js);
        Assert.Contains("/api/img/player_level/0/", js);
        Assert.Contains("\"Lv. \"", js);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        Assert.Contains(".pllevel-pic", css);
    }
}
