using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: EXVS2_STANDIN_LM_SHOTS=&lt;folder&gt; starts a Client with invented
/// public-safe LM settings (no real IPs, tokens, or player IDs). Writes url.txt and waits for
/// &lt;folder&gt;/done. Does nothing in normal test runs.
/// </summary>
public sealed class StandinLmSettingsScreenshotHarness
{
    [Fact]
    public async Task Serve_Settings_ForStandinLmScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_STANDIN_LM_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);

        await using var c = await TestClient.Start();
        c.Rt.Settings.Name = "Sample Arcade";
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Lm.SetRelayToken("sample-token-not-a-real-secret");
        await c.Rt.ApplySettingsAsync(new SettingsEdit
        {
            Name = "Sample Arcade",
            CompleteSetup = true,
            Lm = new LmSettings
            {
                Mode = LmMode.Relay,
                LanIp = "auto",
                HubHost = "hub.example.com",
                HubPort = 48100,
                Lm = "Main",
                DetectMs = 5500,
                Seats = 8,
                DiscoveryPort = 49000,
                SessionPort = 48000,
                Group = 3,
                RelayId = "sample-shop",
                IdleSeconds = 120,
                IdleHoldSeconds = 60,
                AnnounceIntervalMs = 5000,
                JoinRetrySeconds = 30,
                DeadAfterSeconds = 15,
                SeatConflict = "keep",
                AllowCabs = { "10.0.0.21", "10.0.0.22" },
                LocalFallback = true,
                LmToCabDelaySeconds = 3,
                BootSettings = new Exvs2LmStandin.Lm.LmBootSettings
                {
                    TotalConnectionNum = 8,
                    Groups = new()
                    {
                        new Exvs2LmStandin.Lm.LmGroupSettings { ConnectionNum = 8, BattleMode = 0, CpuMode = 0, TrainingMode = 0, FreePlay = 1 },
                    },
                },
            },
        });

        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 9000 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
