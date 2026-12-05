using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: with EXVS2_SCREENSHOT_HARNESS=&lt;folder&gt; it starts a Client with fake data, writes
/// &lt;folder&gt;/url.txt and waits for &lt;folder&gt;/done (up to 3 minutes). Does nothing in normal test runs.
/// </summary>
public sealed class ParityScreenshotHarness
{
    [Fact]
    public async Task Serve_FakeData_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_SCREENSHOT_HARNESS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        var mm = new StubMatchmaker("{\"players\":[{\"name\":\"Amuro\",\"state\":\"searching\",\"mode\":\"mix-match\",\"connection\":\"wired\",\"quality\":\"stable\",\"bars\":5},{\"name\":\"Char\",\"state\":\"in_match\",\"mode\":\"class-match\",\"connection\":\"wifi\",\"quality\":\"unstable\",\"bars\":3},{\"name\":\"Lalah\",\"state\":\"idle\",\"connection\":\"unknown\",\"quality\":\"unknown\",\"bars\":1},{\"name\":\"Sayla\",\"state\":\"searching\",\"connection\":\"wired\",\"quality\":\"stable\",\"bars\":4},{\"state\":\"searching\",\"connection\":\"unknown\",\"quality\":\"unknown\"}]}");
        var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, Core.Config.ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"] ??= new JsonObject();
            cfg["matchmaking"]!["matchUrl"] = "http://127.0.0.1:9/match";
            cfg["matchmaking"]!["label"] = "Example MM";
            File.WriteAllText(path, cfg.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), "fake-tag-secret-for-screenshots");
        });
        await using var _ = c;
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        c.Rt.Parity.ConnectionProbe = (_, _) => "wired";
        // [2026-11-20] a matchmaker with the connection filter on, whose probes verified this PC as wired (fake numbers)
        c.Rt.Parity.AnswerProbes = false;
        mm.PresenceReply = "{\"ok\":true,\"connFilter\":{\"enabled\":true,\"widenAfterSeconds\":0,\"widenSteps\":[60,120],\"allowNeverWiden\":true,\"bars\":true},\"probe\":{\"port\":28091,\"session\":\"00112233445566778899aabbccddeeff\",\"intervalMs\":200}," +
            "\"connection\":{\"reported\":\"wired\",\"effective\":\"wired\",\"pref\":\"wired-or-unknown\",\"probe\":\"stable\",\"jitterMs\":0.9,\"spikeMs\":2.4,\"lossPercent\":0,\"samples\":150,\"rttMs\":34.2,\"bars\":5,\"minBars\":4,\"noWiden\":false}," +
            "\"search\":{\"waitedSeconds\":72,\"level\":1,\"steps\":2,\"nextStepSeconds\":120}}";
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Cab PC";
        var root = Path.Combine(c.Dir, "Games");
        var running = new HashSet<string>();
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => running.ToList()!), _ => 1, (_, _) => Task.CompletedTask);
        foreach (var n in new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2", "EXVS2IB_V29_P3", "EXVS2IB_V29_P4" })
        {
            var f = ParityFixtures.GameFolder(root, n);
            await c.Post("api/op/games/add", new { path = f, name = n });
        }
        running.Add(Path.Combine(root, "EXVS2IB_V29", "vsac29_Release.exe"));
        var card = FakeCard.Make(7);
        File.WriteAllText(Path.Combine(root, "EXVS2IB_V29_P2", "card.ini"), $"[card]\r\naccessCode={card.AccessCode}\r\nchipId={card.ChipId}\r\n");
        // Two cards in, with fake pilot names.
        foreach (var (fc, name) in new[] { (card, "KAMILLE"), (FakeCard.Make(8), "JUDAU") })
        {
            await CardInHelper(c, fc);
            var id = c.Rt.Server!.Context.Cards.FindByUid(Core.Security.CardKeys.Derive(fc.AccessCode, fc.ChipId).Uid)!.CardId;
            c.Rt.Server.Context.Cards.Update(id, r => { r.User.PlayerName = name; r.SyncColumns(); return true; });
        }
        // Synthetic replays (fake names, no game data).
        var store = Path.Combine(root, "EXVS2IB_V29", "29", "replay_store");
        Directory.CreateDirectory(store);
        var list = new Dictionary<string, object> { [".list.m_FileList.size"] = ParityFixtures.V(2, 2) };
        var games = new[] { ("20261116_231800", 1794871080u, new[] { "KAMILLE", "JUDAU", "FA", "CPU" }, 1), ("20261116_225500", 1794869700u, new[] { "KAMILLE", "AMURO" }, 0) };
        for (var i = 0; i < games.Length; i++)
        {
            var (stamp, t, names, win) = games[i];
            var p = $".list.m_FileList.[{i}].";
            foreach (var kv in ParityFixtures.Battle(p, names, win)) list[kv.Key] = kv.Value;
            list[p + "m_FileName"] = ParityFixtures.V(7, Convert.ToBase64String(Encoding.ASCII.GetBytes($"./29/replay_store/{stamp}_00000000.bin")));
            list[p + "m_SaveTimePosixUTC"] = ParityFixtures.V(4, new[] { t, 0u });
            File.WriteAllBytes(Path.Combine(store, $"{stamp}_00000000.bin"), ParityFixtures.Svd1(ParityFixtures.Battle(".data.", names, win)));
        }
        File.WriteAllBytes(Path.Combine(store, "replay_list.json"), ParityFixtures.Svd1(list));
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 9000 && !File.Exists(done); i++) await Task.Delay(100);
    }

    private static async Task CardInHelper(TestClient c, FakeCard card)
    {
        using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        var cab = new FakeCab();
        async Task<Protocol.Game.Response> Send(Protocol.Game.Request req)
        {
            using var content = new ByteArrayContent(Google.Protobuf.MessageExtensions.ToByteArray(req));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-protobuf");
            using var resp = await game.PostAsync("", content);
            return Protocol.Game.Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
        }
        var pre = await Send(cab.PreLoad(card));
        var s = pre.PreLoadCard.SessionId; var pilot = pre.PreLoadCard.AmId;
        if (pre.PreLoadCard.IsNewCard) pilot = (await Send(cab.Register(card, s))).RegisterCard.PilotId;
        await Send(cab.Load(s, pilot));
    }
}
