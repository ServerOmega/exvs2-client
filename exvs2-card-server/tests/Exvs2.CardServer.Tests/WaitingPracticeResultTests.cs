using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 waiting practice] A CPU fight while waiting for a match (room ids 0x7F000000..0x7FFFFFFF) is acknowledged and
/// ignored: no ledger row, no stats, no leaderboard claim, like the previous card server. Synthetic cards only.
/// </summary>
public class WaitingPracticeResultTests
{
    [Theory]
    [InlineData(0x7F000000u, true)]
    [InlineData(0x7FFFFFFFu, true)]
    [InlineData(0x7EFFFFFFu, false)]
    [InlineData(0x80000001u, false)]   // custom room from another server: a real match
    [InlineData(0xFF000001u, false)]
    [InlineData(12345u, false)]
    public void Practice_room_range_matches_the_matchmaker(uint room, bool practice) =>
        Assert.Equal(practice, GameService.IsWaitingPracticeRoomId(room));

    [Fact]
    public async Task A_waiting_practice_result_changes_nothing_and_a_real_one_still_counts()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(303));
        var activity = new List<string>();
        s.Ctx.Game.Activity += activity.Add;

        var practice = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_000);
        practice.SaveVsmOnResult.Result.RoomId = 0x7F000042u;
        var r = await s.Send(practice);
        Assert.Equal(Error.Success, r.Error);
        Assert.NotNull(r.SaveVsmOnResult);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(0, s.Ctx.Cards.ResultCount(card.CardId));
        Assert.Equal(0u, card.Profile.TotalWin + card.Profile.TotalLose);
        Assert.DoesNotContain("online_result", activity);

        var real = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_100);
        real.SaveVsmOnResult.Result.RoomId = 0x80000042u;
        Assert.Equal(Error.Success, (await s.Send(real)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(1, s.Ctx.Cards.ResultCount(card.CardId));
        Assert.Equal((1u, 1u), (card.Profile.TotalWin, card.Profile.FreeWin));
        Assert.Contains("online_result", activity);
    }
}
