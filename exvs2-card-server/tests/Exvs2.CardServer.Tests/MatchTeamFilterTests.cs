using System.Diagnostics;
using System.Globalization;
using System.Text;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Team / opponent search: name matching, seat order, AND across boxes, and the history API
/// searching past the newest 200.</summary>
public class MatchTeamFilterTests
{
    static MatchTeamFilter.Player P(string? name, uint pilot = 0, long card = 0) => new(name, pilot, card);
    static MatchTeamFilter.Query Q(string? name, bool exact = false) => new(name, exact);
    static readonly MatchTeamFilter.Player Amuro = P("Amuro"), Char = P("Char"), Sayla = P("Sayla"), Kamille = P("Kamille");

    [Fact]
    public void Empty_boxes_match_any_battle()
    {
        Assert.True(MatchTeamFilter.MatchTeams(new[] { Amuro, Char }, new[] { Sayla, Kamille }, Array.Empty<MatchTeamFilter.Query>(), Array.Empty<MatchTeamFilter.Query>()));
        Assert.True(MatchTeamFilter.MatchTeams(new[] { Amuro, Char }, new[] { Sayla, Kamille }, new[] { Q(""), Q(null) }, new[] { Q("  ") }));
    }

    [Fact]
    public void Team_boxes_match_either_ally_seat_and_opponent_boxes_match_either_foe()
    {
        var team = new[] { Amuro, Char };
        var foes = new[] { Sayla, Kamille };
        Assert.True(MatchTeamFilter.MatchTeams(team, foes, new[] { Q("char"), Q("AMURO") }, new[] { Q("kamille"), Q("say") }));
        Assert.True(MatchTeamFilter.MatchTeams(team, foes, new[] { Q("Amuro") }, new[] { Q("Kamille") }));
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, new[] { Q("Sayla") }, Array.Empty<MatchTeamFilter.Query>())); // foe is not on this team
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, Array.Empty<MatchTeamFilter.Query>(), new[] { Q("Amuro") })); // ally is not an opponent
    }

    [Fact]
    public void Filled_boxes_are_anded_and_cannot_reuse_the_same_seat()
    {
        var team = new[] { Amuro, Char };
        var foes = new[] { Sayla, Kamille };
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, new[] { Q("Amuro"), Q("Bright") }, Array.Empty<MatchTeamFilter.Query>()));
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, new[] { Q("Amu"), Q("Amu") }, Array.Empty<MatchTeamFilter.Query>())); // both would claim Amuro
        Assert.True(MatchTeamFilter.MatchTeams(new[] { P("Anna"), P("Ann") }, new[] { Sayla }, new[] { Q("Ann"), Q("Anna") }, Array.Empty<MatchTeamFilter.Query>())); // backtracking
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, new[] { Q("Amuro") }, new[] { Q("Sayla"), Q("Bright") }));
    }

    [Fact]
    public void Names_are_case_insensitive_substrings_unless_the_picker_set_exact()
    {
        Assert.True(MatchTeamFilter.RowFits(Q("amu"), Amuro));
        Assert.True(MatchTeamFilter.RowFits(Q("MURO"), Amuro));
        Assert.True(MatchTeamFilter.RowFits(Q("amuro"), Amuro));
        Assert.False(MatchTeamFilter.RowFits(Q("amuro", exact: true), P("Amuro Ray")));
        Assert.True(MatchTeamFilter.RowFits(Q("Amuro", exact: true), P("amuro")));
        Assert.True(MatchTeamFilter.RowFits(Q("Ａｍｕｒｏ"), Amuro)); // NFKC width folding
    }

    [Fact]
    public void Pilot_number_is_searchable_only_when_that_is_what_the_page_shows()
    {
        var unnamed = P("", 7001);
        Assert.Equal("Pilot #7001", MatchTeamFilter.DisplayName(unnamed));
        Assert.True(MatchTeamFilter.RowFits(Q("7001"), unnamed));
        Assert.True(MatchTeamFilter.RowFits(Q("Pilot #7001"), unnamed));
        Assert.True(MatchTeamFilter.RowFits(Q("pilot #70"), unnamed));
        Assert.True(MatchTeamFilter.RowFits(Q("Pilot #7001", exact: true), unnamed));
        Assert.False(MatchTeamFilter.RowFits(Q("7001", exact: true), unnamed));
        Assert.False(MatchTeamFilter.RowFits(Q("7001"), P("Sayla", 7001))); // id is hidden behind a name
        Assert.False(MatchTeamFilter.RowFits(Q("Pilot #7001"), P("Sayla", 7001)));
    }

    [Fact]
    public void Pages_share_the_four_boxes_and_a_clear_button()
    {
        var mf = Encoding.UTF8.GetString(ClientWeb.Asset("matchfilter.js")!);
        foreach (var s in new[] { "function teamSearch(", "const matchTeams =", "Opponent 1", "Opponent 2", "text: \"Clear\"", "group(\"Team 1\"", "\"Teammate 1\"", "\"Teammate 2\"", "suggestForBox", "takenNames", "That player is already in another box." })
            Assert.Contains(s, mf);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        Assert.Contains(".rteam-groups{display:grid;grid-template-columns:1fr 1fr;", css);
        Assert.Contains("@media (max-width:799px){.rteam-groups,.rteam-fields{grid-template-columns:1fr}}", css);
        var h = Encoding.UTF8.GetString(ClientWeb.Asset("history.js")!);
        Assert.Contains("/api/card/combat?", h);
        Assert.Contains("put(\"teammate\", search.teammate)", h);
        Assert.Contains("put(\"opponent2\", search.opponent2)", h);
        Assert.Contains("historyMatched", h);
        Assert.Contains("teamPlayers", h);
        var r = Encoding.UTF8.GetString(ClientWeb.Asset("replays.js")!);
        Assert.Contains("MF.teamSearch(", r);
        Assert.Contains("sidesOf(", r);
        Assert.Contains("either team can be Team 1", r);
        Assert.Contains("suggest: replaySuggest", r);
        Assert.Contains("suggestYou", h);
        Assert.Contains(".rteam-dup", css);
        Assert.DoesNotContain("MF.searchLines(", h);
        Assert.DoesNotContain("MF.searchLines(", r);
    }

    [Fact]
    public async Task Combat_api_searches_the_full_history_not_only_the_newest_200()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 911, "AMURO");
        var b = await CurrentRoomTests.MakeCard(c, 912, "CHAR");
        var none = Array.Empty<(string, uint, uint, float)>();
        var start = DateTimeOffset.Parse("2026-01-15T12:00:00Z", CultureInfo.InvariantCulture);
        void Save(int i, uint partner, uint foe1, uint foe2, uint room, bool win, (string Name, uint Pilot)[] seats)
        {
            var at = start.AddMinutes(-i);
            var played = (ulong)at.ToUnixTimeSeconds();
            var payload = CurrentRoomTests.Payload(a.Pilot, partner, foe1, foe2, 1001, win, "S-" + i, none, withNet: false, room: room, played: played);
            ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", payload, at, 2, win, "Server A", apply: null);
            if (seats.Length == 0) return;
            c.Rt.Parity.Room.Snapshots.Note(new RoomSnap(room, "free", false, "Server A", 4, seats.Select(s =>
                new RoomSeat(2, false, false, "peer", "Server A", s.Name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, s.Pilot), null)).ToArray()), at);
        }

        // 200 recent filler matches (CHAR + two unnamed foes), then one older match with ZEKE and BRIGHT
        for (var i = 0; i < 200; i++)
            Save(i, b.Pilot, 8000 + (uint)i, 8100 + (uint)i, 50000 + (uint)i, true, Array.Empty<(string, uint)>());
        const uint zeke = 9001, bright = 9002, oldRoom = 59999;
        Save(400, b.Pilot, zeke, bright, oldRoom, false, new[] { ("ZEKE", zeke), ("BRIGHT", bright) });

        var recent = await c.Get($"api/card/combat?cardId={a.Id}&limit=200");
        Assert.Equal(201, recent["historyTotal"]!.GetValue<int>());
        Assert.Equal(201, recent["historyMatched"]!.GetValue<int>());
        Assert.Equal(200, recent["history"]!.AsArray().Count);
        Assert.DoesNotContain(recent["history"]!.AsArray(), x => x!["opponents"]!.AsArray().Any(o => o!["name"]!.GetValue<string>() == "ZEKE"));

        var found = await c.Get($"api/card/combat?cardId={a.Id}&limit=200&opponent1=zeke");
        Assert.Equal(201, found["historyTotal"]!.GetValue<int>());
        Assert.Equal(1, found["historyMatched"]!.GetValue<int>());
        Assert.Single(found["history"]!.AsArray());
        Assert.Equal("ZEKE", found["history"]![0]!["opponents"]!.AsArray()[0]!["name"]!.GetValue<string>());

        var both = await c.Get($"api/card/combat?cardId={a.Id}&limit=200&teammate=char&opponent1=bright&opponent2=zeke");
        Assert.Equal(1, both["historyMatched"]!.GetValue<int>());

        var swapped = await c.Get($"api/card/combat?cardId={a.Id}&limit=200&opponent1=BRIGHT&opponent2=ZEKE");
        Assert.Equal(1, swapped["historyMatched"]!.GetValue<int>());

        var onTeam = await c.Get($"api/card/combat?cardId={a.Id}&limit=200&you=zeke");
        Assert.Equal(0, onTeam["historyMatched"]!.GetValue<int>());

        var day = start.AddMinutes(-400).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var dated = await c.Get($"api/card/combat?cardId={a.Id}&limit=200&from={day}&to={day}&opponent1=zeke");
        Assert.Equal(1, dated["historyMatched"]!.GetValue<int>());

        var names = string.Join(",", found["opponentPlayers"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        Assert.Contains("ZEKE", names);
        Assert.Contains("BRIGHT", names);
        var teamNames = string.Join(",", found["teamPlayers"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        Assert.Contains("AMURO", teamNames);
        Assert.Contains("CHAR", teamNames);
    }
    [Fact]
    public void Suggestions_follow_the_other_boxes_and_omit_a_name_already_in_one()
    {
        var m1 = new MatchTeamFilter.Sides(new[] { Amuro, Char }, new[] { Sayla, Kamille });
        var m2 = new MatchTeamFilter.Sides(new[] { Amuro, P("Bright") }, new[] { Sayla, P("Kai") });
        var all = new[] { m1, m2 };
        var empty = Array.Empty<MatchTeamFilter.Query>();

        var team = MatchTeamFilter.Suggest(all, empty, empty, forTeam: true, skipInGroup: 0);
        Assert.Equal(new[] { "Amuro", "Bright", "Char" }, team.Select(s => s.Name).ToArray());
        Assert.Equal(2, team.Single(s => s.Name == "Amuro").Count);
        Assert.Equal(1, team.Single(s => s.Name == "Char").Count);

        var t2 = MatchTeamFilter.Suggest(all, new[] { Q("Amuro", exact: true), Q("") }, empty, forTeam: true, skipInGroup: 1);
        Assert.Equal(new[] { "Bright", "Char" }, t2.Select(s => s.Name).ToArray());
        Assert.DoesNotContain(t2, s => s.Name == "Amuro");

        var foes = MatchTeamFilter.Suggest(all, new[] { Q("Amuro", exact: true), Q("Char", exact: true) }, empty, forTeam: false, skipInGroup: 0);
        Assert.Equal(new[] { "Kamille", "Sayla" }, foes.Select(s => s.Name).ToArray());
        Assert.DoesNotContain(foes, s => s.Name == "Kai");

        var o2 = MatchTeamFilter.Suggest(all, new[] { Q("Amuro", exact: true), Q("") }, new[] { Q("Sayla", exact: true), Q("") }, forTeam: false, skipInGroup: 1);
        Assert.Equal(new[] { "Kai", "Kamille" }, o2.Select(s => s.Name).ToArray());
        Assert.DoesNotContain(o2, s => s.Name == "Sayla");
    }

    [Fact]
    public void Taken_names_are_exact_and_ignore_the_open_box()
    {
        var team = new[] { Q("Amuro"), Q("Cha") };
        var foes = new[] { Q("Sayla"), Q("") };
        var taken = MatchTeamFilter.TakenNames(team, foes, skipTeam: 1);
        Assert.Contains(MatchTeamFilter.Norm("Amuro"), taken);
        Assert.Contains(MatchTeamFilter.Norm("Sayla"), taken);
        Assert.DoesNotContain(MatchTeamFilter.Norm("Cha"), taken);
        Assert.DoesNotContain(MatchTeamFilter.Norm("Char"), taken);
    }

    [Fact]
    public void Suggest_includes_a_Pilot_number_label_and_either_side_replays()
    {
        var unnamed = P("", 7001);
        var one = new[] { new MatchTeamFilter.Sides(new[] { Amuro, unnamed }, new[] { Sayla }) };
        var team = MatchTeamFilter.Suggest(one, Array.Empty<MatchTeamFilter.Query>(), Array.Empty<MatchTeamFilter.Query>(), forTeam: true, skipInGroup: 0);
        Assert.Contains(team, s => s.Name == "Pilot #7001");

        var either = new[] { new MatchTeamFilter.Sides(new[] { Amuro, Char }, new[] { Sayla, Kamille }, Either: true) };
        var t2 = MatchTeamFilter.Suggest(either, new[] { Q("Amuro", exact: true), Q("") }, Array.Empty<MatchTeamFilter.Query>(), forTeam: true, skipInGroup: 1);
        Assert.Equal(new[] { "Char" }, t2.Select(s => s.Name).ToArray());
        var o1 = MatchTeamFilter.Suggest(either, new[] { Q("Amuro", exact: true), Q("") }, Array.Empty<MatchTeamFilter.Query>(), forTeam: false, skipInGroup: 0);
        Assert.Equal(new[] { "Kamille", "Sayla" }, o1.Select(s => s.Name).ToArray());
    }

    [Fact]
    public async Task Combat_api_suggestions_follow_other_boxes_and_omit_taken_names()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 921, "SERVER");
        var none = Array.Empty<(string, uint, uint, float)>();
        var start = DateTimeOffset.Parse("2026-02-01T12:00:00Z", CultureInfo.InvariantCulture);
        void Save(int i, uint partner, uint foe1, uint foe2, uint room, (string Name, uint Pilot)[] seats)
        {
            var at = start.AddMinutes(-i);
            var payload = CurrentRoomTests.Payload(a.Pilot, partner, foe1, foe2, 1001, true, "S-" + i, none, withNet: false, room: room, played: (ulong)at.ToUnixTimeSeconds());
            ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", payload, at, 2, true, "Server A", apply: null);
            c.Rt.Parity.Room.Snapshots.Note(new RoomSnap(room, "free", false, "Server A", 4, seats.Select(s =>
                new RoomSeat(2, false, false, "peer", "Server A", s.Name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, s.Pilot), null)).ToArray()), at);
        }
        const uint sayla = 9301, charP = 9302, kai = 9303, kamille = 9304;
        Save(1, sayla, charP, kai, 61001, new[] { ("SAYLA", sayla), ("CHAR", charP), ("KAI", kai) });
        Save(2, charP, kamille, kai, 61002, new[] { ("CHAR", charP), ("KAMILLE", kamille), ("KAI", kai) });

        var all = await c.Get($"api/card/combat?cardId={a.Id}&limit=200");
        var teamAll = all["suggestTeammate"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray();
        Assert.Contains("SAYLA", teamAll);
        Assert.Contains("CHAR", teamAll);
        Assert.Contains("SERVER", teamAll);

        var withYou = await c.Get($"api/card/combat?cardId={a.Id}&limit=200&you=SERVER&youExact=true");
        var t2 = withYou["suggestTeammate"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray();
        Assert.Contains("SAYLA", t2);
        Assert.Contains("CHAR", t2);
        Assert.DoesNotContain("SERVER", t2);

        var both = await c.Get($"api/card/combat?cardId={a.Id}&limit=200&you=SERVER&youExact=true&teammate=SAYLA&teammateExact=true");
        var o1 = both["suggestOpponent1"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray();
        Assert.Contains("CHAR", o1);
        Assert.Contains("KAI", o1);
        Assert.DoesNotContain("KAMILLE", o1);
        Assert.DoesNotContain("SERVER", o1);
        Assert.DoesNotContain("SAYLA", o1);
        Assert.Equal(1, both["historyMatched"]!.GetValue<int>());
    }

    [Fact]
    public void Matchfilter_js_suggests_the_same_names_as_the_csharp_helper()
    {
        var node = FindNode();
        if (node is null) return;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-suggest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), SuggestHarness);
            File.WriteAllBytes(Path.Combine(dir, "s.js"), ClientWeb.Asset("matchfilter.js")!);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            psi.ArgumentList.Add(Path.Combine(dir, "s.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("team=Amuro:2,Bright:1,Char:1", lines[0]);
            Assert.Equal("t2=Bright:1,Char:1", lines[1]);
            Assert.Equal("foes=Kamille:1,Sayla:1", lines[2]);
            Assert.Equal("o2=Kai:1,Kamille:1", lines[3]);
            Assert.Equal("taken=amuro,sayla", lines[4]);
            Assert.Equal("pilot=Amuro:1,Pilot #7001:1", lines[5]);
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

    const string SuggestHarness = """
        const vm = require("vm"), fs = require("fs");
        const g = { window: {} };
        g.window = g;
        vm.runInContext(fs.readFileSync(process.argv[2], "utf8"), vm.createContext(g));
        const F = g.exvs2MatchFilter;
        const P = (name, extra) => Object.assign({ name }, extra || {});
        const Amuro = P("Amuro"), Char = P("Char"), Sayla = P("Sayla"), Kamille = P("Kamille"), Bright = P("Bright"), Kai = P("Kai");
        const st = (o) => ({ you: { name: "", exact: false }, teammate: { name: "", exact: false }, opponent1: { name: "", exact: false }, opponent2: { name: "", exact: false }, ...o });
        const all = [
          { team: [Amuro, Char], foes: [Sayla, Kamille] },
          { team: [Amuro, Bright], foes: [Sayla, Kai] }
        ];
        const fmt = (rows) => rows.map(r => r.name + ":" + r.count).join(",");
        console.log("team=" + fmt(F.suggestForBox(all, st(), "you")));
        console.log("t2=" + fmt(F.suggestForBox(all, st({ you: { name: "Amuro", exact: true } }), "teammate")));
        console.log("foes=" + fmt(F.suggestForBox(all, st({ you: { name: "Amuro", exact: true }, teammate: { name: "Char", exact: true } }), "opponent1")));
        console.log("o2=" + fmt(F.suggestForBox(all, st({ you: { name: "Amuro", exact: true }, opponent1: { name: "Sayla", exact: true } }), "opponent2")));
        const taken = [...F.takenNames(st({ you: { name: "Amuro" }, teammate: { name: "Cha" }, opponent1: { name: "Sayla" } }), "teammate")].sort().join(",");
        console.log("taken=" + taken);
        const one = [{ team: [Amuro, { pilotId: 7001 }], foes: [Sayla] }];
        console.log("pilot=" + fmt(F.suggestForBox(one, st(), "you")));
        """;
}
