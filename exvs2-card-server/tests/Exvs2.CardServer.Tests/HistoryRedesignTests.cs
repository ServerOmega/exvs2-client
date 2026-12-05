using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23] Match history as match cards with every player's name, and the player picker on Match history
/// and Replays (a dropdown of the players in that list instead of a datalist).</summary>
public class HistoryRedesignTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
    private const uint RoomA = 2766001001, RoomB = 2766001002;
    private const ulong Played = 1795208781;
    private static readonly (string, uint, uint, float)[] NoPeers = Array.Empty<(string, uint, uint, float)>();

    [Fact]
    public async Task Combat_history_names_every_seat_at_read_time_without_changing_stored_results()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 821, "ALPHA");
        var b = await CurrentRoomTests.MakeCard(c, 822, "BRAVO");
        var at = DateTimeOffset.FromUnixTimeSeconds((long)Played);
        // match 1: B is A's teammate (a card here), PIERRE is remote (named by the remembered room view), the last foe is a CPU
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", CurrentRoomTests.Payload(a.Pilot, b.Pilot, 9001, 9002, 1001, true, "S-A", NoPeers, room: RoomA, played: Played,
            battle: r => r.Foes[1].CpuFlag = 1), at, 2, true, "Server A", apply: null);
        // match 2 (older, no room view): two remote players nobody named -> pilot number fallback
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", CurrentRoomTests.Payload(a.Pilot, b.Pilot, 7001, 7002, 1001, false, "S-A", NoPeers, withNet: false, room: RoomB, played: Played - 3600),
            at.AddHours(-1), 2, false, "Server A", apply: null);
        c.Rt.Parity.Room.Snapshots.Note(new RoomSnap(RoomA, "free", true, "Server A", 5, new[]
        {
            new RoomSeat(2, false, false, "peer", "Server B", "PIERRE", false, "EU", 2, "wifi", "unstable", 0, 0, 0, SeatKeys.Pilot(RoomA, 9001), null),
        }), at);
        string Ledger() { using var db = ctx.Db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT group_concat(hex(payload), ',') FROM results"; return cmd.ExecuteScalar()?.ToString() ?? ""; }
        var before = Ledger();

        var hist = (await c.Get($"api/card/combat?cardId={a.Id}&limit=50"))["history"]!.AsArray();
        Assert.Equal(2, hist.Count);
        var m1 = hist[0]!;
        Assert.Equal("ALPHA", m1["self"]!["name"]!.GetValue<string>());
        Assert.Equal("BRAVO", m1["teammate"]!["name"]!.GetValue<string>());
        Assert.Equal("card", m1["teammate"]!["nameFrom"]!.GetValue<string>());
        var foes = m1["opponents"]!.AsArray();
        Assert.Equal("PIERRE", foes[0]!["name"]!.GetValue<string>());
        Assert.Equal("room", foes[0]!["nameFrom"]!.GetValue<string>());
        Assert.Equal("CPU", foes[1]!["name"]!.GetValue<string>());
        Assert.True(foes[1]!["cpu"]!.GetValue<bool>());
        var m2 = hist[1]!["opponents"]!.AsArray();
        Assert.Equal("", m2[0]!["name"]!.GetValue<string>());
        Assert.Null(m2[0]!["nameFrom"]);
        Assert.Equal(7001u, m2[0]!["pilotId"]!.GetValue<uint>());   // the page shows "Pilot #7001"

        // a card here that hides from the player list stays hidden to other cards' owners, named for the operator
        c.Rt.Parity.Hidden.Set(b.Id, true);
        var fa = FakeCard.Make(821);
        await c.Post("api/card/login", new { accessCode = fa.AccessCode, chipId = fa.ChipId });
        var mine = (await c.Get("api/card/combat?limit=50"))["history"]!.AsArray();
        Assert.Equal("Hidden player", mine[0]!["teammate"]!["name"]!.GetValue<string>());
        Assert.True(mine[0]!["teammate"]!["hidden"]!.GetValue<bool>());

        Assert.Equal(before, Ledger());   // read only: nothing stored changed
    }

    [Fact]
    public void Imported_rows_keep_their_own_names_and_never_look_up_old_ids_as_pilots()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Web", "ClientCardPlay.cs"));
        Assert.Contains("if (r.Kind == \"legacy-battle\" || f.PilotId == 0) return default;", src);
        var core = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer.Core", "Play", "CombatStats.cs"));
        Assert.Contains("x.CpuFlag != 0);", core);
        Assert.Contains("p.CpuFlag) : null;", core);
    }

    [Fact]
    public void Match_history_is_match_cards_with_both_teams()
    {
        var play = Asset("cardplay.js");
        var hist = play[play.IndexOf("window.exvs2FillMatchHistory = (host, data)", StringComparison.Ordinal)..];
        hist = hist[..hist.IndexOf("\n};", StringComparison.Ordinal)];
        Assert.DoesNotContain("<table", hist);
        Assert.Contains("el(\"article\", { class: \"hm \" + res + (cancelled ? \" cancelled\" : \"\"), id: r.resultId ? \"r\" + r.resultId : null }", hist);   // /history#r<id> still finds it
        Assert.Contains("hm-team mine", hist);
        Assert.Contains("hm-team theirs", hist);
        Assert.Contains("\"VS\"", hist);
        Assert.Contains("histPlayer(o, { fallback: \"Opponent\" })", hist);
        Assert.Contains("`Pilot #${f.pilotId}`", play);
        Assert.Contains("exvs2OpenNetSummary", hist);
        var css = Asset("cardplay.css");
        Assert.Contains(".hm.win{border-left-color:var(--accent", css);
        Assert.Contains("@media (max-width:640px){", css);
        Assert.DoesNotContain("#history-rows td", css);
    }

    [Fact]
    public void Player_search_drops_down_the_players_on_history_and_replays()
    {
        var mf = Asset("matchfilter.js");
        Assert.DoesNotContain("el(\"datalist\"", mf);
        Assert.Contains("role: \"combobox\"", mf);
        Assert.Contains("role: \"listbox\"", mf);
        foreach (var key in new[] { "\"ArrowDown\"", "\"ArrowUp\"", "\"Enter\"", "\"Escape\"" }) Assert.Contains(key, mf);
        Assert.Contains("onpointerdown: e => e.preventDefault()", mf);
        Assert.Contains("input.addEventListener(\"focus\", open);", mf);
        Assert.Contains("const n = playerPicker(players, s, onChange", mf);
        Assert.Contains("if (s.exact) return shown === want;", mf);
        Assert.Contains("return { names, suits, counts };", mf);
        Assert.Contains("MF.teamSearch(search, lists.you, lists.opponent1, redraw", Asset("history.js"));
        Assert.Contains("suggest: k => lists[k] || []", Asset("history.js"));
        Assert.Contains("MF.teamSearch(search, [], [], onSearch", Asset("replays.js"));
        Assert.Contains("suggest: replaySuggest", Asset("replays.js"));
        Assert.Contains("teamPlayers", Asset("history.js"));   // fallback lists from the full history, including seats not on this page
        var css = Asset("parity.css");
        Assert.Contains(".mfpick-list{position:absolute", css);
        Assert.Contains("min-height:38px", css);
    }
}
