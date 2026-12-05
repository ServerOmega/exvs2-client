using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-20 F1] Manual local sim only (skipped in normal runs): EXVS2_SIM_MASTERS="url1,url2,url3" and optional
/// EXVS2_SIM_MM (a local matchmaker's match URL, for region chips on the Players page). Starts a Client, saves the
/// masters, prints the merged list, then with EXVS2_SCREENSHOT_HARNESS=&lt;folder&gt; writes url.txt and serves until
/// &lt;folder&gt;/done so masters can be killed from outside while the page and /api/op/servers/master are checked.
/// </summary>
public sealed class F1LiveSimHarness
{
    [Fact]
    public async Task Serve_three_masters()
    {
        var masters = Environment.GetEnvironmentVariable("EXVS2_SIM_MASTERS");
        if (string.IsNullOrEmpty(masters)) return;
        var mm = Environment.GetEnvironmentVariable("EXVS2_SIM_MM");
        var c = await TestClient.Start(dir =>
        {
            if (string.IsNullOrEmpty(mm)) return;
            var path = Path.Combine(dir, Core.Config.ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"] ??= new JsonObject();
            cfg["matchmaking"]!["matchUrl"] = mm;
            cfg["matchmaking"]!["label"] = "SIM-Server A real";
            File.WriteAllText(path, cfg.ToJsonString());
        });
        await using var _ = c;
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Cab PC";
        await c.Post("api/op/servers/master", new { masters = masters.Replace(',', '\n') });
        var r = await c.Get("api/op/servers/master");
        Console.WriteLine("SIM masters=" + r["masters"]!.ToJsonString() + " ok=" + r["ok"] + " message=" + r["message"]);
        foreach (var x in r["servers"]!.AsArray())
            Console.WriteLine($"SIM row {x!["name"]} regionCode={x["regionCode"]} sources={x["sources"]} aliases={x["aliases"]!.ToJsonString()} online={x["online"]}");
        var outDir = Environment.GetEnvironmentVariable("EXVS2_SCREENSHOT_HARNESS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        File.WriteAllText(Path.Combine(outDir, "datadir.txt"), c.Data);
        for (var i = 0; i < 1800 && !File.Exists(Path.Combine(outDir, "done")); i++) await Task.Delay(500);
    }
}
