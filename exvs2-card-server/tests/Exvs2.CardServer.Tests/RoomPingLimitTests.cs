using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13 ping limit] The game redoes the entry when its pre-battle ping check is over its limit (udp_hp_result
/// RTT out of limit). Current room says so on the seat ("Ping too high") with one plain line, keeps the pre-battle ping on a finished
/// room, the hook log reader understands the direct-path "peer address N" lines and reads back far enough, and the Client tells
/// its matchmaker the pre-battle pings.</summary>
public class RoomPingLimitTests
{
    private const uint Room = 3396861958;

    private static RoomSeat Seat(uint pilot, string name, bool you = false) =>
        new(1, you, false, "peer", "Server A", name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, pilot), SeatKeys.Serial(Room, "SERIAL-" + pilot));

    private static RoomSnap Snap(params RoomSeat[] seats) => new(Room, "free", false, null, 30, seats);

    private static async Task<JsonNode> RoomOf(TestClient c, long cardId, RoomSnap snap)
    {
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(cardId, RoomAnswer.InRoom, snap, now);
        c.Rt.Parity.Room.Apply(cardId, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        return (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
    }

    private static JsonNode SeatOf(JsonNode room, string n) => room["seats"]!.AsArray().Single(s => s!["name"]?.GetValue<string>() == n)!;

    private static PreBattleStore.Report Pre(uint pilot, int udpHp, params (uint Pilot, uint Rtt)[] peers) =>
        new(DateTimeOffset.UtcNow, pilot, 0, 0, 0, peers.Select(p => new PreBattleStore.Peer(p.Pilot, "SERIAL-" + p.Pilot, 0, p.Rtt, 0, 0)).ToList(), udpHp, 1, 3);

    [Fact]
    public async Task A_room_the_game_refused_for_ping_names_the_far_player_and_keeps_the_ping()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 591, "KIRA");
        c.Rt.Parity.Here.Seen(a.Id);
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, PreBattleStore.UdpHpRttOutOfLimit, (9000, 16), (9001, 282), (9002, 266)));
        var snap = Snap(Seat(a.Pilot, "KIRA", you: true), Seat(9000, "MATE"), Seat(9001, "RJ_Savage"), Seat(9002, "Larper")) with { EndReason = "failed" };
        var room = await RoomOf(c, a.Id, snap);
        var rj = SeatOf(room, "RJ_Savage");
        Assert.Equal("Ping too high", rj["issue"]!["pill"]!.GetValue<string>());
        Assert.Equal(282u, rj["preRttMs"]!.GetValue<uint>());          // kept on a finished room
        Assert.Null(SeatOf(room, "Larper")["issue"]);                 // 266 ms is under the game's 300 ms
        Assert.Null(SeatOf(room, "MATE")["issue"]);
        var lines = room["issueLines"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("Ping to RJ_Savage was too high to start (about 280 ms).", lines);
        Assert.DoesNotContain(ClientRoomIssues.UnnamedLine, lines);
        Assert.DoesNotContain("SERIAL", room.ToJsonString());
    }

    [Fact]
    public async Task Ping_limit_with_every_reported_ping_just_under_the_limit_names_the_farthest_player()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 592, "KIRA");
        c.Rt.Parity.Here.Seen(a.Id);
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, PreBattleStore.UdpHpRttOutOfLimit, (9000, 16), (9001, 270), (9002, 262)));
        var snap = Snap(Seat(a.Pilot, "KIRA", you: true), Seat(9000, "MATE"), Seat(9001, "RJ_Savage"), Seat(9002, "Larper")) with { EndReason = "failed" };
        var room = await RoomOf(c, a.Id, snap);
        Assert.Equal("ping", SeatOf(room, "RJ_Savage")["issue"]!["code"]!.GetValue<string>());
        Assert.Null(SeatOf(room, "Larper")["issue"]);
        Assert.Contains("Ping to RJ_Savage was too high to start (about 270 ms).", room["issueText"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_good_check_under_the_limit_says_nothing_about_ping()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 593, "KIRA");
        c.Rt.Parity.Here.Seen(a.Id);
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 0, (9000, 40), (9001, 120)));
        var snap = Snap(Seat(a.Pilot, "KIRA", you: true), Seat(9000, "MATE"), Seat(9001, "RJ_Savage")) with { EndReason = "failed" };
        var room = await RoomOf(c, a.Id, snap);
        Assert.Null(SeatOf(room, "RJ_Savage")["issue"]);
        Assert.Equal(120u, SeatOf(room, "RJ_Savage")["preRttMs"]!.GetValue<uint>());
    }

    [Fact]
    public void Store_keeps_the_result_and_nat_types_as_words()
    {
        var s = new PreBattleStore();
        s.Note(Pre(7, PreBattleStore.UdpHpRttOutOfLimit, (8, 310)));
        var r = s.Of(7, DateTimeOffset.UtcNow.AddMinutes(-1))!;
        Assert.Equal("ping-limit", PreBattleStore.HpWord(r.UdpHp));
        Assert.Equal("open", PreBattleStore.NatWord(r.NatMapping));
        Assert.Equal("address-port", PreBattleStore.NatWord(r.NatFiltering));
        Assert.Equal(300u, PreBattleStore.PingLimit(0));
        Assert.Equal(500u, PreBattleStore.PingLimit(500));
        var over = s.OverLimit(Room, new uint[] { 7 }, DateTimeOffset.UtcNow.AddMinutes(-1), 300);
        Assert.Equal(310u, over[SeatKeys.Pilot(Room, 8)]);
        var rtts = s.PeerRtts(Room, 7, DateTimeOffset.UtcNow.AddMinutes(-1))!;
        Assert.Equal((SeatKeys.Serial(Room, "SERIAL-8"), 310), Assert.Single(rtts));
    }

    [Fact]
    public void Hook_lines_without_a_relay_grant_name_a_peer_address_and_count_as_unmatched()
    {
        var f = HookRoomLog.Parse("2026-12-12 18:55:56.827 FastRoomFail: can't hear seat peer address 1 (it went silent on the direct path; no relay grant, so the matchmaker is not told); the connection step ends now (the game's own connection-failed path) and the matchmaker is told");
        var fail = Assert.Single(f.Fails);
        Assert.True(fail.Unmapped);
        Assert.Empty(fail.Seats);
        Assert.Equal("silent", fail.Kind);
        var memo = new HookRoomMemo(DateTimeOffset.UtcNow, "k", "folder", null, f.Fails, null);
        var (bySeat, unmatched) = ClientRoomIssues.LocalIssues(Snap(Seat(1, "A", you: true), Seat(2, "B")), new[] { memo });
        Assert.Empty(bySeat);
        Assert.True(unmatched);
        // the relay form still parses as before
        Assert.Equal(new[] { 2, 3 }, Assert.Single(HookRoomLog.Parse("2026-12-12 18:55:56.827 FastRoomFail: can't hear seat 2,3 (it went silent); x").Fails).Seats);
    }

    [Fact]
    public void Hook_log_is_read_back_far_enough_to_cover_the_room()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hookroomlog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var start = new DateTime(2026, 12, 13, 22, 14, 0);
            using (var w = new StreamWriter(Path.Combine(dir, "xinput-hook.log")))
            {
                w.Write($"{start:yyyy-MM-dd HH:mm:ss.fff} FastRoomFail: can't hear seat 2 (it went silent); the connection step ends now\r\n");
                for (var i = 1; i <= 6000; i++)   // ~600 KB of chatter after it (the hook writes a line or more a second)
                    w.Write($"{start.AddMilliseconds(i * 50):yyyy-MM-dd HH:mm:ss.fff} FastRoomFail diag: practice wait +{i}.0s: mediator 'all members present, running', expects 2 members\r\n");
            }
            Assert.Empty(HookRoomLog.Read(dir).Fails);                                   // the last chunk only
            Assert.Single(HookRoomLog.Read(dir, start.AddSeconds(-30)).Fails);          // back to the room's start
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    [Fact]
    public async Task Pre_battle_pings_go_to_the_matchmaker_with_the_reporter_key_and_no_ids()
    {
        var h = new Capture();
        var client = new CurrentRoomClient(h);
        var pk = SeatKeys.Pilot(Room, 7);
        var sk = SeatKeys.Serial(Room, "SERIAL-8");
        Assert.True(await client.ReportPingsAsync("http://192.0.2.10:5000", "s", Room, Array.Empty<(string, int, int?)>(), CancellationToken.None, pk: pk, preBattle: new[] { (sk, 282) }));
        var j = JsonNode.Parse(h.Body!)!;
        Assert.Equal(pk, j["pk"]!.GetValue<string>());
        var seat = j["seats"]!.AsArray().Single()!;
        Assert.Equal(sk, seat["sk"]!.GetValue<string>());
        Assert.Equal(282, seat["rttMs"]!.GetValue<int>());      // older matchmakers: an ordinary sample
        Assert.Equal(282, seat["preRttMs"]!.GetValue<int>());
        Assert.DoesNotContain("SERIAL", h.Body);
    }

    [Fact]
    public async Task Each_new_pre_battle_check_is_reported_once()
    {
        await using var c = await TestClient.Start();
        var watch = c.Rt.Parity.Room;
        var store = new PreBattleStore();
        var sent = new List<(uint Room, string Pk, int N)>();
        watch.PreBattleOverride = store;
        watch.PreBattleReportOverride = (_, room, pk, rtts) => sent.Add((room, pk, rtts.Count));
        store.Note(Pre(7, PreBattleStore.UdpHpRttOutOfLimit, (8, 282), (9, 266)));
        var since = DateTimeOffset.UtcNow.AddMinutes(-3);
        watch.MaybeReportPreBattle(Room, new uint[] { 7 }, since);
        watch.MaybeReportPreBattle(Room, new uint[] { 7 }, since);   // same check: not again
        Assert.Equal((Room, SeatKeys.Pilot(Room, 7), 2), Assert.Single(sent));
        store.Note(Pre(7, PreBattleStore.UdpHpRttOutOfLimit, (8, 290)) with { At = DateTimeOffset.UtcNow.AddSeconds(1) });
        watch.MaybeReportPreBattle(Room, new uint[] { 7 }, since);   // the game redid the entry: a new check
        Assert.Equal(2, sent.Count);
    }

    // the post override goes in before the room and the check exist: the watch's own loop may poll at any time
    private static async Task<(TestClient C, CurrentRoomWatch Watch, PreBattleStore Store, uint Pilot, long CardId)> Background(int n,
        Func<string, string, uint, string, IReadOnlyList<(string Sk, int RttMs)>, Task<bool>> post)
    {
        var (c, _) = await ParityWebTests.Start();
        var watch = c.Rt.Parity.Room;
        watch.PreBattlePostOverride = post;
        var store = new PreBattleStore();
        watch.PreBattleOverride = store;
        var card = await CurrentRoomTests.MakeCard(c, n, "KIRA");
        watch.FetchOverride = (_, _, _) => Task.FromResult((RoomAnswer.InRoom, (RoomSnap?)Snap(Seat(card.Pilot, "KIRA", you: true), Seat(8, "FAR"))));
        store.Note(Pre(card.Pilot, PreBattleStore.UdpHpRttOutOfLimit, (8, 312)));
        c.Rt.Parity.Here.Seen(card.Id);
        return (c, watch, store, card.Pilot, card.Id);
    }

    [Fact]
    public async Task Pre_battle_pings_reach_the_matchmaker_without_a_room_view_open()
    {
        // [2026-12-21 ping filters] they were only sent while someone had the full Current room view open
        var sent = new List<(string Url, string Pk, int N)>();
        var (c, watch, _, pilot, cardId) = await Background(594, (url, _, _, pk, rtts) => { lock (sent) sent.Add((url, pk, rtts.Count)); return Task.FromResult(true); });
        await using var d = c;
        await watch.PollOnceAsync(CancellationToken.None);
        await watch.PollOnceAsync(CancellationToken.None);   // same check: not again
        var s = Assert.Single(sent);
        Assert.Equal(c.Rt.Parity.PresenceTarget(cardId)!.Value.Url, s.Url);
        Assert.Equal((SeatKeys.Pilot(Room, pilot), 1), (s.Pk, s.N));
    }

    [Fact]
    public async Task A_pre_battle_report_the_matchmaker_did_not_take_is_sent_again_a_bounded_number_of_times()
    {
        // [2026-12-21 ping filters] it was marked as sent before the post, so one lost post lost the check for good
        var answers = new Queue<bool>(new[] { false, true });
        var never = false;
        var calls = 0;
        var (c, watch, store, pilot, _) = await Background(595, (_, _, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            lock (answers) return Task.FromResult(!Volatile.Read(ref never) && (answers.Count == 0 || answers.Dequeue()));
        });
        await using var d = c;
        for (var i = 0; i < 4; i++) await watch.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, Volatile.Read(ref calls));                // lost once, taken on the next round, then not again
        // a matchmaker that never takes it (an older one answering 404) is not asked forever
        Volatile.Write(ref never, true);
        store.Note(Pre(pilot, PreBattleStore.UdpHpRttOutOfLimit, (8, 330)) with { At = DateTimeOffset.UtcNow.AddSeconds(1) });
        for (var i = 0; i < CurrentRoomWatch.PreBattleTries + 3; i++) await watch.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2 + CurrentRoomWatch.PreBattleTries, Volatile.Read(ref calls));
    }
}
