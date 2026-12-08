using Google.Protobuf;
using System.Net.Http.Headers;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;

namespace Exvs2.CardServer.Tests;

public class GameFlowTests
{
    [Fact]
    public async Task Boot_sequence_is_answered_with_complete_success_replies()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://127.0.0.1:28999/match";
        cfg.Matchmaking.StunHost = "127.0.0.1";
        await using var s = await TestServer.Start(cfg);
        var cab = new FakeCab();

        var reg = await s.Send(cab.RegisterPcb());
        Assert.Equal(Error.Success, reg.Error);
        var match = Assert.Single(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        Assert.Equal("http://127.0.0.1:28999/match", match.Uri);
        Assert.Equal(28999u, match.Port);
        var stun = Assert.Single(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun);
        Assert.Equal(3478u, stun.Port);

        // The order a cab used on 2026-11-17 (docs/spec/GAME-PROTOCOL.md §2).
        foreach (var t in new[] { MethodType.MthdRegisterPcbAck, MethodType.MthdLoadGameData, MethodType.MthdLoadClassMatch, MethodType.MthdSaveInsideData,
                     MethodType.MthdPing, MethodType.MthdSaveLog, MethodType.MthdLoadBlackList, MethodType.MthdLoadRanking, MethodType.MthdLoadSpotInfo,
                     MethodType.MthdCheckTelop, MethodType.MthdLoadTelop, MethodType.MthdCheckResourceData, MethodType.MthdCheckTime })
        {
            var r = cab.R(t);
            if (t == MethodType.MthdPing) r.Ping = new Request.Types.Ping();
            if (t == MethodType.MthdSaveInsideData) r.SaveInsideData = Protocol.ProtoRequired.Fill(new Request.Types.SaveInsideData());
            var resp = await s.Send(r);
            Assert.Equal(Error.Success, resp.Error);
        }
        var gd = await s.Send(cab.R(MethodType.MthdLoadGameData));
        Assert.Equal(60u, gd.LoadGameData.TrainingTimeLimit);
        Assert.Equal(1500u, (await s.Send(cab.R(MethodType.MthdLoadClassMatch))).LoadClassMatch.InitialRate);
        Assert.Single(s.Ctx.Cards.Cabinets());
    }

    [Fact]
    public async Task No_matchmaker_configured_means_no_server_info()
    {
        await using var s = await TestServer.Start();
        var reg = await s.Send(new FakeCab().RegisterPcb());
        Assert.Empty(reg.RegisterPcb.ServerInfo);
    }

    [Fact]
    public async Task New_card_registers_loads_saves_and_survives_a_restart()
    {
        var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(1);

        var pre = await s.Send(cab.PreLoad(card));
        Assert.True(pre.PreLoadCard.IsNewCard);
        Assert.Equal(AcidError.AcidSuccess, pre.PreLoadCard.AcidError);
        var reg = await s.Send(cab.Register(card, pre.PreLoadCard.SessionId));
        uint pilot = reg.RegisterCard.PilotId;
        Assert.InRange(pilot, 2_000_000_000u, 2_147_483_647u);
        var load = await s.Send(cab.Load(pre.PreLoadCard.SessionId, pilot));
        Assert.Equal(pilot, load.LoadCard.MobileUserGroup.MobileUserId);

        var played = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Equal(Error.Success, (await s.Send(cab.OnlineResult(pre.PreLoadCard.SessionId, pilot, true, OnlineMatchingMode.OmmFree, played))).Error);
        Assert.Equal(Error.Success, (await s.Send(cab.OnlineResult(pre.PreLoadCard.SessionId, pilot, false, OnlineMatchingMode.OmmClass, played + 300, afterRate: 1512))).Error);

        var dir = await s.StopKeepData();
        await using var s2 = await TestServer.Start(dir: dir);
        var again = await s2.Send(cab.PreLoad(card));
        Assert.False(again.PreLoadCard.IsNewCard);
        Assert.Equal(pilot, again.PreLoadCard.AmId);
        var p = again.PreLoadCard.LoadPlayer;
        Assert.Equal(pilot, p.PilotId);
        Assert.Equal(1u, p.TotalWin);
        Assert.Equal(1u, p.TotalLose);
        Assert.Equal(1u, p.FreeWin);
        Assert.Equal(1u, p.ClassSoloLose);
        Assert.Equal(1512f, p.RateSolo);
        Assert.Equal(2u, p.ClassIdSolo);
        Assert.Equal(3u, p.PlayerLevelId);
        Assert.Equal("PILOT", again.PreLoadCard.User.PlayerName);
    }

    [Fact]
    public async Task A_resent_result_is_counted_once()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(2));
        var save = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFes, 1_800_000_000);
        await s.Send(save);
        save.RequestId = "retry-1";       // a retry carries a new request id but the same result
        await s.Send(save);
        await s.Send(save);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(1u, card.Profile.TotalWin);
        Assert.Equal(1u, card.Profile.FesWin);
        Assert.Equal(1, s.Ctx.Cards.ResultCount(card.CardId));
    }

    [Fact]
    public async Task Result_saves_are_full_replies_and_keep_suit_use_and_badge_points()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(7));
        var on = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_000);
        on.SaveVsmOnResult.Result.MstMobileSuitId = 1011;
        on.SaveVsmOnResult.Result.ObtainedBadgePoint = 25;
        var r1 = await s.Send(on);
        Assert.Equal(Error.Success, r1.Error);
        Assert.NotNull(r1.SaveVsmOnResult);
        on.RequestId = "retry"; await s.Send(on);                   // a resend changes nothing
        var off = cab.R(MethodType.MthdSaveVsmResult);
        off.SaveVsmResult = ProtoRequired.Fill(new Request.Types.SaveVsmResult { PilotId = pilot, SessionId = session,
            Result = ProtoRequired.Fill(new Request.Types.SaveVsmResult.Types.PlayResultGroup { PlayedAt = 1_800_000_600, MstMobileSuitId = 1011, PlayerLevelId = 4 }) });
        var r2 = await s.Send(off);
        Assert.Equal(Error.Success, r2.Error);
        Assert.NotNull(r2.SaveVsmResult);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(2u, card.LoadCard.PilotDataGroup.MsSkills.Single(m => m.MstMobileSuitId == 1011).MsUsedNum);
        Assert.Equal(25, card.User.BadgeExp);
        Assert.Equal(4u, card.Profile.PlayerLevelId);
        Assert.Equal(Coverage.Implemented, GameService.Table[MethodType.MthdSaveVsmResult]);
        Assert.Equal(Coverage.Implemented, GameService.Table[MethodType.MthdSaveVsmOnResult]);
    }

    [Fact]
    public async Task Registering_twice_returns_the_same_card()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(3);
        var pre = await s.Send(cab.PreLoad(card));
        var a = await s.Send(cab.Register(card, pre.PreLoadCard.SessionId));
        var b = await s.Send(cab.Register(card, pre.PreLoadCard.SessionId));
        Assert.Equal(a.RegisterCard.PilotId, b.RegisterCard.PilotId);
        Assert.Equal(1, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task Card_values_are_normalised_like_card_ini()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(4);
        var (_, pilot) = await cab.Login(s, card);
        var lower = new FakeCard(" " + card.AccessCode + " ", card.ChipId.ToLowerInvariant());
        var pre = await s.Send(cab.PreLoad(lower));
        Assert.False(pre.PreLoadCard.IsNewCard);
        Assert.Equal(pilot, pre.PreLoadCard.AmId);
    }

    [Fact]
    public async Task Registration_can_be_closed()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Cards.AllowRegistration = false;
        await using var s = await TestServer.Start(cfg);
        var pre = await s.Send(new FakeCab().PreLoad(FakeCard.Make(5)));
        Assert.Equal(AcidError.AcidForbidden, pre.PreLoadCard.AcidError);
        Assert.Equal(0, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task Bad_sessions_and_wrong_cards_are_refused()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var load = await s.Send(cab.Load("0123456789abcdef0123456789abcdef", 1));
        Assert.Equal(Error.ErrTokenExpire, load.Error);

        var pre = await s.Send(cab.PreLoad(FakeCard.Make(6)));
        // RegisterCard with a different card than the session was opened for.
        var reg = await s.Send(cab.Register(FakeCard.Make(7), pre.PreLoadCard.SessionId));
        Assert.Equal(Error.ErrRequest, reg.Error);

        var noCard = cab.R(MethodType.MthdPreLoadCard);
        noCard.PreLoadCard = new Request.Types.PreLoadCard { IsCard = false, ChipId = "", MuchaCountryCode = "JPN" };
        // [2026-12-05] nothing to use is a card error the game can show, not a failed request
        var none = await s.Send(noCard);
        Assert.Equal(Error.Success, none.Error);
        Assert.Equal(AcidError.AcidNoUse, none.PreLoadCard.AcidError);
    }

    [Fact]
    public async Task Unknown_methods_get_err_request_and_garbage_gets_400()
    {
        await using var s = await TestServer.Start();
        var r = new FakeCab().R(MethodType.MthdLoadAccessCode);
        Assert.Equal(Error.ErrRequest, (await s.Send(r)).Error);

        using var bad = new ByteArrayContent(new byte[] { 0xff, 0xff, 0xff, 0x01 });
        bad.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        var resp = await s.Game.PostAsync("", bad);
        Assert.Equal(400, (int)resp.StatusCode);
        Assert.Equal(404, (int)(await s.Game.GetAsync("admin/v1/health")).StatusCode);
    }

    [Fact]
    public void Coverage_table_lists_every_method_the_schema_has_a_body_for()
    {
        foreach (var f in Request.Descriptor.Fields.InFieldNumberOrder().Where(f => f.FieldNumber > 1000))
        {
            var method = (MethodType)(f.FieldNumber - 1000 + (f.FieldNumber >= 1100 ? 0 : 0));
            Assert.True(GameService.Table.ContainsKey(method), $"{f.Name} ({f.FieldNumber}) has no coverage entry");
        }
    }

    [Fact]
    public async Task Cpu_results_are_applied_without_changing_online_win_counters()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(8));
        var r = cab.R(MethodType.MthdSaveVscResult);
        r.SaveVscResult = Protocol.ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        var row = Assert.Single(s.Ctx.Cards.Results(card.CardId, 10));
        Assert.Equal("vsc", row.Kind);
        Assert.True(row.Applied);
        Assert.Equal(0u, card.Profile.TotalWin);
        Assert.Equal(0u, card.Profile.TotalLose);
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        Assert.Single(s.Ctx.Cards.Results(card.CardId, 10));
    }

    [Fact]
    public async Task Logs_never_contain_card_values_or_serials()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab("FAKEPCB77777");
        var card = FakeCard.Make(9);
        await s.Send(cab.RegisterPcb());
        var (session, pilot) = await cab.Login(s, card);
        await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_000));
        await Task.Delay(100);
        var logs = s.AllLogs();
        Assert.Contains("card registered", logs);
        Assert.Contains("game MthdRegisterPcb", logs);
        Assert.DoesNotContain(card.AccessCode, logs);
        Assert.DoesNotContain(card.ChipId, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(cab.Serial, logs);
        Assert.DoesNotContain(session, logs);
        Assert.DoesNotContain("127.0.0.1", logs);
    }
}

public class BadgeSaveTests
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

    [Fact]
    public async Task Earned_route_badge_reloads_after_restart_without_changing_other_progression()
    {
        var s = await TestServer.Start();
        var cab = new FakeCab();
        var identity = FakeCard.Make(9201);
        var (session, pilot) = await cab.Login(s, identity);
        var vsc = cab.R(MethodType.MthdSaveVscResult);
        vsc.SaveVscResult = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        vsc.SaveVscResult.Result.ObtainedBadgePoint = 17;
        Assert.Equal(Error.Success, (await s.Send(vsc)).Error);
        var before = s.Ctx.Cards.FindByPilot(pilot)!;
        var expectedUser = before.User.Clone();
        expectedUser.BadgeId = 8;
        var historyBefore = new Core.Play.CombatStats(s.Ctx.Db).ForCard(before.CardId).HistoryTotal;

        Assert.Equal(Error.Success, (await s.Send(Research(cab, session, pilot, 8))).Error);
        var saved = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(expectedUser, saved.User);
        Assert.Equal(before.Profile, saved.Profile);
        Assert.Equal(before.LoadCard, saved.LoadCard);
        Assert.Equal(before.LastPlayedAt, saved.LastPlayedAt);
        Assert.Equal(historyBefore, new Core.Play.CombatStats(s.Ctx.Db).ForCard(saved.CardId).HistoryTotal);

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
        var identity = FakeCard.Make(9202);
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
        Assert.Equal(3, s.Ctx.Cards.ResultCount(card.CardId));
        Assert.Single(new Core.Play.CombatStats(s.Ctx.Db).ForCard(card.CardId).History);

        var dir = await s.StopKeepData();
        await using var reopened = await TestServer.Start(dir: dir);
        var (newSession, _) = await cab.Login(reopened, identity);
        research.SaveUserPlayResearchData.SessionId = newSession;
        online.SaveVsmOnResult.SessionId = newSession;
        Assert.Equal(Error.Success, (await reopened.Send(research)).Error);
        Assert.Equal(Error.Success, (await reopened.Send(online)).Error);
        card = reopened.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((2u, 7), (card.User.BadgeId, card.User.BadgeExp));
        Assert.Equal(3, reopened.Ctx.Cards.ResultCount(card.CardId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_absent_badge_does_not_reset_but_an_explicit_zero_does(bool research)
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(9203));
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        s.Ctx.Cards.Update(card.CardId, c => { c.User.BadgeId = 9; c.User.BadgeExp = 40; return true; });
        var request = research ? Research(cab, session, pilot, 0)
            : cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_000);
        if (research) request.SaveUserPlayResearchData.ClearBadgeId();
        else request.SaveVsmOnResult.Result.ClearBadgeId();
        Assert.Equal(research ? Error.ErrRequest : Error.Success, (await s.Send(request)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((9u, 40), (card.User.BadgeId, card.User.BadgeExp));
        var before = card.Profile.Clone();
        if (research) request.SaveUserPlayResearchData.BadgeId = 0;
        else
        {
            request.SaveVsmOnResult.Result.BadgeId = 0;
            request.SaveVsmOnResult.Result.PlayedAt++;
        }
        Assert.Equal(Error.Success, (await s.Send(request)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((0u, 40), (card.User.BadgeId, card.User.BadgeExp));
        if (research) Assert.Equal(before, card.Profile);
    }

    [Theory]
    [InlineData("unknown-session", Error.ErrTokenExpire)]
    [InlineData("expired-session", Error.ErrTokenExpire)]
    [InlineData("wrong-pilot", Error.ErrRequest)]
    [InlineData("missing-pilot", Error.ErrRequest)]
    [InlineData("missing-body", Error.ErrRequest)]
    public async Task Invalid_badge_reports_cannot_change_either_card(string invalid, Error error)
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(9204));
        var (_, otherPilot) = await new FakeCab("FAKEPCB00002").Login(s, FakeCard.Make(9205));
        var before = s.Ctx.Cards.FindByPilot(pilot)!;
        var otherBefore = s.Ctx.Cards.FindByPilot(otherPilot)!;
        var report = Research(cab, session, pilot, 12);
        switch (invalid)
        {
            case "unknown-session": report.SaveUserPlayResearchData.SessionId = "unknown"; break;
            case "expired-session": s.Ctx.Cards.EndSessions(before.CardId); break;
            case "wrong-pilot": report.SaveUserPlayResearchData.PilotId = otherPilot; break;
            case "missing-pilot": report.SaveUserPlayResearchData.ClearPilotId(); break;
            case "missing-body": report.SaveUserPlayResearchData = null; break;
        }
        Assert.Equal(error, (await s.Send(report)).Error);
        Assert.Equal(before.User, s.Ctx.Cards.FindByPilot(pilot)!.User);
        Assert.Equal(otherBefore.User, s.Ctx.Cards.FindByPilot(otherPilot)!.User);
        Assert.Equal(0, s.Ctx.Cards.ResultCount(before.CardId));
        Assert.Equal(0, s.Ctx.Cards.ResultCount(otherBefore.CardId));
    }
}

public class CoverageTests
{
    [Fact]
    public async Task Every_listed_request_gets_a_complete_reply_and_stubs_answer_success()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var desc = Request.Descriptor;
        foreach (var (method, coverage) in Core.Game.GameService.Table)
        {
            var r = cab.R(method);
            // Request bodies sit at field 1000 + method number in the game's schema.
            var field = desc.FindFieldByNumber(1000 + (int)method);
            Assert.NotNull(field);
            var body = field!.MessageType.Parser.ParseFrom(Google.Protobuf.ByteString.Empty);
            Protocol.ProtoRequired.Fill(body);
            field.Accessor.SetValue(r, body);
            var resp = await s.Send(r); // asserts every required reply field is present
            if (coverage == Core.Game.Coverage.Stub) Assert.Equal(Error.Success, resp.Error);
        }
        // Not in the table: answered with a defined error, never a hang or a 500.
        var unknown = await s.Send(cab.R(MethodType.MthdLoadAccessCode));
        Assert.Equal(Error.ErrRequest, unknown.Error);
    }
}

public class CaptureTests
{
    [Fact]
    public async Task Capture_proxy_forwards_and_writes_redacted_pairs()
    {
        await using var upstream = await TestServer.Start();
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start(); int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        var outDir = Path.Combine(upstream.Dir, "captures");
        using var cts = new CancellationTokenSource();
        var run = Cli.CaptureProxy.Run($"http://127.0.0.1:{port}", upstream.Ctx.GameAddress, outDir, cts.Token);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        var cab = new FakeCab();
        var card = FakeCard.Make(81);
        HttpResponseMessage? resp = null;
        for (int i = 0; i < 50 && resp is null; i++)
        {
            try
            {
                var c = new ByteArrayContent(cab.PreLoad(card).ToByteArray());
                c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-protobuf");
                resp = await http.PostAsync("", c);
            }
            catch (HttpRequestException) { await Task.Delay(100); }
        }
        Assert.NotNull(resp);
        var reply = Response.Parser.ParseFrom(await resp!.Content.ReadAsByteArrayAsync());
        Assert.True(reply.PreLoadCard.IsNewCard);
        cts.Cancel();
        await run;
        var text = string.Join("\n", Directory.GetFiles(outDir).Select(File.ReadAllText));
        Assert.Contains("MthdPreLoadCard".Replace("Mthd", ""), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(card.AccessCode, text);
        Assert.DoesNotContain(card.ChipId, text);
        Assert.DoesNotContain(cab.Serial, text);
        Assert.DoesNotContain(reply.PreLoadCard.SessionId, text);
    }
}
