using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots and a live check only: EXVS2_COMBINED_SHOTS=&lt;folder&gt; (with EXVS2_COMBINED_MASTER=http://host:port for a real
/// master that serves /api/v1/leaderboard/{board}, and optionally EXVS2_COMBINED_MM=http://host:port plus EXVS2_COMBINED_SECRET for a
/// matchmaker whose own board is the "This server" source) starts a Client that reads the real merged board, checks the page API
/// (merged, no ids, one row per pilot), writes url.txt and waits for &lt;folder&gt;/done. Plain HTTP handlers are used on purpose (loopback
/// test servers). No game data. Does nothing in normal test runs.
/// </summary>
[Collection("MasterHandler")]
public sealed class CombinedBoardShotHarness
{
    [Fact]
    public async Task Serve_TheRealMergedBoard_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_COMBINED_SHOTS");
        var master = Environment.GetEnvironmentVariable("EXVS2_COMBINED_MASTER");
        if (string.IsNullOrEmpty(outDir) || string.IsNullOrEmpty(master)) return;
        var mm = Environment.GetEnvironmentVariable("EXVS2_COMBINED_MM");
        var secret = Environment.GetEnvironmentVariable("EXVS2_COMBINED_SECRET") ?? "";
        Directory.CreateDirectory(outDir);
        ClientLeaderboards.MasterHandler = new HttpClientHandler { AllowAutoRedirect = false };
        ClientLeaderboards.MatchmakerHandler = new HttpClientHandler { AllowAutoRedirect = false };
        try
        {
            await using var c = await TestClient.Start(dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "master_list.json"), "{\"url\":\"" + master + "\"}");
                if (!string.IsNullOrEmpty(mm))
                {
                    var path = Path.Combine(dir, ConfigLoader.FileName);
                    var cfg = JsonNode.Parse(File.ReadAllText(path))!;
                    cfg["matchmaking"] ??= new JsonObject();
                    cfg["matchmaking"]!["matchUrl"] = mm + "/match";
                    cfg["matchmaking"]!["label"] = "Home server";
                    File.WriteAllText(path, cfg.ToJsonString());
                    File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), secret);
                }
            });
            c.Rt.Settings.SetupComplete = true;
            c.Rt.Settings.Name = "Cab PC";
            var json = await c.Get("api/leaderboards");
            var combined = json["combined"]!;
            Assert.True(combined["available"]!.GetValue<bool>(), combined["reason"]?.GetValue<string>() ?? "(no reason)");
            Assert.True(combined["merged"]!.GetValue<bool>());
            var solo = combined["boards"]!.AsArray().First(b => b!["board"]!.GetValue<string>() == "class-solo")!;
            var names = solo["rows"]!.AsArray().Select(r => r!["name"]?.GetValue<string>()).Where(n => n is not null).ToList();
            Assert.Equal(names.Count, names.Distinct().Count());                     // one row per pilot
            var raw = json.ToJsonString();
            Assert.DoesNotContain("p1-", raw); Assert.DoesNotContain("127.0.0.1", raw);
            File.WriteAllText(Path.Combine(outDir, "api.json"), raw);
            File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
            var done = Path.Combine(outDir, "done");
            for (var i = 0; i < 6000 && !File.Exists(done); i++) await Task.Delay(100);
        }
        finally { ClientLeaderboards.MasterHandler = null; ClientLeaderboards.MatchmakerHandler = null; }
    }
}
