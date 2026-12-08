using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-08 badge resend] The cab's play report (SaveUserPlayResearchData) is remembered in the result ledger, so a
/// report sent again later cannot put back a badge the card has since moved off. Release rules stay: the cab always gets
/// success, badge 0 changes nothing, a pilot of 0 is accepted. Based on ideas and tests from PR 17 (ahhlun).
/// Synthetic cards only.
/// </summary>
public class BadgeResendTests
{
    private static Request Research(FakeCab cab, string session, uint pilot, uint badge, ulong playTime = 600)
    {
        var r = cab.R(MethodType.MthdSaveUserPlayResearchData);
        r.SaveUserPlayResearchData = ProtoRequired.Fill(new Request.Types.SaveUserPlayResearchData
        {
            SessionId = session, PilotId = pilot, BadgeId = badge, PlayTime = playTime,
            PlayerLevelId = 999, ClassIdSolo = 4, ClassIdTeam = 4,
        });
        return r;
    }

    private static int LedgerRows(TestServer s, long cardId, string kind)
    {
        using var c = s.Ctx.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM results WHERE card_id=$c AND kind=$k";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$k", kind);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Earned_route_badge_reloads_after_restart_without_changing_other_progression()
    {
        var s = await TestServer.Start();
        var cab = new FakeCab();
        var identity = FakeCard.Make(9301);
        var (session, pilot) = await cab.Login(s, identity);
        var vsc = cab.R(MethodType.MthdSaveVscResult);
        vsc.SaveVscResult = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        vsc.SaveVscResult.Result.ObtainedBadgePoint = 17;
        Assert.Equal(Error.Success, (await s.Send(vsc)).Error);
        var before = s.Ctx.Cards.FindByPilot(pilot)!;
        var expectedUser = before.User.Clone();
        expectedUser.BadgeId = 8;
        var historyBefore = new Core.Play.CombatStats(s.Ctx.Db).ForCard(before.CardId).HistoryTotal;
        var countBefore = s.Ctx.Cards.ResultCount(before.CardId);

        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 8))).Error);
        var saved = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(expectedUser, saved.User);
        Assert.Equal(before.Profile, saved.Profile);
        Assert.Equal(before.LoadCard, saved.LoadCard);
        Assert.Equal(before.LastPlayedAt, saved.LastPlayedAt);
        Assert.Equal(historyBefore, new Core.Play.CombatStats(s.Ctx.Db).ForCard(saved.CardId).HistoryTotal);
        Assert.Equal(countBefore, s.Ctx.Cards.ResultCount(saved.CardId));   // the remembered report is not a result
        Assert.Equal(1, LedgerRows(s, saved.CardId, CardStore.BadgeReportKind));

        var dir = await s.StopKeepData();
        await using var reopened = await TestServer.Start(dir: dir);
        var pre = await reopened.Send(cab.PreLoad(identity));
        Assert.Equal(Error.Success, pre.Error);
        Assert.Equal(8u, pre.PreLoadCard.User.BadgeId);
        Assert.Equal(17, pre.PreLoadCard.User.BadgeExp);
        Assert.Equal(before.Profile, pre.PreLoadCard.LoadPlayer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Online_and_research_snapshots_agree_in_either_order_and_old_retries_do_not_undo_changes(bool researchFirst)
    {
        var s = await TestServer.Start();
        var cab = new FakeCab();
        var identity = FakeCard.Make(9302);
        var (session, pilot) = await cab.Login(s, identity);
        var research = Research(cab, session, pilot, 8);
        var online = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_000);
        online.SaveVsmOnResult.Result.BadgeId = 8;
        online.SaveVsmOnResult.Result.ObtainedBadgePoint = 7;
        foreach (var r in researchFirst ? new[] { research, online } : new[] { online, research })
            Assert.Equal(Error.Success, (await s.Send(r)).Error);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((8u, 7), (card.User.BadgeId, card.User.BadgeExp));

        // A later game report may demote the badge. Old retries must not restore a larger ID.
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 2, playTime: 601))).Error);
        online.RequestId = "online-retry";
        research.RequestId = "research-retry";
        Assert.Equal(Error.Success, (await s.Send(online)).Error);
        Assert.Equal(Error.Success, (await s.Send(research)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((2u, 7), (card.User.BadgeId, card.User.BadgeExp));
        Assert.Equal(1u, card.Profile.TotalWin);
        Assert.Equal(1, s.Ctx.Cards.ResultCount(card.CardId));            // the online result only
        Assert.Equal(2, LedgerRows(s, card.CardId, CardStore.BadgeReportKind));   // reports with badge 8 and 2
        Assert.Single(new Core.Play.CombatStats(s.Ctx.Db).ForCard(card.CardId).History);

        // Same again after a restart, in a new session.
        var dir = await s.StopKeepData();
        await using var reopened = await TestServer.Start(dir: dir);
        var (newSession, _) = await cab.Login(reopened, identity);
        research.SaveUserPlayResearchData.SessionId = newSession;
        online.SaveVsmOnResult.SessionId = newSession;
        Assert.Equal(Error.Success, (await reopened.Send(research)).Error);
        Assert.Equal(Error.Success, (await reopened.Send(online)).Error);
        card = reopened.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((2u, 7), (card.User.BadgeId, card.User.BadgeExp));
        Assert.Equal(1, reopened.Ctx.Cards.ResultCount(card.CardId));
    }

    [Fact]
    public async Task A_report_that_matched_the_kept_badge_is_remembered_too()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(9303));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c => { c.User.BadgeId = 8; return true; });

        // Same badge as kept: nothing changes, but the report is remembered.
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 8))).Error);
        Assert.Equal(1, LedgerRows(s, id, CardStore.BadgeReportKind));
        // The game later lowers the badge.
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 3, playTime: 700))).Error);
        Assert.Equal(3u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        // The first report comes again: ignored.
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 8))).Error);
        Assert.Equal(3u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
    }

    [Fact]
    public async Task Badge_zero_pilot_zero_and_invalid_reports_answer_success_and_follow_the_release_rules()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(9304));
        var (_, otherPilot) = await new FakeCab("FAKEPCB00002").Login(s, FakeCard.Make(9305));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c => { c.User.BadgeId = 9; c.User.BadgeExp = 40; return true; });

        // badge 0 (sent, or left out) never clears the badge
        var zero = Research(cab, session, pilot, 0);
        Assert.Equal(Error.Success, (await s.Send(zero)).Error);
        zero.SaveUserPlayResearchData.ClearBadgeId();
        Assert.Equal(Error.Success, (await s.Send(zero)).Error);
        Assert.Equal((9u, 40), (s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeExp));

        // pilot 0 is accepted, as before
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, 0, 6))).Error);
        Assert.Equal(6u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);

        // unknown session, ended session, another pilot, no body: success, nothing changes, nothing remembered
        var rows = LedgerRows(s, id, CardStore.BadgeReportKind);
        var otherBefore = s.Ctx.Cards.FindByPilot(otherPilot)!.User;
        Assert.Equal(Error.Success, (await s.Send(Research(cab, "no-such-session", pilot, 12))).Error);
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, otherPilot, 12))).Error);
        var noBody = cab.R(MethodType.MthdSaveUserPlayResearchData);
        Assert.Equal(Error.Success, (await s.Send(noBody)).Error);
        s.Ctx.Cards.EndSessions(id);
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 12, playTime: 800))).Error);
        Assert.Equal(6u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
        Assert.Equal(otherBefore, s.Ctx.Cards.FindByPilot(otherPilot)!.User);
        Assert.Equal(rows, LedgerRows(s, id, CardStore.BadgeReportKind));

        // badge numbers above the cap are not kept
        var (session2, pilot2) = await cab.Login(s, FakeCard.Make(9304));
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session2, pilot2, ResultApplier.MaxBadgeId + 1))).Error);
        Assert.Equal(6u, s.Ctx.Cards.FindByPilot(pilot2)!.User.BadgeId);
    }

    [Fact]
    public async Task A_card_bundle_carries_the_remembered_reports_as_keys_not_as_results()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var cab = new FakeCab();
        var identity = FakeCard.Make(9306);
        var (session, pilot) = await cab.Login(a, identity);
        Assert.Equal(Error.Success, (await a.Send(Research(cab, session, pilot, 8))).Error);
        Assert.Equal(Error.Success, (await a.Send(Research(cab, session, pilot, 2, playTime: 601))).Error);
        var card = a.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(2u, card.User.BadgeId);

        var w = new StringWriter();
        CardExchange.Export(a.Ctx.Cards, "a", w);
        var lines = w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var line = JsonNode.Parse(lines[1])!.AsObject();
        Assert.Empty(line["results"]!.AsArray());
        Assert.Equal(2, line["badgeReportKeys"]!.AsArray().Count);

        var rep = CardExchange.Import(b.Ctx.Cards, new StringReader(w.ToString()), "a", dryRun: false);
        Assert.Equal(1, rep.Imported);
        var moved = b.Ctx.Cards.FindByUid(card.Uid)!;
        Assert.Equal(0, b.Ctx.Cards.ResultCount(moved.CardId));
        Assert.Equal(2, LedgerRows(b, moved.CardId, CardStore.BadgeReportKind));

        // On the new server the old report (badge 8) is sent again, in a new session: still ignored.
        var (session2, _) = await cab.Login(b, identity);
        Assert.Equal(Error.Success, (await b.Send(Research(cab, session2, pilot, 8))).Error);
        Assert.Equal(2u, b.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);
    }
}
