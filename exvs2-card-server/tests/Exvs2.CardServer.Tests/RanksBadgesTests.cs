using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08 ranks-badges] Badge (VS. Route Battle rank), badge points, Route Battle continue data and the tag
/// team partner snapshot, matching what the Server-Infinite 1.13.3 card server sends the game. Synthetic cards only.</summary>
public class RanksBadgesTests
{
    private static Request Research(FakeCab cab, string session, uint pilot, uint badge)
    {
        var r = cab.R(MethodType.MthdSaveUserPlayResearchData);
        r.SaveUserPlayResearchData = ProtoRequired.Fill(new Request.Types.SaveUserPlayResearchData { SessionId = session, PilotId = pilot, BadgeId = badge, PlayerLevelId = 5 });
        return r;
    }

    [Fact]
    public async Task Research_data_keeps_the_badge_the_game_reports_and_the_card_sends_it_back()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(9101);
        var (session, pilot) = await cab.Login(s, card);
        Assert.Equal(Coverage.Implemented, GameService.Table[MethodType.MthdSaveUserPlayResearchData]);

        var up = await s.Send(Research(cab, session, pilot, 12));
        Assert.Equal(Error.Success, up.Error);
        Assert.NotNull(up.SaveUserPlayResearchData);
        Assert.Equal(12u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);

        // rank down is the game's call too
        await s.Send(Research(cab, session, pilot, 11));
        Assert.Equal(11u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);

        // a pilot that isn't the session's card, or an unknown session, changes nothing and still answers success
        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot + 1, 40))).Error);
        Assert.Equal(Error.Success, (await s.Send(Research(cab, "no-such-session", pilot, 40))).Error);
        Assert.Equal(11u, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeId);

        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(11u, pre.PreLoadCard.User.BadgeId);
    }

    [Fact]
    public async Task Badge_points_follow_the_signed_change_the_game_sends()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(9102);
        var (session, pilot) = await cab.Login(s, card);
        var r = cab.R(MethodType.MthdSaveVscResult);
        var save = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        save.Result.ObtainedBadgePoint = -5;   // a lost Route Battle (root_lose_badge_point)
        r.SaveVscResult = save;
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        Assert.Equal(-5, s.Ctx.Cards.FindByPilot(pilot)!.User.BadgeExp);

        var on = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmClass, 1_800_000_000);
        on.SaveVsmOnResult.Result.ObtainedBadgePoint = 20;
        on.SaveVsmOnResult.Result.BadgeId = 3;
        await s.Send(on);
        var after = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((15, 3u), (after.User.BadgeExp, after.User.BadgeId));
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(15, pre.PreLoadCard.User.BadgeExp);
    }

    [Fact]
    public async Task Route_continue_data_is_kept_with_save_data_info_and_cleared_without_it()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(9103));
        var st = cab.R(MethodType.MthdSaveStageResult);
        var stage = ProtoRequired.Fill(new Request.Types.SaveStageResult { SessionId = session, PilotId = pilot });
        stage.Result.Difficulty = 4;
        stage.Result.StageNum = 1;
        stage.Result.StageClearFlag = true;
        stage.Result.StageClearScore = 5000;
        stage.Result.AfterGauge = 70;
        stage.Result.SaveDataInfo = ProtoRequired.Fill(new Request.Types.SaveStageResult.Types.PlayResultGroup.Types.SaveDataInfo { PatternId = 1, Difficulty = 4, StageNum = 2, BossId1 = 9, MaxGauge = 100 });
        st.SaveStageResult = stage;
        Assert.Equal(Error.Success, (await s.Send(st)).Error);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((4u, 2u, 70u), (card.LoadCard.MobileUserGroup.SaveDataInfo.Difficulty, card.LoadCard.MobileUserGroup.SaveDataInfo.StageNum, card.LoadCard.MobileUserGroup.SaveDataInfo.CurrentGauge));
        Assert.Equal(5000u, Assert.Single(card.LoadCard.PilotDataGroup.HighScoreInfo, x => x.Difficulty == 4).ClearScore1);

        // the route ended (lost or given up): no save_data_info, nothing left to continue; the best record stays
        stage.Result.StageNum = 2;
        stage.Result.StageClearFlag = false;
        stage.Result.SaveDataInfo = null;
        stage.Result.PlayedAt += 10;
        st.SaveStageResult = stage;
        Assert.Equal(Error.Success, (await s.Send(st)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Null(card.LoadCard.MobileUserGroup.SaveDataInfo);
        Assert.Equal(5000u, Assert.Single(card.LoadCard.PilotDataGroup.HighScoreInfo, x => x.Difficulty == 4).ClearScore1);
    }

    [Fact]
    public async Task Tag_team_reply_carries_the_local_partners_level_badge_class_and_name()
    {
        await using var s = await TestServer.Start();
        var cabA = new FakeCab("FAKEPCB00001");
        var cabB = new FakeCab("FAKEPCB00002");
        var (_, pilotB) = await cabB.Login(s, FakeCard.Make(9105));
        var b = s.Ctx.Cards.FindByPilot(pilotB)!;
        s.Ctx.Cards.Update(b.CardId, x =>
        {
            x.Name = "PARTNER";
            x.User.PlayerName = "PARTNER";
            x.Profile.PlayerLevelId = 42;
            x.Profile.ClassIdTeam = 3;
            x.Profile.GradeTeam = 4;
            x.User.BadgeId = 17;
            return true;
        });
        var (sessionA, pilotA) = await cabA.Login(s, FakeCard.Make(9104));
        var a = s.Ctx.Cards.FindByPilot(pilotA)!;
        s.Ctx.Cards.Update(a.CardId, x =>
        {
            var lc = x.LoadCard.MobileUserGroup ??= new LcUser();
            lc.TagTeams.Add(new TagTeamGroup { Id = 7001, Name = "TEAM", PartnerId = pilotB, TagStatus = 1 });
            lc.TagTeams.Add(new TagTeamGroup { Id = 7002, Name = "AWAY", PartnerId = 999_999, TagStatus = 1, PartnerName = "Remote" });
            return true;
        });
        var load = await s.Send(cabA.Load(sessionA, pilotA));
        Assert.Equal(Error.Success, load.Error);
        var t = load.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == 7001);
        Assert.Equal((42u, 17u, 3u, 4u, "PARTNER"), (t.PartnerPlayerLevelId, t.PartnerBadgeId, t.PartnerClassId, t.PartnerGradeId, t.PartnerName));
        var away = load.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == 7002);
        Assert.False(away.HasPartnerBadgeId);
        Assert.Equal("Remote", away.PartnerName);
        // only the reply: the saved card is unchanged
        Assert.False(s.Ctx.Cards.FindByPilot(pilotA)!.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == 7001).HasPartnerBadgeId);
    }
}
