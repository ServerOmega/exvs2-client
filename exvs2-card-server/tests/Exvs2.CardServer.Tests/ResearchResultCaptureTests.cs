using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class ResearchResultCaptureTests
{
    [Fact]
    public async Task Only_found_player_communication_checks_raise_fresh_match_start_context()
    {
        await using var s = await TestServer.Start();
        var starts = new List<OnlineMatchStart>();
        s.Ctx.Game.OnlineMatchStarting += starts.Add;
        var req = ProtoRequired.Fill(new Request
        {
            Type = MethodType.MthdCheckCommunication,
            CheckCommunication = new Request.Types.CheckCommunication
            { PilotId = 123, StartDate = 456, ApplyId = 7, MatchingTryNum = 8, FoundPlayerFlag = false },
        });
        Assert.Equal(Error.Success, (await s.Send(req)).Error);
        Assert.Empty(starts);
        req.CheckCommunication.FoundPlayerFlag = true;
        Assert.Equal(Error.Success, (await s.Send(req)).Error);
        var actual = Assert.Single(starts);
        Assert.Equal((123u, 456UL, 7u, 8u), (actual.PilotId, actual.StartDate, actual.ApplyId, actual.MatchingTryNum));
    }

    [Fact]
    public async Task Committed_event_identifies_the_exact_persistent_row_and_duplicate_without_changing_normal_events()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(987));
        var committed = new List<CommittedOnlineResult>();
        var normal = 0;
        s.Ctx.Game.OnlineResultCommitted += committed.Add;
        s.Ctx.Game.OnlineResultSaved += _ => normal++;
        var first = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_794_730_125UL);
        first.SaveVsmOnResult.Result.RoomId = 1234;
        Assert.Equal(Error.Success, (await s.Send(first)).Error);
        Assert.Equal(Error.Success, (await s.Send(first)).Error);
        var second = cab.OnlineResult(session, pilot, false, OnlineMatchingMode.OmmFree, 1_794_730_500UL);
        second.SaveVsmOnResult.Result.RoomId = 5678;
        Assert.Equal(Error.Success, (await s.Send(second)).Error);
        Assert.Equal(3, normal);
        Assert.Equal(3, committed.Count);
        Assert.Equal(committed[0].ResultId, committed[1].ResultId);
        Assert.False(committed[0].IsDuplicate);
        Assert.True(committed[1].IsDuplicate);
        Assert.Equal(committed[0].ReceivedAt, committed[1].ReceivedAt);
        Assert.NotEqual(committed[0].ResultId, committed[2].ResultId);
        foreach (var item in committed)
        {
            var stored = new MatchNetStore(s.Ctx.Db).Get(item.ResultId, item.CardId);
            Assert.NotNull(stored);
            Assert.Equal(item.Report.RoomId, stored.Report.RoomId);
            Assert.Equal(item.Report.PlayedAt, stored.Report.PlayedAt);
        }
    }

    [Fact]
    public async Task Research_observer_failure_does_not_change_game_save_or_normal_room_signal()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(988));
        s.Ctx.Game.OnlineResultCommitted += _ => throw new IOException("observer unavailable");
        var normal = 0;
        s.Ctx.Game.OnlineResultSaved += _ => normal++;
        Assert.Equal(Error.Success, (await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_794_730_125UL))).Error);
        Assert.Equal(1, normal);
    }
}
