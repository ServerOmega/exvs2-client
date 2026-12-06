using System.Text;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22] Replays tabs / filters / search / history links, and Current room data before the result.</summary>
public class ReplaysAndLiveRoomTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    static ReplayEntry Replay(DateTimeOffset savedAt, params (string Name, int Suit)[] players) =>
        new("r.bin", savedAt, true, 1000, null, 0, 0, 0, 0, 0, false, 5, null,
            players.Select((p, i) => new ReplayPlayer(i, i / 2, p.Name, true, p.Suit, 0, 0)).ToList(), true);

    [Fact]
    public void Replay_links_to_the_result_with_the_same_suit_closest_in_time()
    {
        var at = new DateTimeOffset(2026, 11, 22, 9, 5, 0, TimeSpan.Zero);
        var r = Replay(at, ("ALPHA", 101), ("BRAVO", 202));
        var results = new[]
        {
            new ReplayLinks.Candidate(1, "ALPHA", 10, at.AddSeconds(40), 101, 5),
            new ReplayLinks.Candidate(1, "ALPHA", 11, at.AddMinutes(30), 101, 5),   // too far
            new ReplayLinks.Candidate(2, "OTHER", 12, at.AddSeconds(10), 999, 5),   // suit not in the replay
            new ReplayLinks.Candidate(3, "BRAVO", 13, at.AddSeconds(20), 202, 7),   // other stage
        };
        var links = ReplayLinks.For(r, results);
        var l = Assert.Single(links);
        Assert.Equal(10, l.ResultId);
        Assert.Equal(40, l.SecondsApart);
        Assert.Empty(ReplayLinks.For(r with { SavedAt = null }, results));
    }

    [Fact]
    public void Replay_save_time_is_real_utc_and_links_by_battle_end_like_the_pc_on_2026_11_24()
    {
        // Real values from the PC (PST): results at 21:20:33Z (230 s, stage 72) and 21:26:18Z (206 s, stage 68); the
        // stand-in saved 20261124_212532 and 20261124_213058 (m_SaveTimeUTC 21:25:32Z / 21:30:58Z).
        var first = Replay(new DateTimeOffset(2026, 11, 24, 21, 25, 32, TimeSpan.Zero), ("Kamille", 19), ("Amuro", 1), ("server", 326), ("Sayla", 330)) with { Stage = 72 };
        var second = Replay(new DateTimeOffset(2026, 11, 24, 21, 30, 58, TimeSpan.Zero), ("", 330), ("", 19), ("", 1), ("", 326)) with { Stage = 68 };
        var results = new[]
        {
            new ReplayLinks.Candidate(1, "server", 392, new DateTimeOffset(2026, 11, 24, 21, 20, 33, TimeSpan.Zero), 326, 72, 230),
            new ReplayLinks.Candidate(1, "server", 396, new DateTimeOffset(2026, 11, 24, 21, 26, 18, TimeSpan.Zero), 326, 68, 206),
            new ReplayLinks.Candidate(2, "Kamille", 393, new DateTimeOffset(2026, 11, 24, 21, 20, 33, TimeSpan.Zero), 19, 72, 230),
            new ReplayLinks.Candidate(2, "Kamille", 397, new DateTimeOffset(2026, 11, 24, 21, 26, 18, TimeSpan.Zero), 19, 68, 206),
        };
        var a = ReplayLinks.For(first, results);
        Assert.Equal(new long[] { 392, 393 }, a.Select(l => l.ResultId).OrderBy(x => x));
        Assert.All(a, l => Assert.Equal(69, l.SecondsApart));
        var b = ReplayLinks.For(second, results);
        Assert.Equal(new long[] { 396, 397 }, b.Select(l => l.ResultId).OrderBy(x => x));   // blank names still link by suit + stage
        // Same instant written with a local offset links the same way (no wall-clock reading).
        var local = first with { SavedAt = first.SavedAt!.Value.ToOffset(TimeSpan.FromHours(-8)) };
        Assert.Equal(2, ReplayLinks.For(local, results).Count);
        // Without the battle length, the result time alone is ~5 min early: no link rather than a wrong one.
        Assert.Empty(ReplayLinks.For(first, results.Select(c => c with { ElapsedSeconds = 0 })));
    }

    [Fact]
    public void Replays_page_shows_save_times_in_local_time()
    {
        var js = Asset("replays.js");
        Assert.DoesNotContain("timeZone: \"UTC\"", js);
        Assert.DoesNotContain("MF.inDates(state, x.savedAt, true)", js);
        Assert.Contains("MF.dayKey(d, false)", js);
    }

    [Fact]
    public void Two_equally_close_results_are_left_unlinked()
    {
        var at = new DateTimeOffset(2026, 11, 22, 9, 5, 0, TimeSpan.Zero);
        var r = Replay(at, ("ALPHA", 101));
        var results = new[] { new ReplayLinks.Candidate(1, "A", 1, at.AddSeconds(30), 101, 0), new ReplayLinks.Candidate(1, "A", 2, at.AddSeconds(-30), 101, 0) };
        Assert.Empty(ReplayLinks.For(r, results));
    }

    [Fact]
    public void Replays_page_has_tabs_filters_search_uploads_and_runtime_suit_pictures()
    {
        var html = Asset("replays.html");
        foreach (var t in new[] { "data-tab=\"replays\"", "data-tab=\"search\"", "data-tab=\"uploads\"", "data-rtab=\"uploads\"", "/replays.js" })
            Assert.Contains(t, html);
        var js = Asset("replays.js");
        Assert.Contains("type: \"date\"", Asset("matchfilter.js"));   // [2026-11-22] shared with Match history
        Assert.Contains("MF.dateBar(", js);
        Assert.Contains("My matches", js);
        Assert.Contains("My uploads", js);
        Assert.Contains("exvs2GamePic(\"suit\"", js);          // /api/img at runtime, from the operator's image folder
        Assert.Contains("addEventListener(\"toggle\"", js);    // pictures only when a replay is opened
        Assert.Contains("/history?card=", js);
        Assert.Contains("Best guess", js);
        Assert.DoesNotContain(".webp\"", js);                  // no bundled art paths
        Assert.Contains("/api/uploads", js);
        Assert.Contains("hl", Asset("history.js"));
        Assert.Contains("\"r\" + r.resultId", Asset("cardplay.js"));
        // owners reach the page for their own uploads
        Assert.Contains("[\"/replays\", \"Replays\", false, ", Asset("app.js"));
    }

    [Fact]
    public void Pre_battle_report_gives_suits_and_game_rtt_per_room_seat()
    {
        var store = new PreBattleStore();
        var now = DateTimeOffset.UtcNow;
        store.Note(new PreBattleStore.Report(now, 11, 101, 3, 4, new[] { new PreBattleStore.Peer(22, "PCB-B", 202, 81, 0, 0), new PreBattleStore.Peer(0, "PCB-C", 303, 40, 0, 0) }));
        var (suits, rtt) = store.ForRoom(7, new uint[] { 11 }, now.AddMinutes(-1));
        Assert.Equal(101u, suits[SeatKeys.Pilot(7, 11)]);
        Assert.Equal(202u, suits[SeatKeys.Pilot(7, 22)]);
        Assert.Equal(202u, suits[SeatKeys.Serial(7, "PCB-B")]);
        Assert.Equal(303u, suits[SeatKeys.Serial(7, "PCB-C")]);
        Assert.Equal(81u, rtt[SeatKeys.Pilot(7, 22)]);
        // older than the room → ignored
        Assert.Empty(store.ForRoom(7, new uint[] { 11 }, now.AddMinutes(1)).Suits);
    }

    [Fact]
    public void Current_room_labels_live_ping_source_and_shows_after_the_match_hints()
    {
        var js = Asset("room.js");
        Assert.Contains("to their server", js);   // [2026-12-06 room data] was "to matchmaker"
        Assert.Contains("cab to cab", js);
        Assert.Contains("Game ping", js);
        Assert.Contains("(pre-battle)", js);
        Assert.Contains("After the match", js);
        Assert.Contains("picked", js);
        var cs = File.ReadAllText(Path.Combine(Root(), "src/Exvs2.CardServer.Core/Game/GameService.cs"));
        Assert.Contains("MthdCheckCommunication: NotePreBattle(req)", cs);
    }

    [Fact]
    public void Current_room_netcode_cell_never_appends_null_and_unknown_ping_is_a_dash()
    {
        var js = Asset("room.js");
        // Element.append(null) renders the text "null": the pill list is filtered before append
        Assert.Contains(".filter(x => x != null).flatMap((x, i) => i ? [\" \", x] : [x])", js);
        Assert.DoesNotContain("Copies ×${n.redundancy}` }) : null);", js);
        Assert.DoesNotContain("${n.lossPercent != null ? n.lossPercent + \"%\" : dash}", js);
        Assert.Contains("s.pingMs === 0 && s.pingSource !== \"server\"", js);
        var cs = File.ReadAllText(Path.Combine(Root(), "src/Exvs2.CardServer/Web/ClientCurrentRoom.cs"));
        Assert.Contains("s.PingMs is int gm && gm > 0", cs);
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src"))) d = d.Parent;
        return d!.FullName;
    }
}
