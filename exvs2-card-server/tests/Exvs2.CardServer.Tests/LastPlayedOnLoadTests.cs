using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 last played] Loading a card on a cab counts as playing it now, like the previous card server
/// (LatestPlayTimeUpdateCommand); a later result time still wins and the time never goes back. Synthetic cards only.
/// </summary>
public class LastPlayedOnLoadTests
{
    [Fact]
    public async Task LoadCard_updates_last_played()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var before = DateTimeOffset.UtcNow.AddSeconds(-2);
        var (session, pilot) = await cab.Login(s, FakeCard.Make(305));
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.NotNull(card.LastPlayedAt);
        Assert.True(card.LastPlayedAt >= before);
        Assert.Equal((ulong)card.LastPlayedAt!.Value.ToUnixTimeSeconds(), card.Profile.LastPlayedAt);

        // a result stamped later moves it on; a reload never moves it back
        var later = (ulong)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        Assert.Equal(Error.Success, (await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, later))).Error);
        Assert.Equal(Error.Success, (await s.Send(cab.Load(session, pilot))).Error);
        Assert.Equal(later, s.Ctx.Cards.FindByPilot(pilot)!.Profile.LastPlayedAt);
    }
}
