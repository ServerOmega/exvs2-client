using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-13 badge after charge] At the end of a play the cab sends the charge (SaveCharge), which ends the card
/// session, and right after it the play report (SaveUserPlayResearchData) with the badge the game decided on. The report
/// must still reach its card. Synthetic cards only.
/// </summary>
public class BadgeAfterChargeTests
{
    private static Request Research(FakeCab cab, string session, uint pilot, uint badge, ulong playTime = 600)
    {
        var r = cab.R(MethodType.MthdSaveUserPlayResearchData);
        r.SaveUserPlayResearchData = ProtoRequired.Fill(new Request.Types.SaveUserPlayResearchData
        {
            SessionId = session, PilotId = pilot, BadgeId = badge, PlayTime = playTime,
        });
        return r;
    }

    private static int LedgerRows(TestServer s, long cardId)
    {
        using var c = s.Ctx.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM results WHERE card_id=$c AND kind=$k";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$k", CardStore.BadgeReportKind);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task The_badge_reported_after_the_charge_is_saved_and_survives_a_restart()
    {
        var s = await TestServer.Start();
        var cab = new FakeCab();
        var identity = FakeCard.Make(9401);
        var (session, pilot) = await cab.Login(s, identity);
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c => { c.User.BadgeId = 3; return true; });

        Assert.Equal(Error.Success, (await s.Send(cab.Charge())).Error);
        Assert.Null(s.Ctx.Cards.GetSession(session));                 // the charge ended the session, as before
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 5))).Error);
        Assert.Equal(5u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        Assert.Equal(1, LedgerRows(s, id));

        // The session is still ended: nothing brings it back as an open session.
        Assert.Null(s.Ctx.Cards.GetSession(session));

        var dir = await s.StopKeepData();
        await using var reopened = await TestServer.Start(dir: dir);
        var pre = await reopened.Send(cab.PreLoad(identity));
        Assert.Equal(Error.Success, pre.Error);
        Assert.Equal(5u, pre.PreLoadCard.User.BadgeId);
    }

    [Fact]
    public async Task A_report_resent_after_the_charge_is_not_applied_twice_and_another_pilot_is_refused()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(9402));
        var (_, otherPilot) = await new FakeCab("FAKEPCB00002").Login(s, FakeCard.Make(9403));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c => { c.User.BadgeId = 3; return true; });

        Assert.Equal(Error.Success, (await s.Send(cab.Charge())).Error);

        // another pilot on the ended session: acknowledged, nothing changes, nothing remembered
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, otherPilot, 9))).Error);
        Assert.Equal(3u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        Assert.Equal(0, LedgerRows(s, id));

        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 5))).Error);
        Assert.Equal(5u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        Assert.Equal(1, LedgerRows(s, id));

        // the game later lowers the badge; the earlier report (badge 5) sent again after the charge must not bring it back
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 2, playTime: 601))).Error);
        Assert.Equal(2u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 5))).Error);
        Assert.Equal(2u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        Assert.Equal(2, LedgerRows(s, id));

        // a session that was never seen is still ignored
        Assert.Equal(Error.Success, (await s.Send(Research(cab, "no-such-session", pilot, 9))).Error);
        Assert.Equal(2u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
    }

    [Fact]
    public async Task A_session_ended_any_other_way_is_not_remembered()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(9404));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c => { c.User.BadgeId = 3; return true; });

        s.Ctx.Cards.EndSessions(id);                                   // unlock / cab exit, not the charge
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 5))).Error);
        Assert.Equal(3u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        Assert.Equal(0, LedgerRows(s, id));
    }
}
