namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: with EXVS2_BINDS_SCREENSHOTS=&lt;folder&gt; it starts a Client with four fake cab folders,
/// writes &lt;folder&gt;/url.txt and waits for &lt;folder&gt;/done (up to 3 minutes). Does nothing in normal test runs.
/// </summary>
public sealed class BindsScreenshotHarness
{
    [Fact]
    public async Task Serve_FakeCabs_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_BINDS_SCREENSHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Cab PC";
        var root = Path.Combine(c.Dir, "Games");
        foreach (var n in new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2", "EXVS2IB_V29_P3", "EXVS2IB_V29_P4" })
            await c.Post("api/op/games/add", new { path = BindsFixtures.Folder(root, n, snow: n == "EXVS2IB_V29"), name = n });
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 1800 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
