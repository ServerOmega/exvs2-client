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
        Assert.Equal("PIERRE never joined the room.", room["issueLines"]!.AsArray().Single()!.GetValue<string>());
        // a seat nobody named has no issue
        Assert.True(room["seats"]!.AsArray().Where(s => s!["name"]?.GetValue<string>() == "MATE").All(s => s!["issue"] is null));
    }

    // ---- the sentences ----

    [Theory]
    [InlineData("noshow_fetch", null, "Never joined", "MATE never joined the room.")]
    [InlineData("noshow_relay", null, "Never connected", "MATE's game never connected to the room.")]
    [InlineData("no_relay_support", null, "Older hook", "MATE is on an older hook.")]
    [InlineData("dead", "unreachable", "Couldn't connect", "Other players couldn't connect to MATE.")]
    [InlineData("dead", "silent", "Lost connection", "MATE lost connection during setup.")]
    [InlineData("dead", null, "Lost connection", "MATE lost connection during setup.")]
    [InlineData("dead", "left", "Left the room", "MATE left before the match started.")]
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
        Assert.Equal("Your game never joined the room.", ClientRoomIssues.Describe("ALPHA", true, new[] { "noshow_fetch" }, null)!.Line);
        Assert.Equal("Other players couldn't connect to you.", ClientRoomIssues.Describe("ALPHA", true, new[] { "dead" }, "unreachable")!.Line);
        Assert.Equal("Your game lost connection during setup.", ClientRoomIssues.Describe("ALPHA", true, new[] { "dead" }, "silent")!.Line);
        Assert.Equal("You left before the match started.", ClientRoomIssues.Describe("ALPHA", true, new[] { "dead" }, "left")!.Line);
        Assert.Equal("Hidden player never joined the room.", ClientRoomIssues.Describe("Hidden player", false, new[] { "noshow_fetch" }, null)!.Line);
    }

    [Fact]
    public void Router_and_pair_words_are_never_a_seats_main_pill()
    {
        Assert.Null(ClientRoomIssues.Describe("MATE", false, new[] { "port_closed" }, null));
        Assert.Null(ClientRoomIssues.Describe("MATE", false, new[] { "port_remapped", "pair" }, null));
        Assert.Equal("dead", ClientRoomIssues.Describe("MATE", false, new[] { "port_closed", "dead" }, "silent")!.Code);
    }

    [Fact]
    public void A_pair_is_one_neutral_line_and_your_side_reads_you()
    {
        var p = ClientRoomIssues.PairLine("MATE", false, "PIERRE", false);
        Assert.Null(p.Pill);
        Assert.Equal("MATE and PIERRE couldn't connect to each other.", p.Line);
        Assert.Equal("You and PIERRE couldn't connect to each other.", ClientRoomIssues.PairLine("PIERRE", false, "ALPHA", true).Line);
    }

    [Fact]
    public void The_banner_has_one_sentence_per_seat_and_lower_cases_only_a_generic_first_sentence()
    {
        var lines = new List<ClientRoomIssues.SeatIssue>
        {
            ClientRoomIssues.Describe("MATE", false, new[] { "dead" }, "unreachable")!,
            ClientRoomIssues.Describe("PIERRE", false, new[] { "dead" }, "silent")!,
            ClientRoomIssues.Describe("PIERRE", false, new[] { "dead" }, "silent")!,   // the same sentence once
            ClientRoomIssues.Describe("Zed", false, new[] { "noshow_fetch" }, null)!,
            ClientRoomIssues.Describe("Yan", false, new[] { "noshow_fetch" }, null)!,  // no cut after four
        };
        Assert.Equal("other players couldn't connect to MATE. PIERRE lost connection during setup. Zed never joined the room. Yan never joined the room.",
            ClientRoomIssues.Banner(lines));
        Assert.Equal("Zed never joined the room.", ClientRoomIssues.Banner(new[] { lines[3] }));   // a name keeps its case
        Assert.Equal("a player's game couldn't connect.", ClientRoomIssues.Banner(new[] { ClientRoomIssues.Unnamed() }));
        Assert.Null(ClientRoomIssues.Banner(Array.Empty<ClientRoomIssues.SeatIssue>()));
    }

    [Fact]
    public void Router_advice_needs_evidence()
    {
        var unreachable = new[] { "dead", "port_closed" };
        Assert.True(ClientRoomIssues.PortEvidence(unreachable, "unreachable", reachedDirectly: false, "none"));
        Assert.True(ClientRoomIssues.PortEvidence(new[] { "pair", "port_closed" }, null, false, "unknown"));
        Assert.False(ClientRoomIssues.PortEvidence(new[] { "port_closed" }, null, false, "none"));                // auto port opening failed, but people reached you
        Assert.True(ClientRoomIssues.PortEvidence(new[] { "dead", "port_closed" }, "silent", false, "none"));    // heard, then lost during setup: still a closed port
        Assert.True(ClientRoomIssues.PortEvidence(new[] { "dead", "port_closed" }, null, false, "none"));        // "dead" with no kind is the same lost-connection line
        Assert.False(ClientRoomIssues.PortEvidence(new[] { "dead", "port_closed" }, "left", false, "none"));     // they left: not a port problem
        Assert.False(ClientRoomIssues.PortEvidence(unreachable, "unreachable", reachedDirectly: true, "none"));  // the hook here reached a player directly
        Assert.False(ClientRoomIssues.PortEvidence(unreachable, "unreachable", false, "active"));                // usable IPv6
        Assert.False(ClientRoomIssues.PortEvidence(new[] { "dead" }, "unreachable", false, "none"));
        var d = ClientRoomIssues.DescribePort(true, unreachable)!;
        Assert.Equal("Port not opened", d.Pill);
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", d.Tip + d.Line);
    }

    [Fact]
    public void A_hook_that_reached_a_player_directly_counts_as_direct()
    {
        var sk = SeatKeys.Serial(Room, "SERIAL-1");
        var direct = new HookRoomMemo(DateTimeOffset.UtcNow, sk, "f", new HookRelayGrant.State("ok", new Dictionary<int, string> { [2] = "direct", [3] = "relayed" }), Array.Empty<HookRoomLog.Fail>(), null);
        var relayed = direct with { State = new HookRelayGrant.State("ok", new Dictionary<int, string> { [2] = "relayed" }) };
        Assert.True(ClientRoomIssues.ReachedDirectly(new[] { direct }, sk));
        Assert.False(ClientRoomIssues.ReachedDirectly(new[] { relayed }, sk));
        Assert.False(ClientRoomIssues.ReachedDirectly(new[] { direct }, "other"));
    }

    // ---- the page ----

    private static async Task<JsonNode> RoomOf(TestClient c, long cardId, RoomSnap snap, bool finish)
    {
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(cardId, RoomAnswer.InRoom, snap, now);
        if (finish) c.Rt.Parity.Room.Apply(cardId, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        return (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
    }

    private static JsonNode SeatOf(JsonNode room, string n) => room["seats"]!.AsArray().Single(s => s!["name"]?.GetValue<string>() == n)!;

    [Fact]
    public async Task MissedMyCoat_failed_auto_port_opening_but_another_seat_dropped_only_that_seat_is_named()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        ClientRoomIssues.Ipv6Override = () => true;
        try
        {
            var a = await CurrentRoomTests.MakeCard(c, 571, "ALPHA");
            c.Rt.Parity.Here.Seen(a.Id);
            // an older matchmaker still sends router words on every seat; the newer one names only the seat that went silent
            var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "port_closed" } },
                Seat(9000, "MATE") with { Issues = new[] { "port_closed" } },
                Seat(9001, "PIERRE") with { Issues = new[] { "dead" }, DeadKind = "silent" }) with { EndReason = "failed" };
            var room = await RoomOf(c, a.Id, snap, finish: true);
            Assert.Null(SeatOf(room, "MATE")["issue"]);
            Assert.Null(SeatOf(room, "MATE")["portIssue"]);
            Assert.Null(SeatOf(room, "ALPHA")["issue"]);
            Assert.Null(SeatOf(room, "ALPHA")["portIssue"]);   // people reached ALPHA: no router advice
            Assert.Equal("Lost connection", SeatOf(room, "PIERRE")["issue"]!["pill"]!.GetValue<string>());
            Assert.Equal("PIERRE lost connection during setup.", room["issueText"]!.GetValue<string>());
            Assert.Null(room["selfHint"]);
            Assert.DoesNotContain("router", room.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    [Fact]
    public async Task Your_own_seat_gets_router_advice_only_when_others_could_not_reach_you_and_you_have_no_ipv6()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        ClientRoomIssues.Ipv6Override = () => false;
        try
        {
            var a = await CurrentRoomTests.MakeCard(c, 572, "ALPHA");
            c.Rt.Parity.Here.Seen(a.Id);
            var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "dead", "port_closed" }, DeadKind = "unreachable" },
                Seat(9000, "MATE")) with { EndReason = "failed" };
            var room = await RoomOf(c, a.Id, snap, finish: true);
            Assert.Equal("Couldn't connect", SeatOf(room, "ALPHA")["issue"]!["pill"]!.GetValue<string>());
            Assert.Equal("Port not opened", SeatOf(room, "ALPHA")["portIssue"]!["pill"]!.GetValue<string>());
            Assert.Contains("UPnP", room["selfHint"]!.GetValue<string>());
            // [2026-12-15 room cause] the operator view (a cab here, not "you"): the banner names the cause, not the fix (UPnP / forwarding stay in the hint)
            Assert.Equal("other players couldn't connect to ALPHA because this PC has no IPv6 and this PC's router didn't open the game port automatically.",
                room["issueText"]!.GetValue<string>());
            Assert.DoesNotContain("UPnP", room["issueText"]!.GetValue<string>());
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    [Fact]
    public async Task Usable_ipv6_hides_the_router_advice()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        ClientRoomIssues.Ipv6Override = () => true;
        try
        {
            var a = await CurrentRoomTests.MakeCard(c, 573, "ALPHA");
            c.Rt.Parity.Here.Seen(a.Id);
            var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "dead", "port_closed" }, DeadKind = "unreachable" },
                Seat(9000, "MATE")) with { EndReason = "failed" };
            var room = await RoomOf(c, a.Id, snap, finish: true);
            Assert.Null(SeatOf(room, "ALPHA")["portIssue"]);
            Assert.Null(room["selfHint"]);
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    [Fact]
    public async Task Two_players_who_could_not_connect_get_one_neutral_line_and_both_rows_marked()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 574, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var mate = SeatKeys.Pilot(Room, 9000); var pierre = SeatKeys.Pilot(Room, 9001);
        var snap = Snap(Seat(a.Pilot, "ALPHA", you: true),
            Seat(9000, "MATE") with { Issues = new[] { "pair" }, PairWith = pierre },
            Seat(9001, "PIERRE") with { Issues = new[] { "pair" }, PairWith = mate }) with { EndReason = "failed" };
        var room = await RoomOf(c, a.Id, snap, finish: true);
        Assert.Equal("Pair connection failed", SeatOf(room, "MATE")["issue"]!["pill"]!.GetValue<string>());
        Assert.Equal("pair", SeatOf(room, "PIERRE")["issue"]!["code"]!.GetValue<string>());
        Assert.Null(SeatOf(room, "ALPHA")["issue"]);
        Assert.Equal("MATE and PIERRE couldn't connect to each other.", room["issueText"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_one_sided_pair_report_does_not_name_an_unconfirmed_pair()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 574, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var snap = Snap(Seat(a.Pilot, "ALPHA", you: true),
            Seat(9000, "MATE") with { Issues = new[] { "pair" }, PairWith = SeatKeys.Pilot(Room, 9001) },
            Seat(9001, "PIERRE")) with { EndReason = "failed" };
        var room = await RoomOf(c, a.Id, snap, finish: true);
        Assert.All(room["seats"]!.AsArray(), s => Assert.Null(s!["issue"]));
        Assert.DoesNotContain("PIERRE", room["issueText"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("noshow")]
    public async Task An_unattributed_failure_names_the_missing_reporting_sides_without_blaming_weak_signal(string reason)
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 575, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var room = await RoomOf(c, a.Id, Snap(Seat(a.Pilot, "ALPHA", you: true),
            Seat(9000, "MATE") with { Bars = 1, PingMs = 159 }) with { EndReason = reason }, finish: true);
        Assert.Equal("the server did not identify which player's connection failed.", room["issueText"]!.GetValue<string>());
        Assert.Contains("Your hook has no player-specific", room["failureDetails"]!.GetValue<string>());
        Assert.All(room["seats"]!.AsArray(), s => Assert.Null(s!["issue"]));
    }

    [Fact]
    public void The_own_connection_advice_recommends_ipv6_first_when_this_pc_has_none_and_always_names_upnp_and_a_udp_port()
    {
        var none = ClientRoomIssues.SelfPortHint("none");
        Assert.Contains("enable IPv6", none);
        Assert.Contains("UPnP", none);
        Assert.Contains("UDP game port", none);
        var unknown = ClientRoomIssues.SelfPortHint("unknown");
        Assert.Contains("IPv6", unknown);
        Assert.Contains("UPnP", unknown);
        var active = ClientRoomIssues.SelfPortHint("active");
        Assert.DoesNotContain("enable IPv6", active);   // already on: no advice to turn it on
        Assert.Contains("UPnP", active);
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
            "2026-12-11 06:39:08.500 FastRoomFail: can't hear seat 2 (it left the relay); x",
            "2026-12-11 06:39:08.700 FastRoomFail: can't hear seat 3 (another cab can't hear it either); x",
            "2026-12-11 06:39:09.000 FastRoomFail: the relay took the report (1 sent)"));
        Assert.False(f.HasIpv6);
        Assert.Equal(5, f.Fails.Count);
        Assert.Equal(new[] { 2, 3 }, f.Fails[0].Seats);
        Assert.Equal("unreachable", f.Fails[0].Kind);
        Assert.Equal("silent", f.Fails[1].Kind);
        Assert.Equal("never", f.Fails[2].Kind);
        Assert.Equal("left", f.Fails[3].Kind);
        Assert.Equal("peer", f.Fails[4].Kind);

        var v6 = HookRoomLog.Parse("2026-12-11 06:38:40.100 Ipv6Direct: this PC has IPv6 (2001:db8:x:x::x); players who also have it are reached straight over IPv6 when it answers");
        Assert.True(v6.HasIpv6);
        Assert.Null(HookRoomLog.Parse("").HasIpv6);
    }

    [Fact]
    public void Seats_the_hooks_could_not_hear_are_matched_by_relay_slot_second_hand_reports_are_left_out_and_an_older_matchmaker_leaves_them_unnamed()
    {
        var at = new DateTime(2026, 12, 11, 6, 39, 0);
        var memo = new HookRoomMemo(DateTimeOffset.UtcNow, SeatKeys.Serial(Room, "SERIAL-1"), "folder", null, new[]
        {
            new HookRoomLog.Fail(at, new[] { 2 }, "unreachable"),
            new HookRoomLog.Fail(at, new[] { 3 }, "peer"),
        }, null);
        var room = Snap(Seat(1, "ALPHA", you: true, slot: 0), Seat(2, "MATE", slot: 1), Seat(3, "PIERRE", slot: 2));
        var (by, unmatched) = ClientRoomIssues.LocalIssues(room, new[] { memo });
        Assert.False(unmatched);
        Assert.Equal("unreachable", by[SeatKeys.Pilot(Room, 2)]);
        Assert.False(by.ContainsKey(SeatKeys.Pilot(Room, 3)));   // only passed on by another cab
        Assert.False(by.ContainsKey(SeatKeys.Pilot(Room, 1)));

        var noSlots = Snap(Seat(1, "ALPHA", you: true, slot: null), Seat(2, "MATE", slot: null), Seat(3, "PIERRE", slot: null));
        var (none, unnamed) = ClientRoomIssues.LocalIssues(noSlots, new[] { memo });
        Assert.Empty(none);
        Assert.True(unnamed);
    }

    [Fact]
    public async Task A_local_failure_names_the_peer_and_marks_only_that_row_as_an_observation()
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
        Assert.Equal("Your game couldn't connect to PIERRE.", room["issueLines"]!.AsArray().Single()!.GetValue<string>());
        Assert.Equal("local", SeatOf(room, "PIERRE")["issue"]!["code"]!.GetValue<string>());
        Assert.Equal("Not reached by your game", SeatOf(room, "PIERRE")["issue"]!["pill"]!.GetValue<string>());
        Assert.Contains("not proof", SeatOf(room, "PIERRE")["issue"]!["tip"]!.GetValue<string>());
        Assert.Null(SeatOf(room, "MATE")["issue"]);
    }

    [Fact]
    public void Duplicate_relay_slots_do_not_pick_an_arbitrary_player()
    {
        var memo = new HookRoomMemo(DateTimeOffset.UtcNow, "own", "folder", null,
            new[] { new HookRoomLog.Fail(DateTime.Now, new[] { 2 }, "silent") }, null);
        var room = Snap(Seat(1, "ALPHA", slot: 0), Seat(2, "MATE", slot: 1), Seat(3, "PIERRE", slot: 1));
        var (by, unmatched) = ClientRoomIssues.LocalIssues(room, new[] { memo });
        Assert.Empty(by);
        Assert.True(unmatched);
    }

    [Fact]
    public async Task An_unmapped_hook_failure_explains_the_missing_roster_mapping_and_marks_nobody()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 576, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom,
            Snap(Seat(a.Pilot, "ALPHA", slot: 0), Seat(9000, "MATE", slot: null)) with { EndReason = "failed" }, now);
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        c.Rt.Parity.Room.InjectHookMemoForTest(Room, new HookRoomMemo(now, SeatKeys.Serial(Room, "SERIAL-" + a.Pilot), "folder", null,
            new[] { new HookRoomLog.Fail(now.AddSeconds(1).LocalDateTime, new[] { 2 }, "silent") }, null));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Contains("could not be matched to the server's player roster", room["failureDetails"]!.GetValue<string>());
        Assert.All(room["seats"]!.AsArray(), s => Assert.Null(s!["issue"]));
    }

    [Theory]
    [InlineData(-31)]
    [InlineData(40)]
    public async Task Failures_outside_this_rooms_window_do_not_name_a_player(int seconds)
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 577, "ALPHA");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom,
            Snap(Seat(a.Pilot, "ALPHA", slot: 0), Seat(9000, "MATE", slot: 1)) with { EndReason = "failed" }, now);
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        c.Rt.Parity.Room.InjectHookMemoForTest(Room, new HookRoomMemo(now, SeatKeys.Serial(Room, "SERIAL-" + a.Pilot), "folder", null,
            new[] { new HookRoomLog.Fail(now.AddSeconds(seconds).LocalDateTime, new[] { 2 }, "silent") }, null));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Null(SeatOf(room, "MATE")["issue"]);
        Assert.DoesNotContain("MATE", room["issueText"]!.GetValue<string>());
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

    // ---- [2026-12-15 room cause] the banner and the Why line name the cause the Client is sure of ----

    [Theory]
    [InlineData("none", "port_closed", "Other players couldn't connect to you because this PC has no IPv6 and your router didn't open the game port automatically.")]
    [InlineData("none", "port_remapped", "Other players couldn't connect to you because this PC has no IPv6 and your router changed your game port.")]
    [InlineData("unknown", "port_closed", "Other players couldn't connect to you because your router didn't open the game port automatically.")]
    [InlineData("none", null, "Other players couldn't connect to you because this PC has no IPv6.")]
    [InlineData("active", "port_closed", "Other players couldn't connect to you.")]
    [InlineData("unknown", null, "Other players couldn't connect to you.")]
    public void Own_cause_follows_because_only_with_evidence(string v6, string? port, string line)
    {
        var codes = port is null ? new[] { "dead" } : new[] { "dead", port };
        var cause = ClientRoomIssues.OwnCause(codes, "unreachable", reachedDirectly: false, v6);
        Assert.Equal(line, ClientRoomIssues.Describe("ALPHA", true, codes, "unreachable", cause)!.Line);
    }

    [Fact]
    public void No_cause_when_a_hook_here_reached_someone_directly_or_the_player_left()
    {
        Assert.Null(ClientRoomIssues.OwnCause(new[] { "dead", "port_closed" }, "unreachable", reachedDirectly: true, "none"));
        Assert.Null(ClientRoomIssues.OwnCause(new[] { "dead", "port_closed" }, "silent", reachedDirectly: true, "none"));
        Assert.Null(ClientRoomIssues.OwnCause(new[] { "dead", "port_closed" }, "left", reachedDirectly: false, "none"));
        Assert.Null(ClientRoomIssues.OwnCause(new[] { "noshow_relay" }, null, reachedDirectly: false, "none"));
        Assert.Null(ClientRoomIssues.OwnCause(new[] { "port_closed" }, null, reachedDirectly: false, "none"));
        // a pair needs router evidence: no IPv6 alone is not enough
        Assert.Null(ClientRoomIssues.OwnCause(new[] { "pair" }, null, reachedDirectly: false, "none"));
        Assert.Equal("this PC has no IPv6 and your router changed your game port", ClientRoomIssues.OwnCause(new[] { "pair", "port_remapped" }, null, false, "none"));
        // heard then lost during setup still names what this PC can prove
        Assert.Equal("this PC has no IPv6 and your router didn't open the game port automatically",
            ClientRoomIssues.OwnCause(new[] { "dead", "port_closed" }, "silent", false, "none"));
        Assert.Equal("this PC has no IPv6", ClientRoomIssues.OwnCause(new[] { "dead" }, "silent", false, "none"));
        Assert.Equal("this PC has no IPv6", ClientRoomIssues.OwnCause(new[] { "dead" }, null, false, "none"));
    }

    [Fact]
    public void A_lost_connection_during_setup_names_no_ipv6_and_a_closed_port_in_one_line()
    {
        var both = ClientRoomIssues.OwnCause(new[] { "dead", "port_closed" }, "silent", false, "none");
        Assert.Equal("Your game lost connection during setup because this PC has no IPv6 and your router didn't open the game port automatically.",
            ClientRoomIssues.Describe("ALPHA", true, new[] { "dead", "port_closed" }, "silent", both)!.Line);
        Assert.Equal("ALPHA lost connection during setup because this PC's router changed the game port.",
            ClientRoomIssues.Describe("ALPHA", false, new[] { "dead", "port_remapped" }, null,
                ClientRoomIssues.OwnCause(new[] { "dead", "port_remapped" }, null, false, "unknown", you: false))!.Line);
        Assert.Equal("MATE lost connection during setup because their PC has no IPv6.",
            ClientRoomIssues.Describe("MATE", false, new[] { "dead" }, "silent", null, noIpv6: true)!.Line);
        // a cause never replaces leaving, and a router word is never said about someone else
        Assert.Equal("You left before the match started.",
            ClientRoomIssues.Describe("ALPHA", true, new[] { "dead", "port_closed" }, "left", "this PC has no IPv6")!.Line);
        Assert.Equal("MATE lost connection during setup.",
            ClientRoomIssues.Describe("MATE", false, new[] { "dead", "port_closed" }, "silent")!.Line);
        foreach (var line in new[]
        {
            ClientRoomIssues.Describe("ALPHA", true, new[] { "dead" }, "silent", "this PC has no IPv6")!.Line,
            ClientRoomIssues.Describe("MATE", false, new[] { "dead" }, "silent", null, noIpv6: true)!.Line,
        })
        {
            Assert.DoesNotContain("\n", line);
            Assert.DoesNotContain("rollback", line, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void In_the_operator_view_the_router_is_this_pcs_router()
    {
        var cause = ClientRoomIssues.OwnCause(new[] { "dead", "port_remapped" }, "unreachable", false, "unknown", you: false);
        Assert.Equal("this PC's router changed the game port", cause);
        Assert.Equal("Other players couldn't connect to ALPHA because this PC's router changed the game port.",
            ClientRoomIssues.Describe("ALPHA", false, new[] { "dead", "port_remapped" }, "unreachable", cause)!.Line);
    }

    [Fact]
    public void Another_players_seat_says_no_ipv6_only_when_their_own_client_said_so_and_never_names_a_router()
    {
        Assert.Equal("Other players couldn't connect to MATE, whose PC has no IPv6.",
            ClientRoomIssues.Describe("MATE", false, new[] { "dead", "port_closed" }, "unreachable", null, noIpv6: true)!.Line);
        Assert.Equal("Other players couldn't connect to MATE.", ClientRoomIssues.Describe("MATE", false, new[] { "dead" }, "unreachable")!.Line);
        // a cause never replaces the other named causes
        Assert.Equal("MATE never joined the room.", ClientRoomIssues.Describe("MATE", false, new[] { "noshow_fetch" }, null, "this PC has no IPv6", true)!.Line);
    }

    [Fact]
    public void A_pair_line_names_the_cause_only_when_given_one()
    {
        Assert.Equal("You and PIERRE couldn't connect to each other because your router changed your game port.",
            ClientRoomIssues.PairLine("PIERRE", false, "ALPHA", true, "your router changed your game port").Line);
        Assert.Equal("MATE and PIERRE couldn't connect to each other because this PC's router changed the game port.",
            ClientRoomIssues.PairLine("MATE", false, "PIERRE", false, "this PC's router changed the game port").Line);
        Assert.Equal("MATE and PIERRE couldn't connect to each other.", ClientRoomIssues.PairLine("MATE", false, "PIERRE", false).Line);
        Assert.Equal("You and PIERRE couldn't connect to each other.", ClientRoomIssues.PairLine("PIERRE", false, "ALPHA", true).Line);
    }

    [Fact]
    public async Task A_pair_with_a_cab_here_and_router_evidence_says_why()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        ClientRoomIssues.Ipv6Override = () => false;
        try
        {
            var a = await CurrentRoomTests.MakeCard(c, 576, "ALPHA");
            c.Rt.Parity.Here.Seen(a.Id);
            var alpha = SeatKeys.Pilot(Room, a.Pilot); var pierre = SeatKeys.Pilot(Room, 9001);
            var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "pair", "port_closed" }, PairWith = pierre },
                Seat(9001, "PIERRE") with { Issues = new[] { "pair" }, PairWith = alpha }) with { EndReason = "failed" };
            var room = await RoomOf(c, a.Id, snap, finish: true);
            Assert.Equal("ALPHA and PIERRE couldn't connect to each other because this PC has no IPv6 and this PC's router didn't open the game port automatically.",
                room["issueLines"]!.AsArray().Single()!.GetValue<string>());
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    [Fact]
    public async Task Without_evidence_the_general_wording_stays()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        ClientRoomIssues.Ipv6Override = () => true;
        try
        {
            var a = await CurrentRoomTests.MakeCard(c, 577, "ALPHA");
            c.Rt.Parity.Here.Seen(a.Id);
            var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "dead", "port_closed" }, DeadKind = "unreachable" },
                Seat(9000, "MATE")) with { EndReason = "failed" };
            var room = await RoomOf(c, a.Id, snap, finish: true);
            Assert.Equal("other players couldn't connect to ALPHA.", room["issueText"]!.GetValue<string>());
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }

    [Fact]
    public async Task A_lost_connection_after_the_match_names_no_ipv6_and_the_closed_port()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        ClientRoomIssues.Ipv6Override = () => false;
        try
        {
            var a = await CurrentRoomTests.MakeCard(c, 578, "ALPHA");
            c.Rt.Parity.Here.Seen(a.Id);
            var snap = Snap(Seat(a.Pilot, "ALPHA", you: true) with { Issues = new[] { "dead", "port_closed" }, DeadKind = "silent" },
                Seat(9000, "MATE") with { Ipv6 = false, Issues = new[] { "dead" }, DeadKind = "silent" }) with { Ended = "drop", EndReason = "drop" };
            var room = await RoomOf(c, a.Id, snap, finish: true);
            Assert.Equal("Lost connection", SeatOf(room, "ALPHA")["issue"]!["pill"]!.GetValue<string>());
            Assert.Equal("Port not opened", SeatOf(room, "ALPHA")["portIssue"]!["pill"]!.GetValue<string>());
            Assert.True(SeatOf(room, "MATE")["noIpv6"]!.GetValue<bool>());
            Assert.Equal("ALPHA lost connection during setup because this PC has no IPv6 and this PC's router didn't open the game port automatically. MATE lost connection during setup because their PC has no IPv6.",
                room["issueText"]!.GetValue<string>());
            Assert.Contains("UPnP", room["selfHint"]!.GetValue<string>());
            Assert.DoesNotContain("UPnP", room["issueText"]!.GetValue<string>());
            Assert.DoesNotContain("rollback", room["issueText"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
            Assert.Contains("else if (!live && whyText)", js);
            Assert.Contains("data-room-why", js);
            Assert.Contains("leadIn(whyText)", js);
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }
}
