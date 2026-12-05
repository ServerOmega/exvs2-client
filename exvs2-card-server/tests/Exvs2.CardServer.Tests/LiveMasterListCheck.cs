using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-20] Manual live check only: with EXVS2_LIVE_MASTER=https://... it starts a Client, points its master list at
/// that master, checks the listed servers (with their connection policy) and adds one to the Client's own list. With
/// EXVS2_SCREENSHOT_HARNESS=&lt;folder&gt; it then writes url.txt and waits for &lt;folder&gt;/done. Skipped in normal runs.
/// </summary>
public sealed class LiveMasterListCheck
{
    [Fact]
    public async Task Live_master_list_reads_and_adds()
    {
        var master = Environment.GetEnvironmentVariable("EXVS2_LIVE_MASTER");
        if (string.IsNullOrEmpty(master)) return;
        var c = await TestClient.Start();
        await using var _ = c;
        c.Rt.Settings.SetupComplete = true;
        await c.Post("api/op/servers/master", new { url = master });
        var r = await c.Get("api/op/servers/master");
        Assert.True(r["ok"]!.GetValue<bool>(), r["message"]?.ToString());
        var rows = r["servers"]!.AsArray();
        var names = rows.Select(x => x!["name"]!.ToString()).ToList();
        Console.WriteLine("LIVE master rows: " + string.Join(" | ", rows.Select(x =>
            $"{x!["name"]} region={x["region"]} v={x["version"]} online={x["online"]} verified={x["verified"]} connFilter={x["connFilter"]?.ToJsonString()}")));
        var fr = rows.First(x => x!["name"]!.ToString().Contains("Server B"))!;
        Assert.Contains(rows, x => x!["name"]!.ToString().Contains("Server A"));
        Assert.True(fr["connFilter"]!["bars"]!.GetValue<bool>());
        Assert.Equal("[60,120]", fr["connFilter"]!["widenSteps"]!.ToJsonString());
        Assert.False(fr["inMyList"]!.GetValue<bool>());
        await c.Post("api/op/servers/add", new { matchUrl = fr["matchUrl"]!.ToString(), label = fr["name"]!.ToString(), region = fr["region"]!.ToString() });
        var again = await c.Get("api/op/servers/master");
        Assert.True(again["servers"]!.AsArray().First(x => x!["name"]!.ToString().Contains("Server B"))!["inMyList"]!.GetValue<bool>());
        Console.WriteLine("LIVE add-to-my-list: Server B now in the Client's list");
        var outDir = Environment.GetEnvironmentVariable("EXVS2_SCREENSHOT_HARNESS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        for (var i = 0; i < 180 && !File.Exists(Path.Combine(outDir, "done")); i++) await Task.Delay(1000);
    }
}
