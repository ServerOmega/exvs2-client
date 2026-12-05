using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Public-safe UI screenshots. Set EXVS2_UI_SHOTS=&lt;folder&gt; to start a Client with invented Sample Arcade cabs,
/// write url.txt, and wait for done (up to 3 minutes). No-ops in normal test runs.
/// </summary>
public sealed class UiScreenshotHarness
{
    [Fact]
    public async Task Serve_SampleArcade_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_UI_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Sample Arcade";
        var root = Path.Combine(c.Dir, "Games");
        var names = new[] { "Sample Cab 1", "Sample Cab 2", "Sample Cab 3", "Sample Cab 4" };
        for (var i = 0; i < names.Length; i++)
        {
            var path = BindsFixtures.Folder(root, names[i], snow: i == 0);
            File.WriteAllBytes(Path.Combine(path, "29", "testmode_pcb.json"), SampleTestMode(i));
            File.WriteAllBytes(Path.Combine(path, "bngrw.dll"), Encoding.ASCII.GetBytes("MZ\0\0EnableFullDevMenu\0devmenu\0"));
            await c.Post("api/op/games/add", new { path, name = names[i] });
        }
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 1800 && !File.Exists(done); i++) await Task.Delay(100);
    }

    static byte[] SampleTestMode(int cab)
    {
        var kv = new List<(string Key, long Value)>
        {
            (TestModeFile.NetworkIdKey, cab),
            (TestModeFile.UseGamePadKey, 1),
        };
        foreach (var o in TestMenuOptions.All)
        {
            long v = o.Kind == TestMenuOptions.Toggle ? (o.Setting.Contains("Free play") || o.Setting.StartsWith("#6") || o.Setting.StartsWith("#27") || o.Setting.StartsWith("Content:") || o.Setting.StartsWith("Ranking:") ? 1 : 0) : o.Min;
            if (o.Key == TestMenuOptions.MasterVolumeKey) v = 8;
            if (o.Key == TestMenuOptions.UseSettingFileKey) v = 0;
            if (o.Key.EndsWith("totalConnectionNum") || o.Key.EndsWith("connectionNum")) v = cab == 0 ? 16 : 4;
            if (o.Key.Contains("hours.[0]")) v = 22;
            if (o.Key.Contains("minutes.[0]")) v = 30;
            kv.Add((o.Key, v));
        }
        var storage = new JsonObject();
        foreach (var (k, v) in kv) storage[k] = new JsonObject { ["type"] = "int", ["value"] = v };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        return TestModeFile.Pack(1, body, Array.Empty<byte>());
    }
}
