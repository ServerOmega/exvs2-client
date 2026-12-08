using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 win-loss] Win/loss counters as the previous card server kept them: local versus (SaveVsmResult) counts in the
/// totals and in Shuffle (shuffle_flag) or Team (SaveWinLossRecordCommand); online results count in the totals and in Class
/// solo/team, Fes or Free whether solo or paired; other online modes count in the totals only (SaveOnlineWinLossRecordCommand).
/// </summary>
public class WinLossParityTests
{
    private static CardRecord Card() => new() { Uid = "u1", Key = new byte[32], PilotId = 1001, Name = "TEST" };

    private static Request.Types.SaveVsmResult Local(bool win, bool shuffle)
    {
        var s = ProtoRequired.Fill(new Request.Types.SaveVsmResult { ShuffleFlag = shuffle });
        s.Result.WinFlag = win;
        return s;
    }

    private static Request.Types.SaveVsmOnResult Online(OnlineMatchingMode mode, bool win, bool shuffle)
    {
        var s = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult { ShuffleFlag = shuffle });
        s.Result.WinFlag = win;
        s.Result.OnlineMatchingMode = mode;
        return s;
    }

    [Fact]
    public void Local_versus_counts_in_total_and_shuffle_or_team()
    {
        var c = Card();
        var at = DateTimeOffset.UtcNow;
        ResultApplier.ApplyOffline(c, Local(true, shuffle: true), at);
        ResultApplier.ApplyOffline(c, Local(false, shuffle: true), at);
        ResultApplier.ApplyOffline(c, Local(false, shuffle: true), at);
        ResultApplier.ApplyOffline(c, Local(true, shuffle: false), at);
        ResultApplier.ApplyOffline(c, Local(false, shuffle: false), at);
        var p = c.Profile;
        Assert.Equal((2u, 3u), (p.TotalWin, p.TotalLose));
        Assert.Equal((1u, 2u), (p.ShuffleWin, p.ShuffleLose));
        Assert.Equal((1u, 1u), (p.TeamWin, p.TeamLose));
        Assert.Equal((0u, 0u, 0u, 0u), (p.FreeWin, p.FreeLose, p.ClassSoloWin, p.ClassTeamWin));
    }

    [Fact]
    public void Online_free_counts_in_free_solo_or_paired_and_never_in_shuffle()
    {
        var c = Card();
        var at = DateTimeOffset.UtcNow;
        ResultApplier.ApplyOnline(c, Online(OnlineMatchingMode.OmmFree, true, shuffle: true), at);
        ResultApplier.ApplyOnline(c, Online(OnlineMatchingMode.OmmFree, false, shuffle: false), at);
        var p = c.Profile;
        Assert.Equal((1u, 1u), (p.FreeWin, p.FreeLose));
        Assert.Equal((1u, 1u), (p.TotalWin, p.TotalLose));
        Assert.Equal((0u, 0u, 0u, 0u), (p.ShuffleWin, p.ShuffleLose, p.TeamWin, p.TeamLose));
    }

    [Theory]
    [InlineData(OnlineMatchingMode.OmmPub)]
    [InlineData(OnlineMatchingMode.OmmPrivate)]
    [InlineData(OnlineMatchingMode.OmmLocation)]
    [InlineData(OnlineMatchingMode.OmmEvent)]
    public void Other_online_modes_count_in_the_totals_only(OnlineMatchingMode mode)
    {
        var c = Card();
        ResultApplier.ApplyOnline(c, Online(mode, true, shuffle: true), DateTimeOffset.UtcNow);
        ResultApplier.ApplyOnline(c, Online(mode, false, shuffle: false), DateTimeOffset.UtcNow);
        var p = c.Profile;
        Assert.Equal((1u, 1u), (p.TotalWin, p.TotalLose));
        Assert.Equal(0u, p.ShuffleWin + p.ShuffleLose + p.TeamWin + p.TeamLose + p.FreeWin + p.FreeLose + p.FesWin + p.FesLose
            + p.ClassSoloWin + p.ClassSoloLose + p.ClassTeamWin + p.ClassTeamLose);
    }

    [Fact]
    public void Online_class_and_fes_keep_their_counters()
    {
        var c = Card();
        var at = DateTimeOffset.UtcNow;
        ResultApplier.ApplyOnline(c, Online(OnlineMatchingMode.OmmClass, true, shuffle: true), at);    // solo class
        ResultApplier.ApplyOnline(c, Online(OnlineMatchingMode.OmmClass, false, shuffle: false), at);  // team class
        ResultApplier.ApplyOnline(c, Online(OnlineMatchingMode.OmmFes, true, shuffle: true), at);
        var p = c.Profile;
        Assert.Equal((1u, 0u, 0u, 1u), (p.ClassSoloWin, p.ClassSoloLose, p.ClassTeamWin, p.ClassTeamLose));
        Assert.Equal((1u, 0u), (p.FesWin, p.FesLose));
        Assert.Equal((2u, 1u), (p.TotalWin, p.TotalLose));
        Assert.Equal(0u, p.ShuffleWin + p.ShuffleLose);
    }

    [Fact]
    public async Task A_resent_local_result_is_counted_once()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(302));
        var r = cab.R(MethodType.MthdSaveVsmResult);
        r.SaveVsmResult = Local(true, shuffle: false);
        r.SaveVsmResult.SessionId = session;
        r.SaveVsmResult.PilotId = pilot;
        r.SaveVsmResult.Result.PlayedAt = 1_800_000_000;
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        var p = s.Ctx.Cards.FindByPilot(pilot)!.Profile;
        Assert.Equal((1u, 1u), (p.TotalWin, p.TeamWin));
    }
}
