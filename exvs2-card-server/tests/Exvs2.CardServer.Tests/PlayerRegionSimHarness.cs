using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-20 player region] Manual local sim only (skipped in normal runs): EXVS2_REGION_MM = a local matchmaker's match
/// URL, EXVS2_REGION_SECRET_FILE = its /tag secret, EXVS2_REGION_HARNESS = output folder. Starts a Client against the real
/// matchmaker with two SIM cards in (one picks JP, one picks None), checks what the matchmaker's /players shows, writes
/// url.txt + login.json (fake card codes) and serves until &lt;folder&gt;/done for screenshots.
/// </summary>
public sealed class PlayerRegionSimHarness
{
    [Fact]
    public async Task Serve_player_region_against_a_real_matchmaker()
    {
        var mm = Environment.GetEnvironmentVariable("EXVS2_REGION_MM");
        var outDir = Environment.GetEnvironmentVariable("EXVS2_REGION_HARNESS");
        if (string.IsNullOrEmpty(mm) || string.IsNullOrEmpty(outDir)) return;
        var secret = File.ReadAllText(Environment.GetEnvironmentVariable("EXVS2_REGION_SECRET_FILE")!).Trim();
        Directory.CreateDirectory(outDir);
        var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, Core.Config.ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"] ??= new JsonObject();
            cfg["matchmaking"]!["matchUrl"] = mm;
            cfg["matchmaking"]!["label"] = "SIM local NA";
            File.WriteAllText(path, cfg.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), secret);
        });
        await using var _ = c;
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Cab PC";
        c.Rt.Parity.ConnectionProbe = (_, _) => "wired";
        var jp = FakeCard.Make(91); var none = FakeCard.Make(92); var unset = FakeCard.Make(93);
        foreach (var (fc, name) in new[] { (jp, "SIM-KAMILLE"), (none, "SIM-JUDAU"), (unset, "SIM-FA") })
        {
            await ParityWebTests.CardIn(c, fc);
            var id = c.Rt.Server!.Context.Cards.FindByUid(Core.Security.CardKeys.Derive(fc.AccessCode, fc.ChipId).Uid)!.CardId;
            c.Rt.Server.Context.Cards.Update(id, r => { r.User.PlayerName = name; r.SyncColumns(); return true; });
        }
        // each owner picks (their own session)
        foreach (var (fc, pick) in new[] { (jp, "JP"), (none, "none") })
        {
            using var owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = c.Http.BaseAddress };
            owner.DefaultRequestHeaders.Add("X-Requested-With", "exvs2");
            Assert.True((await owner.PostAsJsonAsync("api/card/login", new { accessCode = fc.AccessCode, chipId = fc.ChipId })).IsSuccessStatusCode);
            Assert.True((await owner.PostAsJsonAsync("api/card/region", new { region = pick })).IsSuccessStatusCode);
        }
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        await Task.Delay(6000);   // matchmaker /players cache
        var remote = await c.Rt.Parity.Remote.FetchAsync(mm, CancellationToken.None);
        foreach (var r in remote.Players) Console.WriteLine($"SIM mm-row {r.Name} region='{r.Region}'");
        var here = await c.Get("api/players");
        foreach (var r in here["here"]!.AsArray()) Console.WriteLine($"SIM here-row {r!["name"]} region='{r["region"]}'");
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        File.WriteAllText(Path.Combine(outDir, "login.json"), new JsonObject { ["accessCode"] = jp.AccessCode, ["chipId"] = jp.ChipId }.ToJsonString());
        for (var i = 0; i < 1800 && !File.Exists(Path.Combine(outDir, "done")); i++) await Task.Delay(500);
    }
}
