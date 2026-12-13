using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-11 room issues] Current room says who had trouble and why: the matchmaker's optional per-seat words, the words that
/// survive after the room is gone, what the hooks here saw, and the plain lines the page shows (including the IPv6 advice for
/// a player whose own port is blocked). Written without a build (not run).</summary>
public class RoomIssuesTests
{
    private const uint Room = 3396861957;

    private static RoomSeat Seat(uint pilot, string name, bool you = false, int? slot = 1, string? sk = null) =>
        new(1, you, false, "peer", "Server A", name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, pilot), sk ?? SeatKeys.Serial(Room, "SERIAL-" + pilot)) { RelaySlot = slot };

    private static RoomSnap Snap(params RoomSeat[] seats) => new(Room, "free", false, null, 30, seats);

    // ---- the matchmaker's words on the room view ----

    [Fact]
    public void Parse_reads_the_issue_words_and_keeps_router_words_on_every_seat()
    {
        var (ans, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","ageSeconds":9,"endReason":"noshow","seats":[
              {"side":1,"you":true,"home":"self","name":"ALPHA","pk":"aaaaaaaaaaaaaaaa","issues":["port_closed","noshow_relay"]},
              {"side":1,"home":"peer","name":"MATE","pk":"bbbbbbbbbbbbbbbb","issues":["dead","port_remapped","port_closed"],"deadKind":"unreachable"},
              {"side":2,"home":"peer","name":"PIERRE","pk":"cccccccccccccccc","issues":["noshow_fetch","made_up"]},
              {"side":2,"home":"peer","name":"OLD","pk":"dddddddddddddddd"}
            ]}}
            """)!.AsObject());
        Assert.Equal(RoomAnswer.InRoom, ans);
        Assert.Equal(new[] { "port_closed", "noshow_relay" }, room!.Seats[0].Issues);
        Assert.Equal(new[] { "dead", "port_remapped", "port_closed" }, room.Seats[1].Issues);   // another player's router words are kept: everyone sees them
        Assert.Equal("unreachable", room.Seats[1].DeadKind);
        Assert.Equal(new[] { "noshow_fetch" }, room.Seats[2].Issues);   // unknown words are dropped
        Assert.Null(room.Seats[3].Issues);                                // an older matchmaker sends nothing
        Assert.Null(room.Seats[3].DeadKind);
    }

    [Fact]
    public void A_dead_kind_without_the_dead_word_is_ignored_and_unknown_kinds_are_dropped()
    {
        var (_, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","seats":[
              {"side":1,"home":"peer","pk":"bbbbbbbbbbbbbbbb","issues":["noshow_fetch"],"deadKind":"silent"},
              {"side":2,"home":"peer","pk":"cccccccccccccccc","issues":["dead"],"deadKind":"exploded"}
            ]}}
            """)!.AsObject());
        Assert.Null(room!.Seats[0].DeadKind);
        Assert.Null(room.Seats[1].DeadKind);
    }

    [Fact]
    public void A_snapshot_copy_keeps_the_trouble_words_and_the_router_words()
    {
        var seat = Seat(1, "ALPHA", you: true) with { Issues = new[] { "port_closed", "noshow_relay" } };
        Assert.Equal(new[] { "port_closed", "noshow_relay" }, seat.WithoutLive().Issues);
        Assert.Equal(new[] { "port_remapped" }, (seat with { Issues = new[] { "port_remapped" } }).WithoutLive().Issues);
        // words only: no address or port number
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", JsonSerializer.Serialize(seat.WithoutLive()));
    }

    // ---- the words that outlive the room ----

    [Fact]
    public void Not_in_a_room_with_a_last_room_gives_a_stub_of_seat_keys_and_words_and_nothing_else()
    {
        var (ans, stub) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":false,"lastRoom":{"roomId":42,"seats":[
              {"pk":"aaaaaaaaaaaaaaaa","you":true,"issues":["port_remapped"]},
              {"pk":"bbbbbbbbbbbbbbbb","issues":["dead","port_closed"],"deadKind":"silent"},
              {"pk":"not-a-key","issues":["dead"]},
              {"pk":"cccccccccccccccc"}
            ]}}
            """)!.AsObject());
        Assert.Equal(RoomAnswer.NotInRoom, ans);
        Assert.Equal(42u, stub!.RoomId);
        Assert.Equal(2, stub.Seats.Count);
        Assert.Equal(new[] { "port_remapped" }, stub.Seats[0].Issues);
        Assert.Equal(new[] { "dead", "port_closed" }, stub.Seats[1].Issues);   // another seat's router word is kept too
        Assert.Equal("silent", stub.Seats[1].DeadKind);

        var (a2, none) = CurrentRoomClient.Parse(JsonNode.Parse("""{"inRoom":false}""")!.AsObject());
        Assert.Equal(RoomAnswer.NotInRoom, a2);
        Assert.Null(none);
    }

    [Fact]
    public void Merging_a_stub_puts_the_words_on_the_same_seats_of_the_same_room_only()
    {
        var room = Snap(Seat(1, "ALPHA", you: true), Seat(2, "MATE"), Seat(3, "PIERRE"));
        var stub = new RoomSnap(Room, "", false, null, 0, new[]
        {
            Seat(2, "x") with { Issues = new[] { "dead" }, DeadKind = "unreachable" },
            Seat(1, "x", you: true) with { Issues = new[] { "port_closed" } },
            Seat(3, "x") with { Issues = new[] { "port_remapped" } },   // another player's router word: merged, everyone sees it
        });
        var merged = RoomIssueWire.Merge(room, stub);
        Assert.Equal(new[] { "port_closed" }, merged.Seats[0].Issues);
        Assert.Equal(new[] { "dead" }, merged.Seats[1].Issues);
        Assert.Equal("unreachable", merged.Seats[1].DeadKind);
        Assert.Equal(new[] { "port_remapped" }, merged.Seats[2].Issues);
        Assert.Same(room, RoomIssueWire.Merge(room, stub with { RoomId = Room + 1 }));
    }

    [Fact]
    public async Task A_finished_room_keeps_the_words_when_the_matchmaker_only_remembers_them_in_the_last_room()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 561, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        var live = Snap(Seat(a.Pilot, "ALPHA", you: true), Seat(9000, "MATE"), Seat(9001, "PIERRE"));
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, live, now);
        // the room is gone; the matchmaker still says who had trouble
        var stub = new RoomSnap(Room, "", false, null, 0, new[] { Seat(9001, "x") with { Issues = new[] { "noshow_fetch" } } });
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.NotInRoom, stub, now.AddSeconds(5));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        var pierre = room["seats"]!.AsArray().Single(s => s!["name"]?.GetValue<string>() == "PIERRE")!;
        Assert.Equal("Never joined", pierre["issue"]!["pill"]!.GetValue<string>());
        Assert.Equal("PIERRE never joined", room["issueLines"]!.AsArray().Single()!.GetValue<string>());
        // a seat nobody named has no issue
        Assert.True(room["seats"]!.AsArray().Where(s => s!["name"]?.GetValue<string>() == "MATE").All(s => s!["issue"] is null));
    }

    // ---- the sentences ----

    [Theory]
    [InlineData("noshow_fetch", null, "Never joined", "MATE never joined")]
    [InlineData("noshow_relay", null, "Never reached relay", "MATE never connected to the relay")]
    [InlineData("no_relay_support", null, "Older hook", "MATE is on an older hook")]
    [InlineData("dead", "unreachable", "Couldn't be reached", "MATE couldn't be reached")]
    [InlineData("dead", "silent", "Stopped responding", "MATE stopped responding")]
    [InlineData("dead", null, "Stopped responding", "MATE stopped responding")]
    public void Each_word_has_a_plain_pill_and_a_one_line_sentence(string code, string? kind, string pill, string line)
    {
        var d = ClientRoomIssues.Describe("MATE", you: false, new[] { code }, kind)!;
        Assert.Equal(pill, d.Pill);
        Assert.Equal(line, d.Line);
        Assert.Equal(code, d.Code);
    }

    [Fact]
    public void Your_own_seat_reads_in_the_second_person_and_a_hidden_player_stays_hidden()
    {
        Assert.Equal("Your game never joined the room", ClientRoomIssues.Describe("ALPHA", true, new[] { "noshow_fetch" }, null)!.Line);
        Assert.Equal("Your connection couldn't be reached", ClientRoomIssues.Describe("ALPHA", true, new[] { "dead" }, "unreachable")!.Line);
        Assert.Equal("Hidden player never joined", ClientRoomIssues.Describe("Hidden player", false, new[] { "noshow_fetch" }, null)!.Line);
    }

    [Theory]
    [InlineData("port_closed", "Port closed", "MATE's router isn't opening their game port")]
    [InlineData("port_remapped", "Port changed", "MATE's router changed their game port")]
    public void A_router_word_is_shown_on_another_players_seat_in_plain_words(string code, string pill, string line)
    {
        var d = ClientRoomIssues.Describe("MATE", false, new[] { code }, null)!;
        Assert.Equal(code, d.Code);
        Assert.Equal(pill, d.Pill);
        Assert.Equal(line, d.Line);
        Assert.DoesNotContain("Your", d.Tip);
        Assert.DoesNotContain("UPnP", d.Tip + d.Line);   // the fix advice is only for the player's own seat
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", d.Tip + d.Line);
    }

    [Fact]
    public void A_router_word_on_your_own_seat_reads_in_the_second_person()
    {
        var own = ClientRoomIssues.Describe("ALPHA", true, new[] { "port_closed" }, null)!;
        Assert.Equal("Port closed", own.Pill);
        Assert.Equal("Your router isn't opening your game port", own.Line);
        Assert.Equal("Your router changed your game port", ClientRoomIssues.Describe("ALPHA", true, new[] { "port_remapped" }, null)!.Line);
        Assert.Equal(new[] { "noshow_relay", "port_closed" }, ClientRoomIssues.Sorted(new[] { "port_closed", "noshow_relay" }));
    }

    [Fact]
    public void A_router_word_next_to_another_word_gets_its_own_pill()
    {
        var codes = new[] { "port_remapped", "dead" };
        var main = ClientRoomIssues.Describe("MATE", false, codes, "silent")!;
        Assert.Equal("dead", main.Code);
        var extra = ClientRoomIssues.DescribePort("MATE", false, codes, main.Code)!;
        Assert.Equal("port_remapped", extra.Code);
        Assert.Null(ClientRoomIssues.DescribePort("MATE", false, new[] { "port_remapped" }, "port_remapped"));   // already the main pill
        Assert.Null(ClientRoomIssues.DescribePort("MATE", false, new[] { "dead" }, "dead"));
    }

    [Fact]
    public async Task Every_player_sees_a_router_word_on_the_seat_but_only_the_local_cab_gets_the_fix_advice()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 562, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        var live = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "port_remapped" } },
            Seat(9000, "MATE") with { Issues = new[] { "port_closed" } }, Seat(9001, "PIERRE") with { Issues = new[] { "dead" }, DeadKind = "silent" });
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, live, now);
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        JsonNode? SeatOf(string n) => room["seats"]!.AsArray().Single(s => s!["name"]?.GetValue<string>() == n)!;
        Assert.Equal("Port closed", SeatOf("MATE")!["issue"]!["pill"]!.GetValue<string>());
        Assert.Equal("Stopped responding", SeatOf("PIERRE")!["issue"]!["pill"]!.GetValue<string>());
        Assert.Equal("Port changed", SeatOf("ALPHA")!["issue"]!["pill"]!.GetValue<string>());
        var lines = room["issueLines"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("MATE's router isn't opening their game port", lines);
        Assert.Contains("ALPHA's router changed their game port", lines);   // the PC owner's view reads every seat in the third person
        // the fix advice (UPnP / UDP port / IPv6) is one line for the router of a cab at this PC, never about a remote player's
        var hint = room["selfHint"]!.GetValue<string>();
        Assert.Contains("UPnP", hint);
        Assert.DoesNotContain("MATE", hint);
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", room.ToJsonString());
    }

    [Fact]
    public async Task Another_players_router_word_gets_no_fix_advice()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 563, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var live = Snap(Seat(a.Pilot, "ALPHA", you: true), Seat(9000, "MATE") with { Issues = new[] { "port_closed" } });
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, live, DateTimeOffset.UtcNow);
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("Port closed", room["seats"]!.AsArray().Single(s => s!["name"]?.GetValue<string>() == "MATE")!["issue"]!["pill"]!.GetValue<string>());
        Assert.Null(room["selfHint"]);
    }

    [Fact]
    public void The_own_connection_advice_recommends_ipv6_first_when_this_pc_has_none_and_always_names_upnp_and_a_udp_port()
    {
        var none = ClientRoomIssues.SelfPortHint("none");
        Assert.Contains("enable IPv6", none);
        Assert.Contains("UPnP", none);
        Assert.Contains("UDP port", none);
        var unknown = ClientRoomIssues.SelfPortHint("unknown");
        Assert.Contains("IPv6", unknown);
        Assert.Contains("UPnP", unknown);
        Assert.Contains("UDP port", unknown);
        var active = ClientRoomIssues.SelfPortHint("active");
        Assert.DoesNotContain("enable IPv6", active);   // already on: no advice to turn it on
        Assert.Contains("UPnP", active);
        Assert.Contains("UDP port", active);
        foreach (var t in new[] { none, unknown, active, ClientRoomIssues.SelfRelayHint() })
        {
            Assert.DoesNotContain("\n", t);
            Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", t);
        }
    }

    [Fact]
    public void Ipv6_is_read_from_the_hook_first_and_from_the_network_adapters_otherwise()
    {
        var m = (bool? v6) => new HookRoomMemo(DateTimeOffset.UtcNow, "k", "folder", null, Array.Empty<HookRoomLog.Fail>(), v6);
        try
        {
            ClientRoomIssues.Ipv6Override = () => true;
            Assert.Equal("none", ClientRoomIssues.V6State(new[] { m(false) }));       // the hook says none: that wins
            Assert.Equal("active", ClientRoomIssues.V6State(new[] { m(null), m(true) }));
            Assert.Equal("active", ClientRoomIssues.V6State(new[] { m(null) }));       // the hook said nothing: the adapters answer
            ClientRoomIssues.Ipv6Override = () => false;
            Assert.Equal("none", ClientRoomIssues.V6State(Array.Empty<HookRoomMemo>()));
            ClientRoomIssues.Ipv6Override = () => null;
            Assert.Equal("unknown", ClientRoomIssues.V6State(Array.Empty<HookRoomMemo>()));
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    [Theory]
    [InlineData("2001:db8::1", true)]
    [InlineData("2a02:6b8::1", true)]
    [InlineData("fe80::1", false)]        // link-local
    [InlineData("fd12:3456::1", false)]   // unique-local
    [InlineData("::1", false)]
    [InlineData("2002:c000:204::1", false)]   // 6to4
    [InlineData("192.168.1.2", false)]
    public void Only_a_routable_ipv6_address_counts(string ip, bool global) =>
        Assert.Equal(global, ClientRoomIssues.IsGlobalV6(System.Net.IPAddress.Parse(ip)));

    // ---- what the hooks here saw ----

    [Fact]
    public void The_hook_log_gives_the_seats_it_could_not_hear_and_whether_this_pc_has_ipv6()
    {
        var f = HookRoomLog.Parse(string.Join("\r\n",
            "something that is a cut-off first line",
            "2026-12-11 06:38:40.100 Ipv6Direct: no usable IPv6 on this PC right now; IPv4 only (nothing else changes)",
            "2026-12-11 06:38:52.500 FastRoomFail: can't hear seat 2,3 (nothing came through the relay); the connection step ends now (the game's own connection-failed path) and the matchmaker is told",
            "2026-12-11 06:39:00.250 FastRoomFail: can't hear seat 4 (it went silent) while the cabs exchange their results; the game redoes the entry now",
            "2026-12-11 06:39:08.000 FastRoomFail: can't hear seat 1 (it never came: never heard, never on the relay); x",
            "2026-12-11 06:39:09.000 FastRoomFail: the relay took the report (1 sent)"));
        Assert.False(f.HasIpv6);
        Assert.Equal(3, f.Fails.Count);
        Assert.Equal(new[] { 2, 3 }, f.Fails[0].Seats);
        Assert.Equal("unreachable", f.Fails[0].Kind);
        Assert.Equal("silent", f.Fails[1].Kind);
        Assert.Equal("never", f.Fails[2].Kind);

        var v6 = HookRoomLog.Parse("2026-12-11 06:38:40.100 Ipv6Direct: this PC has IPv6 (2001:db8:x:x::x); players who also have it are reached straight over IPv6 when it answers");
        Assert.True(v6.HasIpv6);
        Assert.Null(HookRoomLog.Parse("").HasIpv6);
    }

    [Fact]
    public void Seats_the_hooks_could_not_hear_are_matched_by_relay_slot_and_an_older_matchmaker_leaves_them_unnamed()
    {
        var at = new DateTime(2026, 12, 11, 6, 39, 0);
        var memo = new HookRoomMemo(DateTimeOffset.UtcNow, SeatKeys.Serial(Room, "SERIAL-1"), "folder", null, new[]
        {
            new HookRoomLog.Fail(at, new[] { 2 }, "unreachable"),
            new HookRoomLog.Fail(at, new[] { 3 }, "never"),
        }, null);
        var room = Snap(Seat(1, "ALPHA", you: true, slot: 0), Seat(2, "MATE", slot: 1), Seat(3, "PIERRE", slot: 2));
        var (by, unmatched) = ClientRoomIssues.LocalIssues(room, new[] { memo });
        Assert.False(unmatched);
        Assert.Equal(new[] { "dead" }, by[SeatKeys.Pilot(Room, 2)].Codes);
        Assert.Equal("unreachable", by[SeatKeys.Pilot(Room, 2)].DeadKind);
        Assert.Equal(new[] { "noshow_relay" }, by[SeatKeys.Pilot(Room, 3)].Codes);
        Assert.False(by.ContainsKey(SeatKeys.Pilot(Room, 1)));

        var noSlots = Snap(Seat(1, "ALPHA", you: true, slot: null), Seat(2, "MATE", slot: null), Seat(3, "PIERRE", slot: null));
        var (none, unnamed) = ClientRoomIssues.LocalIssues(noSlots, new[] { memo });
        Assert.Empty(none);
        Assert.True(unnamed);   // the page then says "A player stopped responding" without naming anyone
    }

    [Fact]
    public async Task A_finished_room_still_shows_the_hooks_view_when_the_matchmaker_sent_no_words()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 562, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(Seat(a.Pilot, "ALPHA", you: true, slot: 0), Seat(9000, "MATE", slot: 1), Seat(9001, "PIERRE", slot: 2)), now);
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        var memo = new HookRoomMemo(now, SeatKeys.Serial(Room, "SERIAL-" + a.Pilot), "folder", null,
            new[] { new HookRoomLog.Fail(DateTime.Now, new[] { 3 }, "silent") }, false);
        c.Rt.Parity.Room.InjectHookMemoForTest(Room, memo);
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("PIERRE stopped responding", room["issueLines"]!.AsArray().Single()!.GetValue<string>());
    }

    [Fact]
    public async Task A_played_room_explains_nothing()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 563, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var seats = new[] { Seat(a.Pilot, "ALPHA", you: true), Seat(9000, "MATE") with { Issues = new[] { "dead" } } };
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(seats) with { EndReason = "played" }, DateTimeOffset.UtcNow);
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Empty(room["issueLines"]!.AsArray());
    }
}
