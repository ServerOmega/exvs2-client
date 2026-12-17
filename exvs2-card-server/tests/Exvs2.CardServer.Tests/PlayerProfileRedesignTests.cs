using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08 profile] The wide player profile: stat calculations, the shared-profile wire form, and what /api/profile answers.</summary>
public sealed class PlayerProfileRedesignTests
{
    private const string RemoteKey = "abcdefabcdefabcdefabcdefabcdef01";
    private const string MateKey = "11111111111111111111111111111111";

    // ---- stat calculations ----

    [Fact]
    public void Overall_record_counts_only_the_modes_a_shared_profile_carries()
    {
        var o = ProfileStats.Overall(new[]
        {
            new ProfileMode("class-solo", 30, 10), new ProfileMode("free", 5, 5), new ProfileMode("practice", 99, 99), new ProfileMode("training", 7, 7),
        });
        Assert.Equal(35, o.Wins);
        Assert.Equal(15, o.Losses);
        Assert.Equal(70.0, o.WinRate);
        Assert.Equal(0, ProfileStats.Overall(Array.Empty<ProfileMode>()).WinRate);
    }

    [Fact]
    public void Streak_is_the_run_of_equal_results_at_the_front()
    {
        Assert.Null(ProfileStats.Streak(Array.Empty<bool>()));
        Assert.Equal(new ProfileStreak(true, 3), ProfileStats.Streak(new[] { true, true, true, false, true }));
        Assert.Equal(new ProfileStreak(false, 1), ProfileStats.Streak(new[] { false, true, true }));
        Assert.Equal(new ProfileStreak(true, 4), ProfileStats.Streak(new[] { true, true, true, true }));
    }

    [Fact]
    public void Rate_history_is_oldest_first_per_board_and_needs_three_points()
    {
        var t = DateTimeOffset.UnixEpoch.AddDays(100);
        var rows = new (string Mode, DateTimeOffset At, float? Rate)[]
        {
            ("class-solo", t.AddMinutes(30), 1530.04f), ("class-solo", t.AddMinutes(10), 1500f), ("class-team", t.AddMinutes(5), 900f),
            ("class-solo", t.AddMinutes(20), 1520f), ("class-solo", t.AddMinutes(40), null), ("class-solo", t.AddMinutes(50), -3f),
        };
        Assert.Equal(new[] { 1500d, 1520d, 1530d }, ProfileStats.RateSeries(rows, "class-solo", 20));
        Assert.Empty(ProfileStats.RateSeries(rows, "class-team", 20));   // one point is not a history
        Assert.Equal(new[] { 1520d, 1530d }, ProfileStats.RateSeries(rows, "class-solo", 2).ToArray());   // the latest points only
    }

    [Fact]
    public void Versus_counts_opponents_and_teammates_apart()
    {
        var v = ProfileStats.VersusOf(new[]
        {
            new ProfileStats.VsRow(true, false, true), new ProfileStats.VsRow(false, false, true), new ProfileStats.VsRow(true, false, true),
            new ProfileStats.VsRow(true, true, false), new ProfileStats.VsRow(false, true, false), new ProfileStats.VsRow(true, false, false),
        });
        Assert.Equal(2, v.Against.Wins); Assert.Equal(1, v.Against.Losses);
        Assert.Equal(1, v.Together.Wins); Assert.Equal(1, v.Together.Losses);
        Assert.True(v.Any);
        Assert.False(ProfileStats.VersusOf(new[] { new ProfileStats.VsRow(true, false, false) }).Any);
        Assert.Equal(66.7, v.Against.WinRate);
    }

    [Fact]
    public void Frequent_partner_needs_two_matches_and_ignores_cpu_and_unnamed_seats()
    {
        var mates = new (string? Key, string? Name, bool Win)[]
        {
            (null, "Sayla", true), (null, "Sayla", false), ("k1", "Char", true), ("k1", "Char", true), (null, "Char", false), (null, "", true), (null, null, true),
        };
        var p = ProfileStats.FrequentPartner(mates)!;
        Assert.Equal("Char", p.Name);
        Assert.Equal(2, p.Matches);   // the keyed Char and the unkeyed Char are told apart
        Assert.Equal(2, p.Wins);
        Assert.Equal("k1", p.Key);
        Assert.Null(ProfileStats.FrequentPartner(new (string?, string?, bool)[] { (null, "Solo", true) }));
        Assert.Null(ProfileStats.FrequentPartner(Array.Empty<(string?, string?, bool)>()));
    }

    // ---- wire form ----

    private static PlayerProfile Sample() => new(RemoteKey, "Kira", 321, 3, new ProfileClass(4, 2, 2100.5), new ProfileClass(3, 6, 1712),
        new uint[] { 19 }, new[] { new ProfileSuit(19, 94) { Wins = 61, Losses = 33 }, new ProfileSuit(23, 10) },
        new[] { new ProfileMode("class-solo", 88, 41) }, 0, "", 0, 0,
        new[]
        {
            new ProfileResult("class-solo", true, 19, DateTimeOffset.UtcNow.AddMinutes(-5))
            {
                Mate = new ProfilePlayer("Char", 2) { Key = MateKey },
                Foes = new[] { new ProfilePlayer("Sayla", 3), new ProfilePlayer("CPU", 4, true) },
                Server = "Home server",
            },
        })
    {
        Streak = new ProfileStreak(true, 4), SoloRates = new[] { 2000d, 2050d, 2100.5 }, TeamRates = Array.Empty<double>(),
        Partner = new ProfilePartner("Char", 23, 15) { Key = MateKey },
    };

    [Fact]
    public void Shared_profile_extras_survive_the_wire_and_are_rechecked()
    {
        var node = JsonSerializer.SerializeToNode(ProfileWire.Summary(Sample()))!;
        var back = ProfileWire.FromRemote(node, RemoteKey, "Kira")!;
        Assert.Equal(61, back.TopSuits[0].Wins);
        Assert.Equal(33, back.TopSuits[0].Losses);
        Assert.Null(back.TopSuits[1].Wins);   // the second suit never said
        Assert.Equal(new ProfileStreak(true, 4), back.Streak);
        Assert.Equal(new[] { 2000d, 2050d, 2100.5 }, back.SoloRates);
        Assert.Empty(back.TeamRates);
        Assert.Equal("Char", back.Partner!.Name);
        Assert.Equal(23, back.Partner.Matches);
        var r = back.Recent.Single();
        Assert.Equal("Char", r.Mate!.Name);
        Assert.Equal(MateKey, r.Mate.Key);
        Assert.Equal(2, r.Foes.Count);
        Assert.True(r.Foes[1].Cpu);
        Assert.NotNull(r.PlayedAt);
        Assert.Null(r.Server);   // a server name never leaves this Client
        var wire = node.ToJsonString();
        Assert.DoesNotContain("Home server", wire);
        Assert.DoesNotContain("pilot", wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Wire_extras_that_do_not_add_up_or_look_wrong_are_dropped()
    {
        var n = JsonNode.Parse("""
            {"key":"@@0@@","topSuits":[{"id":19,"uses":10,"wins":9,"losses":9},{"id":20,"uses":10,"wins":4,"losses":6}],
             "streak":{"win":true,"count":0},"rateHistory":{"solo":[1500,1510],"team":[1,2,3,"x",-4,1e9]},
             "partner":{"name":"","matches":3,"wins":1},
             "recent":[{"mode":"free","win":true,"suitId":1,"at":99999999999,"mate":{"name":"A\u0000B\u202E","suitId":5,"key":"not a key"},
                        "foes":[{"name":"F1"},{"name":"F2"},{"name":"F3"},{"name":"F4"}]}]}
            """.Replace("@@0@@", RemoteKey));
        var p = ProfileWire.FromRemote(n, RemoteKey, "R")!;
        Assert.Null(p.TopSuits[0].Wins);            // 9 + 9 is not 10 battles
        Assert.Equal(4, p.TopSuits[1].Wins);
        Assert.Null(p.Streak);                      // a zero streak is no streak
        Assert.Empty(p.SoloRates);                  // two points are not a history
        Assert.Equal(new[] { 1d, 2d, 3d }, p.TeamRates);   // bad numbers dropped
        Assert.Null(p.Partner);                     // a partner needs a name
        var r = p.Recent.Single();
        Assert.Null(r.PlayedAt);                    // a time far in the future is dropped
        Assert.Equal("AB", r.Mate!.Name);
        Assert.Null(r.Mate.Key);
        Assert.Equal(ProfileWire.MaxFoes, r.Foes.Count);
    }

    [Fact]
    public void Room_in_a_player_row_is_cleaned_and_a_private_room_has_no_details()
    {
        var pub = PlayerRoom.Clean(JsonNode.Parse("""{"kind":"public","id":4411,"name":"Friday 2v2","mode":"team","members":3,"limit":4,"open":true,"code":"SECRET"}"""))!;
        Assert.True(pub.IsPublic);
        Assert.Equal(4411, pub.Id);
        Assert.Equal("Friday 2v2", pub.Name);
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(pub));
        var priv = PlayerRoom.Clean(JsonNode.Parse("""{"kind":"private","id":5,"name":"Hidden","code":"X"}"""))!;
        Assert.False(priv.IsPublic);
        Assert.Null(priv.Name);
        Assert.False(PlayerRoom.Clean(JsonNode.Parse("""{"kind":"public","id":0}"""))!.IsPublic);   // no id, nothing to join
        Assert.Null(PlayerRoom.Clean(JsonNode.Parse("""{"kind":"weird"}""")));
        Assert.Null(PlayerRoom.Clean(JsonNode.Parse("""{"kind":"public","id":9,"name":"http://example.test"}"""))!.Name);   // a link or address never shows as a name
    }

    // ---- /api/profile ----

    private sealed class Mm(string playersJson, string profileJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            HttpResponseMessage J(string s, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
            if (path.EndsWith("/players")) return Task.FromResult(J(playersJson));
            if (path == "/tag/profile/" + RemoteKey) return Task.FromResult(J(profileJson));
            return Task.FromResult(J("""{"ok":true}"""));
        }
    }

    [Fact]
    public async Task A_shared_profile_answers_with_record_streak_suit_stats_matches_and_presence()
    {
        var remoteProfile = """
            {"ok":true,"home":"peer","profile":{"key":"@@0@@","level":321,"classSolo":{"classId":4,"grade":2,"rate":2100.5},
             "topSuits":[{"id":1001,"uses":40,"wins":25,"losses":15}],
             "modes":[{"mode":"class-solo","wins":25,"losses":15},{"mode":"free","wins":5,"losses":5}],
             "streak":{"win":false,"count":2},"rateHistory":{"solo":[2000,2050,2100.5]},
             "recent":[{"mode":"free","win":true,"suitId":1001,"at":@@1@@,"mate":{"name":"Char","suitId":1002,"key":"@@2@@"},"foes":[{"name":"Sayla","suitId":1003}]}]}}
            """.Replace("@@0@@", RemoteKey).Replace("@@1@@", (DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds()).ToString()).Replace("@@2@@", MateKey);
        var players = """
            {"players":[{"name":"Kira","state":"idle","connection":"wired","quality":"stable","classId":4,"grade":2,"profileKey":"@@0@@",
              "room":{"kind":"public","id":4411,"name":"Friday 2v2","mode":"team","members":3,"limit":4,"open":true}},
             {"name":"Nobody Home","state":"searching","connection":"wired","quality":"stable","profileKey":"@@1@@","room":{"kind":"private"}}]}
            """.Replace("@@0@@", RemoteKey).Replace("@@1@@", MateKey);
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        c.Rt.Parity.Remote = new PlayerListClient(new Mm(players, remoteProfile));
        var p = await c.Get("api/profile?key=" + RemoteKey + "&name=Kira");
        Assert.Equal("server", p["source"]!.GetValue<string>());
        Assert.Equal(30, p["record"]!["wins"]!.GetValue<int>());      // 25 + 5
        Assert.Equal(20, p["record"]!["losses"]!.GetValue<int>());
        Assert.Equal(60.0, p["record"]!["winRate"]!.GetValue<double>());
        Assert.False(p["streak"]!["win"]!.GetValue<bool>());
        Assert.Equal(2, p["streak"]!["count"]!.GetValue<int>());
        var suit = p["topSuits"]![0]!;
        Assert.Equal(25, suit["wins"]!.GetValue<int>());
        Assert.Equal(62.5, suit["winRate"]!.GetValue<double>());
        Assert.Equal(3, p["classSolo"]!["history"]!.AsArray().Count);
        var m = p["recent"]![0]!;
        Assert.Equal("Char", m["mate"]!["name"]!.GetValue<string>());
        Assert.Equal(MateKey, m["mate"]!["key"]!.GetValue<string>());
        Assert.Equal("Sayla", m["foes"]![0]!["name"]!.GetValue<string>());
        Assert.NotNull(m["playedAt"]);
        // presence: idle in a public room (no Join for the operator, who has no card to join with)
        var pr = p["presence"]!;
        Assert.Equal("online", pr["state"]!.GetValue<string>());
        Assert.Equal("public", pr["room"]!["kind"]!.GetValue<string>());
        Assert.Equal(4411, pr["room"]!["id"]!.GetValue<int>());
        Assert.False(pr["joinable"]!.GetValue<bool>());
        Assert.Null(p["versus"]);   // the operator has no card, so no "you versus them"
        Assert.DoesNotContain("pilotId", p.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("code", pr.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Presence_is_offline_only_when_the_list_was_read_and_has_no_such_player()
    {
        var remoteProfile = """{"ok":true,"home":"peer","profile":{"key":"@@0@@","level":5,"modes":[{"mode":"free","wins":1,"losses":0}]}}""".Replace("@@0@@", RemoteKey);
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        c.Rt.Parity.Remote = new PlayerListClient(new Mm("""{"players":[]}""", remoteProfile));
        var p = await c.Get("api/profile?key=" + RemoteKey + "&name=Ghost");
        Assert.Equal("offline", p["presence"]!["state"]!.GetValue<string>());
        Assert.Equal(1, p["record"]!["wins"]!.GetValue<int>());
        Assert.Null(p["streak"]);
    }

    [Fact]
    public async Task A_local_card_shows_its_matches_partners_and_your_record_with_and_against_it()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var amuro = await CurrentRoomTests.MakeCard(c, 731, "Amuro");
        var chr = await CurrentRoomTests.MakeCard(c, 732, "Char");
        var none = Array.Empty<(string, uint, uint, float)>();
        var now = DateTimeOffset.UtcNow;
        void Match(uint partner, uint foe1, uint foe2, bool win, int minutesAgo, uint room)
        {
            var played = (ulong)now.AddMinutes(-minutesAgo).ToUnixTimeSeconds();
            var at = DateTimeOffset.FromUnixTimeSeconds((long)played);
            var payload = CurrentRoomTests.Payload(amuro.Pilot, partner, foe1, foe2, 1001, win, "S-" + room, none, withNet: false, room: room, played: played);
            ctx.Cards.RecordResult(amuro.Id, amuro.Uid, "vsm-on", payload, at, 2, win, "Home server", apply: null);
        }
        Match(chr.Pilot, 9001, 9002, true, 90, 41001);   // with Char: win
        Match(chr.Pilot, 9001, 9003, false, 60, 41002);   // with Char: loss
        Match(9004, chr.Pilot, 9001, true, 30, 41003);    // against Char: win
        Match(9004, chr.Pilot, 9002, true, 10, 41004);    // against Char: win

        var f = FakeCard.Make(731);
        using var a = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = c.Http.BaseAddress };
        a.DefaultRequestHeaders.Add("X-Requested-With", "exvs2");
        Assert.True((await a.PostAsJsonAsync("api/card/login", new { accessCode = f.AccessCode, chipId = f.ChipId })).IsSuccessStatusCode);
        async Task<JsonNode> Get(string url) { var r = await a.GetAsync(url); var s = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, s); return JsonNode.Parse(s)!; }

        var profiles = PlayerProfiles.For(ctx.Db);
        var charKey = profiles.KeyOfCard(chr.Id)!;
        var amuroKey = profiles.KeyOfCard(amuro.Id)!;

        // Char, seen by Amuro: two matches together (1 W, 1 L) and two against (2 W)
        var them = await Get("api/profile?key=" + charKey);
        Assert.Equal("local", them["source"]!.GetValue<string>());
        Assert.Equal(2, them["versus"]!["against"]!["wins"]!.GetValue<int>());
        Assert.Equal(0, them["versus"]!["against"]!["losses"]!.GetValue<int>());
        Assert.Equal(1, them["versus"]!["together"]!["wins"]!.GetValue<int>());
        Assert.Equal(1, them["versus"]!["together"]!["losses"]!.GetValue<int>());

        // Amuro's own profile: record, streak (newest first: two wins), most frequent partner, recent matches with server names
        var mine = await Get("api/profile?key=" + amuroKey);
        Assert.True(mine["mine"]!.GetValue<bool>());
        Assert.Null(mine["versus"]);
        Assert.Equal(3, mine["record"]!["wins"]!.GetValue<int>());
        Assert.Equal(1, mine["record"]!["losses"]!.GetValue<int>());
        Assert.True(mine["streak"]!["win"]!.GetValue<bool>());
        Assert.Equal(2, mine["streak"]!["count"]!.GetValue<int>());
        Assert.Equal("Char", mine["partner"]!["name"]!.GetValue<string>());
        Assert.Equal(2, mine["partner"]!["matches"]!.GetValue<int>());
        Assert.Equal(1, mine["partner"]!["wins"]!.GetValue<int>());
        var rows = mine["recent"]!.AsArray();
        Assert.True(rows.Count == 4, mine["recent"]!.ToJsonString());
        Assert.Equal(4, rows.Count);
        Assert.Equal("Home server", rows[0]!["server"]!.GetValue<string>());
        var foe = rows[0]!["foes"]!.AsArray().Single(x => x!["name"]?.GetValue<string>() == "Char")!;   // newest first: Char was an opponent here
        Assert.Equal(charKey, foe["key"]!.GetValue<string>());   // a name that opens that player's profile
        Assert.Equal("Char", rows[2]!["mate"]!["name"]!.GetValue<string>());
        Assert.Equal(charKey, rows[2]!["mate"]!["key"]!.GetValue<string>());
        Assert.Equal(1001, mine["topSuits"]![0]!["id"]!.GetValue<int>());
        Assert.Equal(4, mine["topSuits"]![0]!["uses"]!.GetValue<int>());
        Assert.Equal(3, mine["topSuits"]![0]!["wins"]!.GetValue<int>());
        Assert.Equal(amuro.Pilot, mine["pilotId"]!.GetValue<uint>());
        Assert.Equal(chr.Pilot, them["pilotId"]!.GetValue<uint>());
        Assert.DoesNotContain("cardId", mine.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ui_builds_the_wide_profile_from_the_players_own_pictures_with_text_fallbacks()
    {
        string Asset(string f) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer", "Web", "wwwroot", f));
        var app = Asset("app.js");
        var view = app[app.IndexOf("async function openProfile(", StringComparison.Ordinal)..app.IndexOf("window.exvs2OpenProfile", StringComparison.Ordinal)];
        Assert.Contains("\"pf pfx\"", view);
        // the imported level, badge, cost and mastery pictures come from the shared card-pics.js helper (loaded on first use), with
        // the same folder layout as the fallback when it is missing
        Assert.Contains("window.exvs2CardPics.paths.playerLevel(n)", app);
        Assert.Contains("window.exvs2CardPics.paths.badge(id)", app);
        Assert.Contains("window.exvs2CardPics.paths.cost(c)", app);
        Assert.Contains("window.exvs2CardPics.paths.mastery(id)", app);
        Assert.Contains("\"/api/img/player_level/0/\"", app);
        Assert.Contains("\"/api/img/Badge/\"", app);
        Assert.Contains("\"/api/img/cost/\"", app);
        Assert.Contains("s.src = \"/card-pics.js\"", app);
        Assert.Contains("/api/catalog/mastery/MobileSuitFamiliarity.json", app);
        Assert.NotEmpty(Asset("card-pics.js"));
        Assert.Contains("/api/img/grades/", view);
        Assert.Contains("/api/card/rooms/join-public", view);
        Assert.Contains("joinable", view);
        Assert.DoesNotContain("style=", view);
        Assert.Contains("dialog.pf.pfx", Asset("app.css"));
        // no picture, music or other game file is part of the Client
        var web = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
        Assert.DoesNotContain(Directory.EnumerateFiles(web, "*", SearchOption.AllDirectories), f => f.Contains("player_level") || f.Contains("grades") || f.Contains("Badge"));
    }
}
