using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 badge] The cab's play report after each play carries the player's current badge; the card keeps it (badge
/// exp untouched), like the previous card server. Synthetic cards only.
/// </summary>
public class PlayReportBadgeTests
{
    private static Request Report(FakeCab cab, string session, uint pilot, uint badge)
    {
        var r = cab.R(MethodType.MthdSaveUserPlayResearchData);
        r.SaveUserPlayResearchData = ProtoRequired.Fill(new Request.Types.SaveUserPlayResearchData { SessionId = session, PilotId = pilot, BadgeId = badge });
        return r;
    }

    [Fact]
    public async Task The_reported_badge_is_kept_and_exp_stays()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(307));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, x => { x.User.BadgeId = 3; x.User.BadgeExp = 40; return true; });

        var r = await s.Send(Report(cab, session, pilot, 5));
        Assert.Equal(Error.Success, r.Error);
        Assert.NotNull(r.SaveUserPlayResearchData);
        var u = s.Ctx.Cards.FindByPilot(pilot)!.User;
        Assert.Equal((5u, 40), (u.BadgeId, u.BadgeExp));

        // no badge (0), another pilot or an ended session: acknowledged, nothing changes
        Assert.Equal(Error.Success, (await s.Send(Report(cab, session, pilot, 0))).Error);
        Assert.Equal(Error.Success, (await s.Send(Report(cab, session, pilot + 1, 7))).Error);
        Assert.Equal(Error.Success, (await s.Send(Report(cab, "no-such-session", pilot, 8))).Error);
        Assert.Equal(5u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
    }
}
