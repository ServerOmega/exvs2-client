using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22 drops / ping] A player who drops out of a match ends the Current room view at once (post-match
/// screen, "Dropped out" on the right seats); a normal end or a carry-on pair never does. The bars tooltip gets the
/// matchmaker's last probe round trip ("42 ms to server").</summary>
public class ClientDropAndPingTests
{
    private const uint Room = 3396861957;
    private static readonly string[] Serials = { "SERIAL-AAAA-0001", "SERIAL-BBBB-0002", "SERIAL-CCCC-0003", "SERIAL-DDDD-0004" };

    private static RoomSnap Snap(uint room, uint pilotHere, params RoomSeat[] extra) => new(room, "free", false, "Server A", 4, new[]
    {
        new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 5, "wired", "stable", 1001, 2, 3, SeatKeys.Pilot(room, pilotHere), SeatKeys.Serial(room, Serials[0]), null, null, null, 12),
        new RoomSeat(1, false, false, "peer", "Server B", "MATE", false, "EU", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, 9000), SeatKeys.Serial(room, Serials[1])),
        new RoomSeat(2, false, false, "peer", "Server B", "PIERRE", false, "EU", 1, "wifi", "unstable", 1500, 0, 0, SeatKeys.Pilot(room, 9001), SeatKeys.Serial(room, Serials[2])),
        new RoomSeat(2, false, true, "cpu", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, null, null),
    }.Concat(extra).ToArray());

    private static JsonNode RoomOf(JsonNode full) => full["rooms"]!.AsArray().Single()!;
    private static bool Flag(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    [Fact]
    public void Parse_reads_the_dropped_seats_and_the_ended_room_and_older_replies_have_neither()
    {
        var (ans, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","ageSeconds":90,"ended":"drop","endedAgoSeconds":4.25,"seats":[
              {"side":1,"you":true,"home":"self","name":"ALPHA","pk":"aaaaaaaaaaaaaaaa"},
              {"side":2,"home":"peer","name":"PIERRE","pk":"cccccccccccccccc","dropped":true,"firstDrop":true},
              {"side":2,"cpu":true,"home":"cpu","dropped":true}
            ]}}
            """)!.AsObject());
        Assert.Equal(RoomAnswer.InRoom, ans);
        Assert.Equal("drop", room!.Ended);
        Assert.InRange(room.EndedAgoSeconds!.Value, 4.1, 4.4);
        Assert.Equal(new[] { false, true, false }, room.Seats.Select(s => s.Dropped).ToArray());   // a CPU never "drops"
        Assert.Equal(new[] { false, true, false }, room.Seats.Select(s => s.FirstDrop).ToArray());
        // a snapshot copy keeps the drop and who was first (they are not live numbers)
        Assert.True(room.Seats[1].WithoutLive().Dropped);
        Assert.True(room.Seats[1].WithoutLive().FirstDrop);

        var (_, old) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","ended":"something","seats":[{"side":1,"home":"self","name":"ALPHA"}]}}
            """)!.AsObject());
        Assert.Null(old!.Ended);
        Assert.False(old.Seats.Single().Dropped);
        Assert.DoesNotContain("dropped", JsonSerializer.Serialize(old.Seats.Single()));
    }

    [Fact]
    public async Task The_games_failed_match_report_ends_the_room_marks_who_dropped_and_tells_the_matchmaker_keys_only()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 541, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var watch = c.Rt.Parity.Room;
        var reports = new List<(long Card, uint Room, string Pk, IReadOnlyList<string> Dropped)>();
        watch.DropReportOverride = (card, room, pk, dropped) => { lock (reports) reports.Add((card, room, pk, dropped)); return Task.FromResult(true); };
        var now = DateTimeOffset.UtcNow;
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(Room, a.Pilot), now);
        Assert.Equal("live", RoomOf(await c.Get("api/room/current"))["state"]!.GetValue<string>());
        var revision = ctx.Cards.FindById(a.Id)!.Revision;

        // the cab here says the match failed and blames PIERRE (pilot 9001)
        var cab = new FakeCab();
        var req = cab.R(MethodType.MthdSaveFailedBattleLogOn);
        var f = ProtoRequired.Fill(new Request.Types.SaveFailedBattleLogOn { PilotId = a.Pilot, PlayedAt = (ulong)now.ToUnixTimeSeconds(), RoomId = Room, MyFaultFlag = false, LocId = "TESTLOC0" });
        f.Pilots.Add(ProtoRequired.Fill(new Request.Types.SaveFailedBattleLogOn.Types.PilotGroup { PilotId = a.Pilot, LocId = "TESTLOC0", MyFaultFlag = false }));
        f.Pilots.Add(ProtoRequired.Fill(new Request.Types.SaveFailedBattleLogOn.Types.PilotGroup { PilotId = 9001, LocId = "OTHERLOC", MyFaultFlag = true }));
        req.SaveFailedBattleLogOn = f;
        using (var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") })
        using (var content = new ByteArrayContent(MessageExtensions.ToByteArray(req)))
        {
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-protobuf");
            var resp = await game.PostAsync("", content);
            resp.EnsureSuccessStatusCode();
            var r = Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
            Assert.NotNull(r.SaveFailedBattleLogOn);   // the game still hears "saved"
        }

        var room = RoomOf(await c.Get("api/room/current"));
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        Assert.Equal("drop", room["ended"]!.GetValue<string>());
        var seats = room["seats"]!.AsArray();
        Assert.Equal(new[] { false, false, true, false }, seats.Select(s => Flag(s!["dropped"])).ToArray());
        Assert.Equal(new[] { false, false, true, false }, seats.Select(s => Flag(s!["firstDrop"])).ToArray());
        var text = room.ToJsonString();
        foreach (var s in Serials) Assert.DoesNotContain(s, text);
        Assert.DoesNotContain("9001", text);

        // the matchmaker is told: per-room keys only
        var rep = Assert.Single(reports);
        Assert.Equal((a.Id, Room, SeatKeys.Pilot(Room, a.Pilot)), (rep.Card, rep.Room, rep.Pk));
        Assert.Equal(new[] { SeatKeys.Pilot(Room, 9001) }, rep.Dropped);
        // nothing saved: the card did not change
        Assert.Equal(revision, ctx.Cards.FindById(a.Id)!.Revision);

        // an older matchmaker still says "in this room" (no "ended"): the view stays finished, the seat stays marked
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(Room, a.Pilot), now.AddSeconds(5));
        room = RoomOf(await c.Get("api/room/current"));
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        Assert.True(Flag(room["seats"]![2]!["dropped"]));
        // the remembered room keeps the drop for the match history
        Assert.True(watch.Snapshots.Count > 0);
    }

    [Fact]
    public async Task The_cabs_own_fault_marks_its_own_seat()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 542, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var watch = c.Rt.Parity.Room;
        IReadOnlyList<string>? sent = null;
        watch.DropReportOverride = (_, _, _, d) => { sent = d; return Task.FromResult(true); };
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(Room, a.Pilot), DateTimeOffset.UtcNow);
        watch.FailedBattle(new Core.Game.FailedBattle(a.Pilot, Room, true, Array.Empty<uint>(), DateTimeOffset.UtcNow));
        var seats = RoomOf(await c.Get("api/room/current"))["seats"]!.AsArray();
        Assert.Equal(new[] { true, false, false, false }, seats.Select(s => Flag(s!["dropped"])).ToArray());
        Assert.Equal(new[] { true, false, false, false }, seats.Select(s => Flag(s!["firstDrop"])).ToArray());
        Assert.Equal(new[] { SeatKeys.Pilot(Room, a.Pilot) }, sent);
    }

    [Fact]
    public async Task A_normal_end_a_re_card_and_a_carry_on_pair_are_never_flagged()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 543, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var watch = c.Rt.Parity.Room;
        var reports = 0;
        watch.DropReportOverride = (_, _, _, _) => { Interlocked.Increment(ref reports); return Task.FromResult(true); };
        var now = DateTimeOffset.UtcNow;
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(Room, a.Pilot), now);
        // the match ends normally: the losers card out (not in a room) about a minute later
        watch.ResultSaved(a.Id);
        watch.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(60));
        var room = RoomOf(await c.Get("api/room/current"));
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        Assert.True(room["ended"] is null || room["ended"]!.GetValueKind() == JsonValueKind.Null);
        Assert.All(room["seats"]!.AsArray(), s => Assert.False(Flag(s!["dropped"])));

        // the winners carry on together about 30 s later: a new room, live, nobody flagged
        const uint next = Room + 7;
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(next, a.Pilot), now.AddSeconds(90));
        var rooms = (await c.Get("api/room/current"))["rooms"]!.AsArray();
        var live = rooms.Single(r => r!["state"]!.GetValue<string>() == "live")!;
        Assert.All(live["seats"]!.AsArray(), s => Assert.False(Flag(s!["dropped"])));
        Assert.DoesNotContain("\"drop\"", rooms.ToJsonString());
        Assert.Equal(0, reports);
    }

    [Fact]
    public async Task A_room_the_matchmaker_ended_with_a_drop_opens_as_the_post_match_view()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 544, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var watch = c.Rt.Parity.Room;
        var pushed = new List<uint>();
        watch.NewGameOverride = id => pushed.Add(id);
        var now = DateTimeOffset.UtcNow;
        var snap = Snap(Room, a.Pilot);
        watch.Apply(a.Id, RoomAnswer.InRoom, snap, now);
        Assert.Equal(new[] { Room }, pushed);
        // another server's Client (or the matchmaker itself) saw MATE drop: the next view says so
        var ended = snap with { Ended = "drop", EndedAgoSeconds = 2, Seats = snap.Seats.Select((s, i) => i == 1 ? s with { Dropped = true } : s).ToList() };
        watch.Apply(a.Id, RoomAnswer.InRoom, ended, now.AddSeconds(5));
        var room = RoomOf(await c.Get("api/room/current"));
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        Assert.Equal("drop", room["ended"]!.GetValue<string>());
        Assert.True(Flag(room["seats"]![1]!["dropped"]));
        Assert.True(Flag(room["seats"]![1]!["firstDrop"]));   // the only dropped seat
        Assert.True(room["seats"]![0]!["serverRttMs"] is null || room["seats"]![0]!["serverRttMs"]!.GetValueKind() == JsonValueKind.Null);   // live numbers only while live
        // a later view without the flag (another card's view) does not un-mark it, and no new-game push happens
        watch.Apply(a.Id, RoomAnswer.InRoom, snap with { Ended = "drop" }, now.AddSeconds(8));
        Assert.True(Flag(RoomOf(await c.Get("api/room/current"))["seats"]![1]!["dropped"]));
        Assert.Equal(new[] { Room }, pushed);
    }

    [Fact]
    public async Task Live_seats_carry_the_matchmakers_probe_round_trip_for_the_tooltip()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 545, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(Room, a.Pilot), DateTimeOffset.UtcNow);
        var seats = RoomOf(await c.Get("api/room/current"))["seats"]!.AsArray();
        Assert.Equal(12, seats[0]!["serverRttMs"]!.GetValue<int>());
        Assert.True(seats[1]!["serverRttMs"] is null || seats[1]!["serverRttMs"]!.GetValueKind() == JsonValueKind.Null);
    }

    [Fact]
    public void Player_rows_keep_the_ping_only_next_to_measured_bars()
    {
        var row = PlayerListClient.Clean(JsonNode.Parse("""{"name":"ALPHA","state":"idle","connection":"wired","bars":4,"rttMs":42}""")!.AsObject());
        Assert.Equal(42, row.RttMs);
        Assert.Contains("\"rttMs\":42", JsonSerializer.Serialize(row, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var none = PlayerListClient.Clean(JsonNode.Parse("""{"name":"B","state":"idle","bars":0,"rttMs":42}""")!.AsObject());
        Assert.Null(none.RttMs);
        Assert.DoesNotContain("rttMs", JsonSerializer.Serialize(none, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var old = PlayerListClient.Clean(JsonNode.Parse("""{"name":"C","state":"idle","bars":3}""")!.AsObject());
        Assert.Null(old.RttMs);
        Assert.Null(PlayerListClient.Clean(JsonNode.Parse("""{"name":"D","bars":3,"rttMs":999999}""")!.AsObject()).RttMs);

        Assert.Equal(42, ClientParity.RttOf(new ConnReply(true, 0, null, 0, "wired", "wired", "anyone", "ok", 0, 0, 0, 5, 0) { Bars = 4, RttMs = 41.6 }));
        Assert.Null(ClientParity.RttOf(new ConnReply(true, 0, null, 0, "wired", "wired", "anyone", "ok", 0, 0, 0, 5, 0) { Bars = 0, RttMs = 41.6 }));
        Assert.Null(ClientParity.RttOf(null));
    }

    [Fact]
    public void Pages_show_the_ping_the_drop_markers_and_the_new_never_widen_note_in_every_language()
    {
        static string Asset(string n) => ClientWeb.Asset(n) is { } b ? Encoding.UTF8.GetString(b)
            : File.ReadAllText(Path.Combine(Root(), "src/Exvs2.CardServer/Web/wwwroot", n));
        var app = Asset("app.js");
        Assert.Contains("ms to server`", app);
        Assert.Contains("exvs2QIcon(r.bars, r.connection, r.rttMs)", Asset("parity.js"));
        var room = Asset("room.js");
        Assert.Contains("exvs2QIcon(s.bars, s.connection, s.serverRttMs)", room);
        Assert.Contains("Disconnected", room);
        Assert.Contains("room-sync-alert", room);
        Assert.Contains("r.ended === \"drop\"", room);
        Assert.Contains("first-drop", room);
        Assert.Contains("Disconnected first", room);
        Assert.Contains("Match cancelled: ", room);
        Assert.Contains("banner bad", room);
        var hist = Asset("cardplay.js");
        Assert.Contains("first-drop", hist);
        Assert.Contains("Match cancelled: ", hist);
        var card = Asset("cardedit.js");
        Assert.DoesNotContain("stays wired only and never opens to Wi-Fi", card);
        Assert.Contains("Servers older than this version keep it wired only.", card);
        var en = JsonNode.Parse(Asset("i18n/en.json"))!.AsObject();
        string[] keys = { "app.x_ms_to_server", "cardedit.never_widen_keeps_bars_and_region", "room.dropped_out", "room.match_ended_early", "room.match_ended_x_dropped_out", "room.match_ended_a_player_dropped_out", "room.disconnected_or_failed_to_load", "room.the_game_saved_no_result", "room.disconnected_first", "room.match_cancelled", "room.match_cancelled_x_disconnected", "room.match_cancelled_a_player_dropped_out" };
        foreach (var loc in new[] { "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(Asset($"i18n/{loc}.json"))!.AsObject();
            foreach (var k in keys)
            {
                Assert.False(string.IsNullOrWhiteSpace(t[k]?.GetValue<string>()), $"{loc} {k}");
                Assert.NotEqual(en[k]!.GetValue<string>(), t[k]!.GetValue<string>());
            }
        }
    }

    [Fact]
    public async Task Two_reports_the_earlier_lone_seat_stays_first_and_the_other_only_gets_the_pill()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 546, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var watch = c.Rt.Parity.Room;
        watch.DropReportOverride = (_, _, _, _) => Task.FromResult(true);
        var t0 = DateTimeOffset.UtcNow;
        watch.Now = () => t0;
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(Room, a.Pilot), t0);
        // first report: PIERRE only
        watch.FailedBattle(new Core.Game.FailedBattle(a.Pilot, Room, false, new uint[] { 9001 }, t0));
        var seats = RoomOf(await c.Get("api/room/current"))["seats"]!.AsArray();
        Assert.True(Flag(seats[2]!["dropped"]));
        Assert.True(Flag(seats[2]!["firstDrop"]));
        Assert.False(Flag(seats[0]!["dropped"]));
        // later report: this cab also blames itself
        watch.Now = () => t0.AddSeconds(2);
        watch.FailedBattle(new Core.Game.FailedBattle(a.Pilot, Room, true, new uint[] { 9001 }, t0.AddSeconds(2)));
        seats = RoomOf(await c.Get("api/room/current"))["seats"]!.AsArray();
        Assert.True(Flag(seats[0]!["dropped"]));
        Assert.False(Flag(seats[0]!["firstDrop"]));
        Assert.True(Flag(seats[2]!["firstDrop"]));
        Assert.True(watch.Snapshots.Find(Room, t0.ToUnixTimeSeconds())!.Seats.Single(s => s.Name == "PIERRE").FirstDrop);
    }

    [Fact]
    public async Task A_first_report_that_names_two_seats_does_not_pick_a_first_drop()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 547, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var watch = c.Rt.Parity.Room;
        watch.DropReportOverride = (_, _, _, _) => Task.FromResult(true);
        var now = DateTimeOffset.UtcNow;
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(Room, a.Pilot), now);
        watch.FailedBattle(new Core.Game.FailedBattle(a.Pilot, Room, true, new uint[] { 9001 }, now));
        var seats = RoomOf(await c.Get("api/room/current"))["seats"]!.AsArray();
        Assert.True(Flag(seats[0]!["dropped"]));
        Assert.True(Flag(seats[2]!["dropped"]));
        Assert.False(Flag(seats[0]!["firstDrop"]));
        Assert.False(Flag(seats[2]!["firstDrop"]));
    }

    [Fact]
    public async Task The_matchmakers_firstDrop_wins_over_a_local_guess()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 548, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        var snap = Snap(Room, a.Pilot);
        // older matchmaker / no firstDrop yet, then the matchmaker says MATE (index 1) dropped first, PIERRE also dropped
        var ended = snap with
        {
            Ended = "drop",
            Seats = snap.Seats.Select((s, i) => i == 1 ? s with { Dropped = true, FirstDrop = true } : i == 2 ? s with { Dropped = true } : s).ToList(),
        };
        watch.Apply(a.Id, RoomAnswer.InRoom, ended, now);
        var seats = RoomOf(await c.Get("api/room/current"))["seats"]!.AsArray();
        Assert.True(Flag(seats[1]!["firstDrop"]));
        Assert.True(Flag(seats[2]!["dropped"]));
        Assert.False(Flag(seats[2]!["firstDrop"]));
    }

    [Fact]
    public void Parse_of_an_older_matchmaker_marks_the_only_dropped_seat_as_first()
    {
        var (_, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","ended":"drop","seats":[
              {"side":1,"you":true,"home":"self","name":"ALPHA","pk":"aaaaaaaaaaaaaaaa"},
              {"side":2,"home":"peer","name":"PIERRE","pk":"cccccccccccccccc","dropped":true}
            ]}}
            """)!.AsObject());
        Assert.True(room!.Seats[1].Dropped);
        Assert.True(room.Seats[1].FirstDrop);
        Assert.False(room.Seats[0].FirstDrop);
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src"))) d = d.Parent;
        return d!.FullName;
    }
}
