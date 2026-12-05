namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: with EXVS2_REMOVE_MISSING_SHOTS=&lt;folder&gt; it starts a Client with two live
/// folders and two missing ones (P5/P6), writes url.txt, and waits for done. Does nothing in normal test runs.
/// </summary>
public sealed class RemoveMissingScreenshotHarness
{
    [Fact]
    public async Task Serve_MissingFolders_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_REMOVE_MISSING_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Cab PC";
        var root = Path.Combine(c.Dir, "Games");
        await c.Post("api/op/games/add", new { path = ParityFixtures.GameFolder(root, "EXVS2IB_V29"), name = "Cab 1" });
        await c.Post("api/op/games/add", new { path = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P2"), name = "Cab 2" });
        var p5 = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P5");
        var p6 = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P6");
        await c.Post("api/op/games/add", new { path = p5, name = "P5" });
        await c.Post("api/op/games/add", new { path = p6, name = "P6" });
        Directory.Delete(p5, true);
        File.Delete(Path.Combine(p6, "vsac29_Release.exe"));
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 1800 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
