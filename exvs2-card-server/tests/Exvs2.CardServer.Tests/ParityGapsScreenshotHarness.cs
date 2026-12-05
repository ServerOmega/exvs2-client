using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>Docs screenshots only: EXVS2_PARITY_GAPS_SHOTS=&lt;folder&gt; starts a Client with throwaway sample data.</summary>
public sealed class ParityGapsScreenshotHarness
{
    [Fact]
    public async Task Serve_FakeData_ForParityGapScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_PARITY_GAPS_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);

        ClientLeaderboards.MatchmakerHandler = new ShotBoards();
        var cardA = FakeCard.Make(701);
        var cardB = FakeCard.Make(702);
        var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"] ??= new JsonObject();
            cfg["matchmaking"]!["matchUrl"] = "http://127.0.0.1:9/match";
            cfg["matchmaking"]!["label"] = "Example MM";
            File.WriteAllText(path, cfg.ToJsonString());
            Directory.CreateDirectory(Path.Combine(dir, "data"));
            File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), "fake-tag-secret-for-screenshots");
        });
        await using var _ = c;
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Cab PC";

        await SeedCard(c, cardA, "TESTPILOT", level: 8, exp: 420, solo: 1612.5f, team: 1588f, wins: true);
        await SeedCard(c, cardB, "SAMPLE", level: 6, exp: 100, solo: 1540f, team: 1520f, wins: false);

        var rec = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(cardA.AccessCode, cardA.ChipId).Uid)!;
        new CardPlayData(c.Rt.Server.Context.Db).SetPartner(rec.CardId, new CardPlayData.Partner
        {
            Name = "PARTNER", SuitId = 2202, BurstType = 1, CpuLevel = 5, Armor = 20, Skill1 = 3, Skill2 = 4,
        });
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        File.WriteAllText(Path.Combine(outDir, "access.txt"), cardA.AccessCode);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 1800 && !File.Exists(done); i++) await Task.Delay(100);
        ClientLeaderboards.MatchmakerHandler = null;
    }

    private static async Task SeedCard(TestClient c, FakeCard card, string name, uint level, uint exp, float solo, float team, bool wins)
    {
        using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        var cab = new FakeCab();
        async Task<Response> Send(Request req)
        {
            using var content = new ByteArrayContent(MessageExtensions.ToByteArray(req));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            using var resp = await game.PostAsync("", content);
            return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
        }
        var pre = await Send(cab.PreLoad(card));
        var session = pre.PreLoadCard.SessionId;
        var pilot = (await Send(cab.Register(card, session))).RegisterCard.PilotId;
        var on = cab.OnlineResult(session, pilot, wins, OnlineMatchingMode.OmmClass, 1_800_000_000, afterRate: solo);
        on.SaveVsmOnResult.Result.GivenDamage = wins ? 15000u : 8000u;
        on.SaveVsmOnResult.Result.TakenDamage = wins ? 3000u : 11000u;
        on.SaveVsmOnResult.Result.DownedNum = wins ? 2u : 0u;
        on.SaveVsmOnResult.Result.NoDamageFlag = wins;
        on.SaveVsmOnResult.Result.BurstGivenDamage = 4200;
        on.SaveVsmOnResult.Result.TenConsecutiveWinFlag = wins;
        on.SaveVsmOnResult.Result.MstMobileSuitId = 1101;
        on.SaveVsmOnResult.Result.ResultScore = wins ? 55u : 20u;
        on.SaveVsmOnResult.Result.StageId = 7;
        on.SaveVsmOnResult.Result.BurstType = 1;
        on.SaveVsmOnResult.Result.PlayerLevelId = level;
        on.SaveVsmOnResult.Result.LevelExp = exp;
        on.SaveVsmOnResult.Result.ClassMatchResult.ClassIdSolo = 4;
        on.SaveVsmOnResult.Result.ClassMatchResult.ClassIdTeam = 4;
        on.SaveVsmOnResult.Result.ClassMatchResult.AfterRate = solo;
        on.SaveVsmOnResult.Result.Foes.Add(ProtoRequired.Fill(new AdversaryManGroup { PilotId = 9, MstMobileSuitId = 2202, BurstType = 0, DownNum = 1 }));
        await Send(on);

        var vsc = cab.R(MethodType.MthdSaveVscResult);
        var save = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        save.Result.WinFlag = true;
        save.Result.SceneId = 3;
        save.Result.SceneScore = 8800;
        save.Result.MstMobileSuitId = 1101;
        save.Result.PlayerLevelId = level;
        save.Result.Partner = ProtoRequired.Fill(new Request.Types.SaveVscResult.Types.PlayResultGroup.Types.AdversaryCpuGroupPartner { MstMobileSuitId = 2202 });
        vsc.SaveVscResult = save;
        await Send(vsc);

        var id = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(card.AccessCode, card.ChipId).Uid)!.CardId;
        c.Rt.Server.Context.Cards.Update(id, r =>
        {
            r.User.PlayerName = name;
            r.User.OpenPlayerLevel = true;
            r.Profile.PlayerLevelId = level;
            r.Profile.PlayerExp = exp;
            r.Profile.ClassIdSolo = 4;
            r.Profile.ClassIdTeam = 4;
            r.Profile.RateSolo = solo;
            r.Profile.RateTeam = team;
            r.SyncColumns();
            return true;
        });
    }
}

file sealed class ShotBoards : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        var board = path.Contains("class-team", StringComparison.OrdinalIgnoreCase) ? "class-team"
            : path.Contains("mix", StringComparison.OrdinalIgnoreCase) ? "mix" : "class-solo";
        var name = board == "mix" ? "MIXPILOT" : board == "class-team" ? "TEAMPILOT" : "TESTPILOT";
        var page = $"{{\"board\":\"{board}\",\"region\":\"example\",\"minMatches\":5,\"ranked\":2,\"rows\":[{{\"rank\":1,\"name\":\"{name}\",\"hidden\":false,\"classId\":4,\"grade\":2,\"rate\":1612.5,\"wins\":12,\"losses\":3,\"matches\":15,\"winRate\":80,\"topSuitId\":1101}}]}}";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "application/json") });
    }
}
