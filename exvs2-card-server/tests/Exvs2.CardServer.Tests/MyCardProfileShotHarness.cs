using System.Net.Http.Headers;
using Exvs2.CardServer.Core.Security;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>Screenshots only: with EXVS2_MYCARD_SHOTS=&lt;folder&gt; it starts a Client with two throwaway sample cards, writes
/// &lt;folder&gt;/url.txt and waits for &lt;folder&gt;/done (up to 10 minutes). Does nothing in normal test runs.</summary>
public sealed class MyCardProfileShotHarness
{
    [Fact]
    public async Task Serve_FakeCards_ForMyCardProfileScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_MYCARD_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        var cardA = FakeCard.Make(711);
        var cardB = FakeCard.Make(712);
        var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"] ??= new JsonObject();
            cfg["matchmaking"]!["matchUrl"] = "http://127.0.0.1:9/match";
            File.WriteAllText(path, cfg.ToJsonString());
        });
        await using var _ = c;
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Cab PC";
        await Seed(c, cardA, "TESTPILOT", 8, 420, true);
        await Seed(c, cardB, "SAMPLE", 6, 100, false);
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        File.WriteAllText(Path.Combine(outDir, "access.txt"), cardA.AccessCode);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 6000 && !File.Exists(done); i++) await Task.Delay(100);
    }

    private static async Task Seed(TestClient c, FakeCard card, string name, uint level, uint exp, bool wins)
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
        for (var i = 0; i < 3; i++)
        {
            var on = cab.OnlineResult(session, pilot, wins || i < 2, OnlineMatchingMode.OmmClass, 1_800_000_000UL + (ulong)i * 600, afterRate: 1600f + i * 5);
            on.SaveVsmOnResult.Result.MstMobileSuitId = i == 1 ? 2202u : 1101u;
            await Send(on);
        }
        var id = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(card.AccessCode, card.ChipId).Uid)!.CardId;
        c.Rt.Server.Context.Cards.Update(id, r =>
        {
            r.User.PlayerName = name;
            r.User.OpenPlayerLevel = true;
            r.Profile.PlayerLevelId = level;
            r.Profile.PlayerExp = exp;
            r.Profile.ClassIdSolo = 4;
            r.Profile.ClassIdTeam = 4;
            r.SyncColumns();
            return true;
        });
    }
}
