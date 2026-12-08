using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 quick start] The Quick Start choices a result carries are saved on the card and sent back in LoadCard while
/// Quick Start is on, like the previous card server (SaveQuickStartSettingCommand / LoadQuickStartInfoCommand). Synthetic cards only.
/// </summary>
public class QuickStartSaveTests
{
    private static QuickStartInfo Info(uint mode, uint suit0, uint? suit1 = null, uint? rule = null)
    {
        var q = new QuickStartInfo { GameMode = mode, TeamType = 1, MstMobileSuitId0 = suit0, BurstType0 = 2, StageId = 7 };
        if (suit1 is { } s1) { q.MstMobileSuitId1 = s1; q.BurstType1 = 3; }
        if (rule is { } r) q.RuleType = r;
        return q;
    }

    private static CardRecord Card() => new() { Uid = "u1", Key = new byte[32], PilotId = 1001, Name = "TEST" };

    [Fact]
    public void Every_result_kind_that_carries_quick_start_saves_it()
    {
        var at = DateTimeOffset.UtcNow;
        var card = Card();

        var on = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult());
        on.Result.QuickStartInfo = Info(1, 11, suit1: 12, rule: 4);
        ResultApplier.ApplyOnline(card, on, at);
        var q = card.LoadCard.MobileUserGroup.QuickStartInfo;
        Assert.Equal((1u, 4u, 1u, 11u, 2u, 12u, 3u, 7u), (q.GameMode, q.RuleType, q.TeamType, q.MstMobileSuitId0, q.BurstType0, q.MstMobileSuitId1, q.BurstType1, q.StageId));

        var vsm = ProtoRequired.Fill(new Request.Types.SaveVsmResult());
        vsm.Result.QuickStartInfo = Info(3, 21);
        ResultApplier.ApplyOffline(card, vsm, at);
        q = card.LoadCard.MobileUserGroup.QuickStartInfo;
        Assert.Equal((3u, 21u), (q.GameMode, q.MstMobileSuitId0));
        Assert.False(q.HasRuleType);                       // no rule in the result: no rule saved
        Assert.Equal((12u, 3u), (q.MstMobileSuitId1, q.BurstType1));   // second suit left out: the stored one stays

        var pr = ProtoRequired.Fill(new Request.Types.SavePracticeResult());
        pr.Result.QuickStartInfo = Info(4, 31);
        ResultApplier.ApplyPractice(card, pr, at);
        Assert.Equal(31u, card.LoadCard.MobileUserGroup.QuickStartInfo.MstMobileSuitId0);

        var vsc = ProtoRequired.Fill(new Request.Types.SaveVscResult());
        vsc.Result.QuickStartInfo = Info(2, 41);
        ResultApplier.ApplyVsc(card, vsc, at);
        Assert.Equal(41u, card.LoadCard.MobileUserGroup.QuickStartInfo.MstMobileSuitId0);

        var vst = ProtoRequired.Fill(new Request.Types.SaveVstResult());
        vst.QuickStartInfo = Info(5, 51);
        ResultApplier.ApplyVst(card, vst, at);
        Assert.Equal(51u, card.LoadCard.MobileUserGroup.QuickStartInfo.MstMobileSuitId0);
    }

    [Fact]
    public void A_result_without_quick_start_leaves_the_saved_choices()
    {
        var card = Card();
        var on = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult());
        on.Result.QuickStartInfo = Info(1, 11);
        ResultApplier.ApplyOnline(card, on, DateTimeOffset.UtcNow);
        var plain = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult());
        plain.Result.QuickStartInfo = null;
        ResultApplier.ApplyOnline(card, plain, DateTimeOffset.UtcNow);
        Assert.Equal(11u, card.LoadCard.MobileUserGroup.QuickStartInfo.MstMobileSuitId0);
    }

    [Fact]
    public async Task LoadCard_sends_the_saved_choices_only_while_quick_start_is_on()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(301));
        var res = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_000);
        res.SaveVsmOnResult.Result.QuickStartInfo = Info(1, 61, suit1: 62);
        Assert.Equal(Error.Success, (await s.Send(res)).Error);

        var off = await s.Send(cab.Load(session, pilot));
        Assert.Null(off.LoadCard.MobileUserGroup.QuickStartInfo);

        var rec = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(61u, rec.LoadCard.MobileUserGroup.QuickStartInfo.MstMobileSuitId0);   // kept while off
        s.Ctx.Cards.Update(rec.CardId, x => { x.User.CustomizeGroup.QuickStartFlag = true; return true; });

        var on = await s.Send(cab.Load(session, pilot));
        Assert.Equal(Error.Success, on.Error);
        var q = on.LoadCard.MobileUserGroup.QuickStartInfo;
        Assert.NotNull(q);
        Assert.Equal((1u, 61u, 62u), (q.GameMode, q.MstMobileSuitId0, q.MstMobileSuitId1));
    }
}
