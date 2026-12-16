using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-14 prepare check] A room that fails while the game is preparing the match (still in Practice, before loading),
/// where the game's own connection check timed out and nobody can be named: Current room says the check timed out instead of
/// "A player's game couldn't connect." or "no battle was played".</summary>
public class RoomPrepareCheckTests
{
    private const uint Room = 2810174362;

    private static RoomSeat Seat(uint pilot, string name, bool you = false) =>
        new(1, you, false, "peer", "Server A", name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, pilot), SeatKeys.Serial(Room, "SERIAL-" + pilot));

    private static RoomSnap Snap(params RoomSeat[] seats) => new(Room, "mix-match", true, "Server A", 30, seats);

    private static PreBattleStore.Report Pre(uint pilot, int udpHp, DateTimeOffset at, params (uint Pilot, uint Rtt)[] peers) =>
        new(at, pilot, 0, 0, 0, peers.Select(p => new PreBattleStore.Peer(p.Pilot, "SERIAL-" + p.Pilot, 0, p.Rtt, 0, 0)).ToList(), udpHp, 1, 0);

    private static List<string> Lines(JsonNode room) => room["issueLines"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();

    [Fact]
    public void The_prepare_check_words_cover_the_failed_results_only()
    {
        Assert.Equal("The game's connection check while preparing the match timed out.", ClientRoomIssues.PrepareCheck(3)!.Line);
        Assert.NotNull(ClientRoomIssues.PrepareCheck(4));
        Assert.NotNull(ClientRoomIssues.PrepareCheck(1));
        Assert.NotNull(ClientRoomIssues.PrepareCheck(2));
        Assert.Null(ClientRoomIssues.PrepareCheck(0));    // ok
        Assert.Null(ClientRoomIssues.PrepareCheck(5));    // ping limit: its own line
        Assert.Null(ClientRoomIssues.PrepareCheck(7));    // none
        Assert.Null(ClientRoomIssues.PrepareCheck(-1));
    }

    [Fact]
    public async Task A_finished_room_whose_prepare_check_timed_out_says_so()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 571, "PILOT");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 3, now));   // timeout, 0 peers
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(Seat(a.Pilot, "PILOT", you: true), Seat(9000, "MATE"), Seat(9001, "OTHER")), now);
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(20));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        Assert.True(room["neverStarted"]!.GetValue<bool>());
        Assert.Equal(new[] { "The game's connection check while preparing the match timed out." }, Lines(room));
        Assert.DoesNotContain("SERIAL", room.ToJsonString());
    }

    [Fact]
    public async Task A_live_room_still_preparing_shows_the_timeout_as_trouble_connecting()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 572, "PILOT");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(Seat(a.Pilot, "PILOT", you: true), Seat(9000, "MATE")), now);
        var before = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Empty(Lines(before));                                   // nothing failed yet
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 3, DateTimeOffset.UtcNow));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("live", room["state"]!.GetValue<string>());
        Assert.Equal("the game's connection check while preparing the match timed out.", room["issueText"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_named_seat_or_a_ping_limit_keeps_its_own_reason()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 573, "PILOT");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 5, now, (9000, 16), (9001, 330)));
        var seats = new[] { Seat(a.Pilot, "PILOT", you: true), Seat(9000, "MATE"), Seat(9001, "FAR") };
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(seats) with { EndReason = "failed" }, now);
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Contains("Ping to FAR was too high to start (about 330 ms).", Lines(room));
        Assert.DoesNotContain(Lines(room), l => l.Contains("preparing"));
    }

    [Fact]
    public async Task A_played_room_and_a_check_that_passed_explain_nothing()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 574, "PILOT");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 0, now, (9000, 30)));
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(Seat(a.Pilot, "PILOT", you: true), Seat(9000, "MATE")), now);
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(5));
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.DoesNotContain(Lines(room), l => l.Contains("preparing"));

        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 3, DateTimeOffset.UtcNow));
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(Seat(a.Pilot, "PILOT", you: true), Seat(9000, "MATE")) with { EndReason = "played" }, DateTimeOffset.UtcNow);
        var played = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.DoesNotContain(Lines(played), l => l.Contains("preparing"));
    }

    [Fact]
    public async Task A_cancelled_match_with_no_result_still_says_the_connection_check_failed()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 575, "PILOT");
        c.Rt.Parity.Here.Seen(a.Id);
        var now = DateTimeOffset.UtcNow;
        c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 4, now));   // no packets, nobody named
        var snap = Snap(Seat(a.Pilot, "PILOT", you: true), Seat(9000, "MATE")) with { Ended = "drop", EndReason = "drop" };
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, snap, now);
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("drop", room["ended"]!.GetValue<string>());
        Assert.Equal(new[] { "The game's connection check while preparing the match got no packets." }, Lines(room));
        Assert.DoesNotContain("lost connection", room["issueText"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_named_cause_stays_when_the_connection_check_also_failed()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        ClientRoomIssues.Ipv6Override = () => false;
        try
        {
            var a = await CurrentRoomTests.MakeCard(c, 576, "PILOT");
            c.Rt.Parity.Here.Seen(a.Id);
            var now = DateTimeOffset.UtcNow;
            c.Rt.Server!.Context!.Game.PreBattle.Note(Pre(a.Pilot, 3, now));
            var snap = Snap(Seat(a.Pilot, "PILOT", you: true) with { Issues = new[] { "dead" }, DeadKind = "silent" },
                Seat(9000, "MATE")) with { Ended = "drop", EndReason = "drop" };
            c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, snap, now);
            var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
            Assert.Contains("lost connection during setup because this PC has no IPv6", room["issueText"]!.GetValue<string>());
            Assert.DoesNotContain(Lines(room), l => l.Contains("preparing"));
        }
        finally { ClientRoomIssues.Ipv6Override = null; }
    }
}
