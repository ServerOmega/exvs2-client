using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 ex tutorial] A new card is offered the EX tutorial notice; once a LoadCard says the cab showed it
/// (ex_tutorial_disp_flag), the card stops offering it, like the previous card server (ExTutorialCommand). Synthetic cards only.
/// </summary>
public class ExTutorialFlagTests
{
    [Fact]
    public async Task The_notice_is_offered_until_the_cab_reports_it_shown()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(304);
        var (session, pilot) = await cab.Login(s, card);
        Assert.True(s.Ctx.Cards.FindByPilot(pilot)!.Profile.ExTutorialPlayableFlag);

        // a LoadCard without the flag (or with it false) changes nothing
        var plain = cab.Load(session, pilot);
        plain.LoadCard.ExTutorialDispFlag = false;
        Assert.Equal(Error.Success, (await s.Send(plain)).Error);
        Assert.True(s.Ctx.Cards.FindByPilot(pilot)!.Profile.ExTutorialPlayableFlag);

        var shown = cab.Load(session, pilot);
        shown.LoadCard.ExTutorialDispFlag = true;
        Assert.Equal(Error.Success, (await s.Send(shown)).Error);
        Assert.False(s.Ctx.Cards.FindByPilot(pilot)!.Profile.ExTutorialPlayableFlag);

        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        Assert.False(pre.PreLoadCard.LoadPlayer.ExTutorialPlayableFlag);
    }
}
