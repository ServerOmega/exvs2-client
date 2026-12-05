namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: with EXVS2_IMPORT_HARNESS=&lt;folder&gt; it starts a first-run Client and a synthetic old
/// server folder, writes &lt;folder&gt;/url.txt and &lt;folder&gt;/old.txt and waits for &lt;folder&gt;/done (up to 3 minutes).
/// Does nothing in normal test runs.
/// </summary>
public sealed class ImportScreenshotHarness
{
    [Fact]
    public async Task Serve_FirstRunSetup_WithASyntheticOldServer()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_IMPORT_HARNESS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(701), "AMURO", 40, 12, battles: 3);
        f.AddCard(FakeCard.Make(702), "CHAR", 33, 30, battles: 2);
        f.AddCard(FakeCard.Make(703), "", 0, 0, battles: 0);
        var server = Path.Combine(f.Dir, "server");
        Directory.CreateDirectory(Path.Combine(server, "Configurations"));
        File.WriteAllText(Path.Combine(server, "Configurations", "server.json"), "{ \"OnlineTag\": { \"ServerId\": 3 } }");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Copy(f.DbPath, Path.Combine(server, "ServerInfinite.db"));
        await using var c = await TestClient.Start();
        // One card already registered here, to show a conflict.
        c.Rt.Server!.Context.Cards.Create(Core.Security.CardKeys.Derive(FakeCard.Make(702).AccessCode, FakeCard.Make(702).ChipId), TestServer.BaseConfig());
        File.WriteAllText(Path.Combine(outDir, "old.txt"), server);
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (int i = 0; i < 1800 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
