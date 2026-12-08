using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

public class OfflineResultApplyTests
{
    [Fact]
    public async Task Vsc_raises_level_navi_suit_and_badge_but_not_gp_or_online_wins()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(81));
        var before = s.Ctx.Cards.FindByPilot(pilot)!;
        var gp = before.User.Gp;
        var r = cab.R(MethodType.MthdSaveVscResult);
        var save = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        save.Result.PlayerLevelId = 8;
        save.Result.LevelExp = 250;
        save.Result.MstMobileSuitId = 1101;
        save.Result.GuestNavId = 3;
        save.Result.GuestNavFamiliarity = 40;
        save.Result.ObtainedBadgePoint = 7;
        save.Result.SceneId = 2;
        save.Result.SceneScore = 12345;
        save.Result.WinFlag = true;
        save.Result.Partner = ProtoRequired.Fill(new Request.Types.SaveVscResult.Types.PlayResultGroup.Types.AdversaryCpuGroupPartner { MstMobileSuitId = 2202 });
        r.SaveVscResult = save;
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(8u, card.Profile.PlayerLevelId);
        Assert.Equal(250u, card.Profile.PlayerExp);
        Assert.Equal(0u, card.Profile.TotalWin);
        Assert.Equal(gp, card.User.Gp);
        Assert.Equal(CardDefaults.StartingGp, card.User.Gp);
        Assert.Equal(7, card.User.BadgeExp);
        Assert.Equal(1u, card.LoadCard.PilotDataGroup.MsSkills.Single(x => x.MstMobileSuitId == 1101).MsUsedNum);
        Assert.Equal(40u, card.User.GuestNavs.Single(n => n.GuestNavId == 3).GuestNavFamiliarity);

        // A worse follow-up must not lower stats or double the first suit use.
        save.Result.PlayerLevelId = 3;
        save.Result.LevelExp = 1;
        save.Result.GuestNavFamiliarity = 5;
        save.Result.PlayedAt = save.Result.PlayedAt + 60;
        r.SaveVscResult = save;
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(8u, card.Profile.PlayerLevelId);
        Assert.Equal(250u, card.Profile.PlayerExp);
        // [2026-12-07 navigators] familiarity is what this play earned: it adds up, like the previous card server
        Assert.Equal(45u, card.User.GuestNavs.Single(n => n.GuestNavId == 3).GuestNavFamiliarity);
        Assert.Equal(2u, card.LoadCard.PilotDataGroup.MsSkills.Single(x => x.MstMobileSuitId == 1101).MsUsedNum);
        Assert.Equal(2, s.Ctx.Cards.Results(card.CardId, 10).Count);

        var triad = new CardPlayData(s.Ctx.Db).Get(card.CardId);
        Assert.Equal(2202u, triad.Partner.SuitId);
        var course = Assert.Single(triad.Courses);
        Assert.Equal(2u, course.CourseId);
        Assert.Equal(12345u, course.HighScore);
    }

    [Fact]
    public async Task Duplicate_vsc_payload_is_not_applied_twice()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(82));
        var r = cab.R(MethodType.MthdSaveVscResult);
        var save = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        save.Result.MstMobileSuitId = 1011;
        save.Result.PlayerLevelId = 4;
        r.SaveVscResult = save;
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Single(s.Ctx.Cards.Results(card.CardId, 10));
        Assert.Equal(1u, card.LoadCard.PilotDataGroup.MsSkills.Single(x => x.MstMobileSuitId == 1011).MsUsedNum);
    }

    [Fact]
    public async Task Previously_ledgered_cpu_results_are_replayed_once()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(83));
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        var save = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        save.Result.PlayerLevelId = 6;
        save.Result.LevelExp = 90;
        save.Result.MstMobileSuitId = 1300;
        var payload = GameService.Canonical(save);
        var outcome = s.Ctx.Cards.RecordResult(card.CardId, card.Uid, "vsc", payload, DateTimeOffset.UtcNow, null, true, "local", apply: null);
        Assert.Equal(ResultOutcome.StoredOnly, outcome);
        Assert.True(s.Ctx.Cards.FindByPilot(pilot)!.Profile.PlayerLevelId < 6 || s.Ctx.Cards.FindByPilot(pilot)!.Profile.PlayerLevelId != 6 || s.Ctx.Cards.FindByPilot(pilot)!.Profile.PlayerExp != 90);
        var pending = s.Ctx.Cards.FindByPilot(pilot)!;
        var beforeLevel = pending.Profile.PlayerLevelId;
        Assert.False(s.Ctx.Cards.Results(pending.CardId, 10).Single().Applied);
        Assert.Equal(1, s.Ctx.Game.ApplyPendingResults());
        var after = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(6u, after.Profile.PlayerLevelId);
        Assert.Equal(90u, after.Profile.PlayerExp);
        Assert.True(s.Ctx.Cards.Results(after.CardId, 10).Single().Applied);
        Assert.Equal(0, s.Ctx.Game.ApplyPendingResults());
        Assert.Equal(1u, after.LoadCard.PilotDataGroup.MsSkills.Single(x => x.MstMobileSuitId == 1300).MsUsedNum);
        Assert.True(after.Profile.PlayerLevelId >= beforeLevel);
    }

    [Fact]
    public async Task Practice_and_stage_high_scores_only_rise_and_training_stores_last_settings()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(84));

        var pr = cab.R(MethodType.MthdSavePracticeResult);
        var practice = ProtoRequired.Fill(new Request.Types.SavePracticeResult { SessionId = session, PilotId = pilot });
        practice.Result.SceneSeq = 1;
        practice.Result.SceneScore = 4000;
        practice.Result.CourseScore = 8000;
        practice.Result.PlayerLevelId = 5;
        practice.Result.MstMobileSuitId = 1400;
        pr.SavePracticeResult = practice;
        Assert.Equal(Error.Success, (await s.Send(pr)).Error);
        practice.Result.SceneScore = 3000;
        practice.Result.CourseScore = 5000;
        practice.Result.PlayedAt += 10;
        pr.SavePracticeResult = practice;
        Assert.Equal(Error.Success, (await s.Send(pr)).Error);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(4000u, card.LoadCard.PilotDataGroup.PracticeInfo.HighscoreScene1);
        Assert.Equal(8000u, card.LoadCard.PilotDataGroup.PracticeInfo.CourseScore);

        var st = cab.R(MethodType.MthdSaveStageResult);
        var stage = ProtoRequired.Fill(new Request.Types.SaveStageResult { SessionId = session, PilotId = pilot });
        stage.Result.Difficulty = 1;
        stage.Result.StageNum = 1;
        stage.Result.StageClearFlag = true;
        stage.Result.StageClearTime = 180;
        stage.Result.StageClearScore = 9000;
        stage.Result.MstMobileSuitId = 1400;
        st.SaveStageResult = stage;
        Assert.Equal(Error.Success, (await s.Send(st)).Error);
        stage.Result.StageClearTime = 90;
        stage.Result.StageClearScore = 8000;
        stage.Result.PlayedAt += 10;
        st.SaveStageResult = stage;
        Assert.Equal(Error.Success, (await s.Send(st)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        var info = Assert.Single(card.LoadCard.PilotDataGroup.HighScoreInfo, x => x.Difficulty == 1);
        Assert.Equal(90u, info.ClearTime1);
        Assert.Equal(9000u, info.ClearScore1);

        var tr = cab.R(MethodType.MthdSaveVstResult);
        var vst = ProtoRequired.Fill(new Request.Types.SaveVstResult { SessionId = session, PilotId = pilot, LastMobileSuitId = 1500, LastBurstType = 2, CpuLevel = 4 });
        tr.SaveVstResult = vst;
        Assert.Equal(Error.Success, (await s.Send(tr)).Error);
        card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(1500u, card.LoadCard.PilotDataGroup.Training.MstMobileSuitId);
        Assert.Equal(2u, card.LoadCard.PilotDataGroup.Training.BurstType);
        Assert.Equal(4u, card.LoadCard.PilotDataGroup.Training.CpuLevel);
        Assert.Equal(0u, card.Profile.TotalWin);
    }

    [Fact]
    public async Task Tournament_result_does_not_increment_online_win_counters()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(85));
        var r = cab.R(MethodType.MthdSaveVsmToResult);
        var save = ProtoRequired.Fill(new Request.Types.SaveVsmToResult { SessionId = session, PilotId = pilot });
        save.Result.WinFlag = true;
        save.Result.PlayerLevelId = 4;
        save.Result.MstMobileSuitId = 1600;
        r.SaveVsmToResult = save;
        Assert.Equal(Error.Success, (await s.Send(r)).Error);
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(0u, card.Profile.TotalWin);
        Assert.True(s.Ctx.Cards.Results(card.CardId, 5).Single().Applied);
        Assert.Equal(Coverage.Implemented, GameService.Table[MethodType.MthdSaveVscResult]);
        Assert.Equal(Coverage.Implemented, GameService.Table[MethodType.MthdSaveStageResult]);
    }
}

public class TriadPlayTests
{
    [Fact]
    public async Task Owner_edits_partner_and_reads_course_scores_operator_cannot()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = FakeCard.Make(91);
        using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        var cab = new FakeCab();
        async Task<Response> Send(Request req)
        {
            using var content = new ByteArrayContent(MessageExtensions.ToByteArray(req));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            var resp = await game.PostAsync("", content);
            resp.EnsureSuccessStatusCode();
            return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
        }
        var pre = await Send(cab.PreLoad(a));
        var reg = await Send(cab.Register(a, pre.PreLoadCard.SessionId));
        var session = pre.PreLoadCard.SessionId;
        var pilot = reg.RegisterCard.PilotId;
        var vsc = cab.R(MethodType.MthdSaveVscResult);
        var save = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        save.Result.SceneId = 4;
        save.Result.SceneScore = 777;
        vsc.SaveVscResult = save;
        Assert.Equal(Error.Success, (await Send(vsc)).Error);

        var denied = await c.Http.GetAsync("api/card/triad");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        var triad = await c.Get("api/card/triad");
        Assert.Equal(4, triad["courses"]![0]!["courseId"]!.GetValue<int>());
        Assert.Equal(777, triad["courses"]![0]!["highScore"]!.GetValue<int>());

        var saved = await c.Post("api/card/triad/partner", new { name = "SETSUNA", suitId = 2101, burstType = 1, cpuLevel = 5, armor = 20, skill1 = 3, skill2 = 4 });
        Assert.Equal("SETSUNA", saved["partner"]!["name"]!.GetValue<string>());
        Assert.Equal(2101, saved["partner"]!["suitId"]!.GetValue<int>());
        var again = await c.Get("api/card/triad");
        Assert.Equal("SETSUNA", again["partner"]!["name"]!.GetValue<string>());
        Assert.Equal(777, again["courses"]![0]!["highScore"]!.GetValue<int>());

        var bad = await c.PostRaw("api/card/triad/partner", new { name = "bad\nname", suitId = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}

public class CombatHistoryTests
{
    [Fact]
    public async Task Live_online_result_fills_totals_and_history_and_legacy_is_not_double_counted()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = FakeCard.Make(92);
        using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        var cab = new FakeCab();
        async Task<Response> Send(Request req)
        {
            using var content = new ByteArrayContent(MessageExtensions.ToByteArray(req));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            var resp = await game.PostAsync("", content);
            resp.EnsureSuccessStatusCode();
            return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
        }
        var pre = await Send(cab.PreLoad(a));
        var reg = await Send(cab.Register(a, pre.PreLoadCard.SessionId));
        var on = cab.OnlineResult(pre.PreLoadCard.SessionId, reg.RegisterCard.PilotId, true, OnlineMatchingMode.OmmFree, 1_800_000_000);
        on.SaveVsmOnResult.Result.GivenDamage = 12000;
        on.SaveVsmOnResult.Result.TakenDamage = 4000;
        on.SaveVsmOnResult.Result.DownedNum = 2;
        on.SaveVsmOnResult.Result.NoDamageFlag = true;
        on.SaveVsmOnResult.Result.BurstGivenDamage = 3500;
        on.SaveVsmOnResult.Result.TenConsecutiveWinFlag = true;
        on.SaveVsmOnResult.Result.MstMobileSuitId = 1101;
        on.SaveVsmOnResult.Result.ResultScore = 42;
        on.SaveVsmOnResult.Result.StageId = 7;
        on.SaveVsmOnResult.Result.BurstType = 1;
        on.SaveVsmOnResult.Result.Foes.Add(new AdversaryManGroup { PilotId = 9, MstMobileSuitId = 2202, BurstType = 0, DownNum = 1 });
        Assert.Equal(Error.Success, (await Send(on)).Error);

        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        var legacy = Encoding.UTF8.GetBytes("""{"BattleMode":"class-solo","Score":10,"MstMobileSuitId":1101,"GivenDamage":999,"TakenDamage":999,"self":[{"PlayerName":"OLD","MstMobileSuitId":1101}]}""");
        c.Rt.Server.Context.Cards.RecordResult(card.CardId, card.Uid, "legacy-battle", legacy, DateTimeOffset.UnixEpoch.AddDays(1), null, true, "import", apply: null);

        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        var report = await c.Get("api/card/combat");
        Assert.Equal(12000, report["totals"]!["givenDamage"]!.GetValue<int>());
        Assert.Equal(4000, report["totals"]!["takenDamage"]!.GetValue<int>());
        Assert.Equal(2, report["totals"]!["enemyDefeated"]!.GetValue<int>());
        Assert.Equal(1, report["totals"]!["noDamageBattles"]!.GetValue<int>());
        Assert.Equal(3500, report["totals"]!["exBurstDamage"]!.GetValue<int>());
        Assert.Equal(1, report["totals"]!["classTenWinStreaks"]!.GetValue<int>());
        var modes = report["modes"]!.AsArray();
        Assert.Contains(modes, m => m!["mode"]!.GetValue<string>() == "free" && m["wins"]!.GetValue<int>() == 1);
        var hist = report["history"]!.AsArray();
        Assert.True(hist.Count >= 2);
        Assert.Equal("vsm-on", hist[0]!["kind"]!.GetValue<string>());
        Assert.Equal(42, hist[0]!["score"]!.GetValue<int>());
        Assert.Equal(7, hist[0]!["stageId"]!.GetValue<int>());
        Assert.Single(hist[0]!["opponents"]!.AsArray());
        Assert.Equal("legacy-battle", hist[1]!["kind"]!.GetValue<string>());
        // Imported history is listed, but its damage is not added to live totals.
        Assert.Equal(12000, report["totals"]!["givenDamage"]!.GetValue<int>());
    }
}

public class LeaderboardPageTests
{
    [Fact]
    public void Page_and_sidebar_are_wired()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("leaderboard.html")!);
        Assert.Contains("href=\"/leaderboards\"", html);
        Assert.Contains("Community boards", html);
        Assert.Contains("/leaderboard.js", html);
        Assert.DoesNotContain("HEADING", html);
        Assert.DoesNotContain("CONTENT", html);
        Assert.Contains("oe-vstitle", html);
        Assert.Contains("lb-boards", html);
        Assert.Contains("cardplay.css", html);
        var play = Encoding.UTF8.GetString(ClientWeb.Asset("cardplay.js")!);
        Assert.DoesNotContain("HEADING", play);
        Assert.DoesNotContain("CONTENT", play);
        Assert.Contains("oe-decide", play);
        Assert.Contains("oe-vstitle", play);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("[\"/leaderboards\", \"Leaderboards\", false, ", js);
    }

    [Fact]
    public async Task Local_boards_are_returned_and_community_degrades_without_a_matchmaker()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var page = await c.Http.GetAsync("leaderboards");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var json = await c.Get("api/leaderboards");
        Assert.NotNull(json["local"]);
        foreach (var b in json["community"]!.AsArray())
        {
            Assert.False(b!["available"]!.GetValue<bool>());
            Assert.False(string.IsNullOrEmpty(b["reason"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task Community_boards_are_fetched_with_the_tag_secret_and_404_degrades()
    {
        var handler = new StubLeaderboard();
        try
        {
            ClientLeaderboards.MatchmakerHandler = handler;
            await using var c = await TestClient.Start(dir =>
            {
                var path = Path.Combine(dir, ConfigLoader.FileName);
                var cfg = JsonNode.Parse(File.ReadAllText(path))!;
                cfg["matchmaking"] ??= new JsonObject();
                cfg["matchmaking"]!["matchUrl"] = "http://127.0.0.1:9/match";
                File.WriteAllText(path, cfg.ToJsonString());
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), "test-tag-secret");
            });
            c.Rt.Settings.SetupComplete = true;
            var json = await c.Get("api/leaderboards");
            var comm = json["community"]!.AsArray();
            var solo = comm.Single(b => b!["board"]!.GetValue<string>() == "class-solo")!;
            Assert.True(solo["available"]!.GetValue<bool>());
            Assert.Equal("TESTPILOT", solo["rows"]![0]!["name"]!.GetValue<string>());
            var mix = comm.Single(b => b!["board"]!.GetValue<string>() == "mix")!;
            Assert.False(mix["available"]!.GetValue<bool>());
            Assert.Contains("no community leaderboard", mix["reason"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("test-tag-secret", handler.Secret);
        }
        finally { ClientLeaderboards.MatchmakerHandler = null; }
    }
}

public class MuchaActivationTests
{
    [Fact]
    public async Task Off_by_default_and_enabled_replies_are_placeholders_without_copied_secrets()
    {
        await using var off = await TestServer.Start();
        using var empty = new StringContent("{}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.NotFound, (await off.Game.PostAsync("mucha_activation/otk", empty)).StatusCode);

        var cfg = TestServer.BaseConfig();
        cfg.Listen.MuchaActivation = true;
        await using var on = await TestServer.Start(cfg);
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        var otk = await on.Game.PostAsync("mucha_activation/otk", body);
        Assert.Equal(HttpStatusCode.OK, otk.StatusCode);
        var json = JsonNode.Parse(await otk.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(200, json["Status"]!.GetValue<int>());
        Assert.True(json["Otk"]!.GetValue<int>() is >= 10_000_000 and <= 99_999_999);
        Assert.NotEqual(80652673, json["Otk"]!.GetValue<int>());
        Assert.True(Guid.TryParse(json["Uuid"]!.GetValue<string>(), out _));
        Assert.DoesNotContain("b6229b54-e11c-4d41-914a-674c17f6c839", json["Uuid"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrEmpty(json["ExpiredAt"]!.GetValue<string>()));
        using var sigBody = new StringContent("{}", Encoding.UTF8, "application/json");
        var sig = JsonNode.Parse(await (await on.Game.PostAsync("mucha_activation/signature", sigBody)).Content.ReadAsStringAsync())!;
        Assert.Equal(200, sig["Status"]!.GetValue<int>());
        Assert.Equal(1, sig["Signature"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.NotFound, (await on.Game.GetAsync("mucha_activation/otk")).StatusCode);
        Assert.True(MuchaActivation.IsPath("/mucha_activation/otk"));
    }
}

file sealed class StubLeaderboard : HttpMessageHandler
{
    public string? Secret { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.TryGetValues("X-Tag-Secret", out var v)) Secret = v.FirstOrDefault();
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.EndsWith("/leaderboard/mix", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        var board = path.EndsWith("/leaderboard/class-team", StringComparison.OrdinalIgnoreCase) ? "class-team" : "class-solo";
        var page = "{\"board\":\"" + board + "\",\"region\":\"test\",\"minMatches\":5,\"ranked\":1,\"rows\":[{\"rank\":1,\"name\":\"TESTPILOT\",\"hidden\":false,\"classId\":3,\"grade\":2,\"rate\":1600.5,\"wins\":10,\"losses\":2,\"matches\":12,\"winRate\":83.3,\"topSuitId\":1101}]}";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "application/json") });
    }
}
