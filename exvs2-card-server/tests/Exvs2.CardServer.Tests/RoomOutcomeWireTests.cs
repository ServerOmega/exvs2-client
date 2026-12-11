using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-10 room outcome] The optional presence fields "queue" and "lastRoom", the room view's "endReason", and the
/// "Match didn't start" decision. Written without a build (not run).</summary>
public class RoomOutcomeWireTests
{
    static ConnReply? Parse(string json) => PlayerListClient.ParseConn(JsonNode.Parse(json)!.AsObject());

    [Fact]
    public void Presence_queue_and_last_room_are_read()
    {
        var r = Parse("{\"queue\":{\"humans\":3,\"needed\":4},\"lastRoom\":{\"roomId\":77,\"endReason\":\"noshow\"}}")!;
        Assert.Equal((3, 4), r.Queue);
        Assert.Equal(((uint)77, "noshow"), r.LastRoom);
    }

    [Fact]
    public void An_older_server_without_the_fields_gives_nothing()
    {
        var r = Parse("{\"ok\":true}")!;
        Assert.Null(r.Queue);
        Assert.Null(r.LastRoom);
    }

    [Theory]
    [InlineData("{\"queue\":{\"humans\":9,\"needed\":4}}", 4)]
    [InlineData("{\"queue\":{\"humans\":1,\"needed\":2}}", 1)]
    public void The_count_never_goes_over_the_needed_humans(string json, int humans)
    {
        Assert.Equal(humans, Parse(json)!.Queue!.Value.Humans);
    }

    [Theory]
    [InlineData("{\"queue\":{\"humans\":-1,\"needed\":4}}")]
    [InlineData("{\"queue\":{\"humans\":2,\"needed\":1}}")]
    [InlineData("{\"queue\":\"3/4\"}")]
    [InlineData("{\"lastRoom\":{\"roomId\":5,\"endReason\":\"exploded\"}}")]
    [InlineData("{\"lastRoom\":{\"roomId\":0,\"endReason\":\"failed\"}}")]
    public void Nonsense_is_ignored(string json)
    {
        var r = Parse(json)!;
        Assert.Null(r.Queue);
        Assert.Null(r.LastRoom);
    }

    [Theory]
    [InlineData(null, true)]        // older server: the no-result rule
    [InlineData("drop", true)]
    [InlineData("played", false)]   // a battle was played, even if no result was saved here
    [InlineData("failed", true)]
    [InlineData("noshow", true)]
    public void The_end_reason_decides_match_didnt_start_when_the_server_sends_it(string? reason, bool notStarted)
    {
        Assert.Equal(notStarted, ClientCurrentRoom.NeverStarted(live: false, ended: null, summary: null, droppedSeats: 0, endReason: reason));
        Assert.False(ClientCurrentRoom.NeverStarted(live: true, ended: null, summary: null, droppedSeats: 0, endReason: reason));
    }

    [Fact]
    public void A_saved_result_still_means_played_when_the_server_says_nothing()
    {
        Assert.False(ClientCurrentRoom.NeverStarted(live: false, ended: null, summary: new object(), droppedSeats: 0));
    }
}
