using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04 EXV-144] In a class solo room the game doesn't keep the matchmaker's groups as teams: once a result is
/// saved, the room page takes the teams from the game.</summary>
public class RoomTeamsFromGameTests
{
    static RoomSeat Seat(int side, string? pk, bool cpu = false) =>
        new(side, false, cpu, "self", "Server A", cpu ? null : "P", false, "NA", 5, "wired", "stable", 0, 0, 0, pk, null);

    static MatchNet.Player P(string pk, string team) =>
        new(pk, team, false, true, false, "P", false, 0, null, null, 0, "unknown", null, null, null, null, pk);

    static MatchNet.Summary Sum(params MatchNet.Player[] ps) =>
        new(false, null, 0, true, "Ranked", 1, ps, Array.Empty<MatchNet.Link>(), Array.Empty<string>());

    [Fact]
    public void Game_result_teams_replace_the_matchmaker_groups()
    {
        // matchmaker groups: {a, b} vs {c, d}; the game played {a, c} vs {b, d}
        var seats = new[] { Seat(1, "a"), Seat(1, "b"), Seat(2, "c"), Seat(2, "d") };
        var t = ClientCurrentRoom.GameTeams(seats, Sum(P("a", "yours"), P("c", "yours"), P("b", "theirs"), P("d", "theirs")));
        Assert.NotNull(t);
        Assert.Equal(t!["a"], t["c"]);
        Assert.Equal(t["b"], t["d"]);
        Assert.NotEqual(t["a"], t["b"]);
    }

    [Fact]
    public void No_result_or_an_unmatched_player_keeps_the_matchmaker_groups()
    {
        var seats = new[] { Seat(1, "a"), Seat(1, "b"), Seat(2, "c"), Seat(2, "d") };
        Assert.Null(ClientCurrentRoom.GameTeams(seats, null));
        Assert.Null(ClientCurrentRoom.GameTeams(seats, Sum(P("a", "yours"), P("b", "theirs"), P("c", "unknown"))));
    }

    [Fact]
    public void Cpu_seats_fill_the_team_with_room()
    {
        var seats = new[] { Seat(1, "a"), Seat(1, null, cpu: true), Seat(2, "c"), Seat(2, null, cpu: true) };
        var t = ClientCurrentRoom.GameTeams(seats, Sum(P("a", "yours"), P("c", "theirs")));
        Assert.NotNull(t);
        Assert.Equal(2, t!.Values.Count(v => v == 1));
        Assert.Equal(2, t.Values.Count(v => v == 2));
    }

    [Fact]
    public void Room_page_has_the_one_line_notes()
    {
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        Assert.Contains("data-room-nokey", js);
        Assert.Contains("data-room-teams-note", js);
        Assert.Contains("Settings > Images", js);
    }
}
