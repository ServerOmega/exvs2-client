using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13 room ipv6 tag] A small "No IPv6" tag next to a player who had trouble in the room and whose PC has no usable IPv6, seen by
/// every player of the room: each Client tells its matchmaker a yes / no for its own cabs (the hook's word first, then the network adapters),
/// the matchmaker adds it to the seat, and Current room shows the tag. An older matchmaker or Client means "not reported": no tag.</summary>
public class RoomIpv6TagTests
{
    private const uint Room = 3396861957;

    private static RoomSeat Seat(uint pilot, string name, bool you = false, int? slot = 1) =>
        new(1, you, false, "peer", "Server A", name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, pilot), SeatKeys.Serial(Room, "SERIAL-" + pilot)) { RelaySlot = slot };

    private static RoomSnap Snap(params RoomSeat[] seats) => new(Room, "free", false, null, 30, seats);

    private static async Task<JsonNode> RoomOf(TestClient c, long cardId, RoomSnap snap, bool finish = true)
    {
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(cardId, RoomAnswer.InRoom, snap, now);
        if (finish) c.Rt.Parity.Room.Apply(cardId, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        return (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
    }

    private static JsonNode SeatOf(JsonNode room, string n) => room["seats"]!.AsArray().Single(s => s!["name"]?.GetValue<string>() == n)!;
    private static bool Tag(JsonNode room, string n) => SeatOf(room, n)["noIpv6"]!.GetValue<bool>();

    // ---- what the matchmaker says ----

    [Fact]
    public void Parse_reads_a_yes_or_no_and_treats_anything_else_as_not_reported()
    {
        var (_, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","ageSeconds":9,"seats":[
              {"side":1,"you":true,"home":"self","name":"ALPHA","pk":"aaaaaaaaaaaaaaaa","ipv6":true},
              {"side":1,"home":"peer","name":"MATE","pk":"bbbbbbbbbbbbbbbb","ipv6":false},
              {"side":2,"home":"peer","name":"PIERRE","pk":"cccccccccccccccc","ipv6":"2001:db8::1"},
              {"side":2,"home":"peer","name":"ODD","pk":"eeeeeeeeeeeeeeee","ipv6":1},
              {"side":2,"home":"peer","name":"OLD","pk":"dddddddddddddddd"}
            ]}}
            """)!.AsObject());
        Assert.True(room!.Seats[0].Ipv6);
        Assert.False(room.Seats[1].Ipv6);
        Assert.Null(room.Seats[2].Ipv6);   // text is never taken (and never kept)
        Assert.Null(room.Seats[3].Ipv6);
        Assert.Null(room.Seats[4].Ipv6);   // an older matchmaker sends nothing
        Assert.DoesNotContain("2001", JsonSerializer.Serialize(room));
    }

    [Fact]
    public void A_snapshot_keeps_the_flag_and_an_unreported_seat_adds_no_field()
    {
        var seat = Seat(1, "ALPHA") with { Ipv6 = false };
        Assert.Contains("\"ipv6\":false", JsonSerializer.Serialize(seat.WithoutLive()));
        Assert.DoesNotContain("ipv6", JsonSerializer.Serialize(Seat(1, "ALPHA").WithoutLive()));
    }

    // ---- the tag on the page ----

    [Fact]
    public async Task Only_a_seat_that_had_trouble_and_has_no_ipv6_gets_the_tag_and_everyone_sees_it()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 581, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Ipv6 = true },
            Seat(9000, "MATE") with { Ipv6 = false, Issues = new[] { "dead" }, DeadKind = "silent" },       // trouble, no IPv6: tagged
            Seat(9001, "PIERRE") with { Ipv6 = true, Issues = new[] { "dead" }, DeadKind = "silent" },      // trouble, has IPv6
            Seat(9002, "LUC") with { Ipv6 = false },                                                         // no IPv6 but no trouble
            Seat(9003, "OLD") with { Issues = new[] { "noshow_fetch" } }) with { EndReason = "failed" };      // trouble, not reported (older Client)
        var room = await RoomOf(c, a.Id, snap);
        Assert.True(Tag(room, "MATE"));
        Assert.False(Tag(room, "PIERRE"));
        Assert.False(Tag(room, "LUC"));
        Assert.False(Tag(room, "OLD"));
        Assert.False(Tag(room, "ALPHA"));
    }

    [Fact]
    public async Task A_pair_that_could_not_connect_and_a_router_word_count_as_trouble()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 582, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var pairWith = SeatKeys.Pilot(Room, 9000);
        var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Ipv6 = true },
            Seat(9000, "MATE") with { Ipv6 = false, Issues = new[] { "pair" }, PairWith = SeatKeys.Pilot(Room, a.Pilot) },
            Seat(9001, "PIERRE") with { Ipv6 = false, Issues = new[] { "port_closed" } }) with { EndReason = "failed" };
        var room = await RoomOf(c, a.Id, snap);
        Assert.True(Tag(room, "MATE"));
        Assert.True(Tag(room, "PIERRE"));   // an older matchmaker sends router words on every seat: still a seat with trouble
        Assert.NotNull(pairWith);
    }

    [Fact]
    public async Task A_room_that_was_played_shows_no_tag()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 583, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var snap = Snap(Seat(a.Pilot, "ALPHA", you: true), Seat(9000, "MATE") with { Ipv6 = false, Issues = new[] { "dead" }, DeadKind = "silent" }) with { EndReason = "played" };
        var room = await RoomOf(c, a.Id, snap);
        Assert.False(Tag(room, "MATE"));
    }

    [Fact]
    public async Task Your_own_seat_falls_back_to_this_pcs_own_answer_when_the_matchmaker_is_older_but_other_seats_never_do()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 584, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        try
        {
            ClientRoomIssues.Ipv6Override = () => false;
            var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "dead" }, DeadKind = "unreachable" },
                Seat(9000, "MATE") with { Issues = new[] { "dead" }, DeadKind = "silent" }) with { EndReason = "failed" };
            var room = await RoomOf(c, a.Id, snap);
            Assert.True(Tag(room, "ALPHA"));
            Assert.False(Tag(room, "MATE"));   // another PC's answer is never guessed from this one

            ClientRoomIssues.Ipv6Override = () => true;
            Assert.False(Tag(await RoomOf(c, a.Id, snap), "ALPHA"));
            ClientRoomIssues.Ipv6Override = () => null;
            Assert.False(Tag(await RoomOf(c, a.Id, snap), "ALPHA"));
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    [Fact]
    public async Task A_finished_room_keeps_the_flag_a_live_view_had_when_the_final_view_has_none()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 585, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(Seat(a.Pilot, "ALPHA", you: true), Seat(9000, "MATE") with { Ipv6 = false }), now);
        // the room fails: the final view carries the words but (say, its report expired) no flag
        var ended = Snap(Seat(a.Pilot, "ALPHA", you: true), Seat(9000, "MATE") with { Issues = new[] { "dead" }, DeadKind = "silent", Dropped = true }) with { Ended = "drop", EndReason = "drop" };
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, ended, now.AddSeconds(5));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.True(Tag(room, "MATE"));
    }

    // ---- what this Client says ----

    private static HookRoomMemo Memo(uint pilot, bool? has) =>
        new(DateTimeOffset.UtcNow, SeatKeys.Serial(Room, "SERIAL-" + pilot), "folder", null, Array.Empty<HookRoomLog.Fail>(), has);

    [Fact]
    public async Task The_hooks_word_is_said_first_then_the_adapters_and_unknown_is_never_sent_nor_repeated_within_20_seconds()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 586, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var said = new List<(uint Room, (string Sk, bool Has)[] Rows)>();
        watch.Ipv6ReportOverride = (_, room, rows) => said.Add((room, rows.ToArray()));
        var snap = Snap(Seat(a.Pilot, "ALPHA", you: true), Seat(9000, "MATE"));
        var now = DateTimeOffset.UtcNow;
        try
        {
            // the hook says no IPv6 although an adapter has one: the hook wins
            ClientRoomIssues.Ipv6Override = () => true;
            watch.InjectHookMemoForTest(Room, Memo(a.Pilot, false));
            watch.MaybeReportIpv6(snap, now);
            Assert.Equal(SeatKeys.Serial(Room, "SERIAL-" + a.Pilot), Assert.Single(said).Rows.Single().Sk);
            Assert.False(said[0].Rows.Single().Has);

            // the same answer again soon: nothing; after 20 s it is said again (a matchmaker keeps it only for the room)
            watch.MaybeReportIpv6(snap, now.AddSeconds(5));
            Assert.Single(said);
            watch.MaybeReportIpv6(snap, now.AddSeconds(21));
            Assert.Equal(2, said.Count);

            // the hook has no word yet: the network adapters answer; a change is said at once
            watch.InjectHookMemoForTest(Room, Memo(a.Pilot, null));
            watch.MaybeReportIpv6(snap, now.AddSeconds(22));
            Assert.Equal(3, said.Count);
            Assert.True(said[2].Rows.Single().Has);

            // nobody can tell: nothing is sent (unknown)
            ClientRoomIssues.Ipv6Override = () => null;
            watch.MaybeReportIpv6(snap, now.AddSeconds(60));
            Assert.Equal(3, said.Count);
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body; public string? Path;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
        }
    }

    [Fact]
    public async Task The_ping_body_carries_the_flag_as_one_row_per_cab_with_no_address_and_older_bodies_stay_the_same()
    {
        var cap = new Capture();
        var client = new CurrentRoomClient(cap);
        var seats = new[] { ("0123456789abcdef", 40, (int?)60) };
        Assert.True(await client.ReportPingsAsync("http://matchmaker.invalid:1", "secret", Room, seats, CancellationToken.None));
        Assert.DoesNotContain("v6", cap.Body!);   // an older body is unchanged
        Assert.DoesNotContain("ipv6", cap.Body!);

        var rows = new[] { ("1123456789abcdef", false), ("2123456789abcdef", true) };
        Assert.True(await client.ReportPingsAsync("http://matchmaker.invalid:1", "secret", Room, Array.Empty<(string, int, int?)>(), CancellationToken.None, null, null, rows));
        Assert.Equal("/tag/room/ping", cap.Path);
        var self = JsonNode.Parse(cap.Body!)!["self"]!.AsArray();
        Assert.Equal(2, self.Count);
        Assert.Equal("v6", (string?)self[0]!["kind"]);
        Assert.False(self[0]!["ipv6"]!.GetValue<bool>());
        Assert.True(self[1]!["ipv6"]!.GetValue<bool>());
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", cap.Body!);
    }
}
