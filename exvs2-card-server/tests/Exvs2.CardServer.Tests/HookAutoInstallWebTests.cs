using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-20] Setup's Game patches step saves a choice; folders added later (Setup or Game folders) follow it.</summary>
public class HookAutoInstallWebTests
{
    private sealed class NotRunning : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    private static async Task<TestClient> Start()
    {
        var c = await TestClient.Start();
        var ship = Path.Combine(c.Dir, "ship"); Directory.CreateDirectory(ship);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 1, 0 });
        c.Rt.Hooks = new HookDllSettings(new NotRunning(), ship);
        return c;
    }

    [Fact]
    public async Task By_default_every_new_folder_gets_all_patches_and_hook_0_still_installs_the_dll()
    {
        await using var c = await Start();
        var st = await c.Get("api/op/settings");
        Assert.True(st["hookPatches"]!["install"]!.GetValue<bool>());
        Assert.True(st["hookPatches"]!["dynamicInputDelay"]!.GetValue<bool>());

        var a = ParityFixtures.GameFolder(c.Dir, "CAB1");
        var ra = await c.Post("api/op/games/add", new { path = a, name = "CAB1" });
        Assert.Equal("installed", ra["hook"]!["state"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(a, ExeFingerprints.HookDllName)));
        Assert.DoesNotContain("DynamicInputDelay=", File.ReadAllText(Path.Combine(a, HookDllSettings.IniName)));   // [2026-12-13] always on, no line

        var b = ParityFixtures.GameFolder(c.Dir, "CAB2");
        var rb = await c.Post("api/op/games/add", new { path = b, name = "CAB2", hook = "0" });
        Assert.Equal("installed", rb["hook"]!["state"]!.GetValue<string>());   // the DLL is still required
        Assert.True(File.Exists(Path.Combine(b, ExeFingerprints.HookDllName)));
        Assert.Contains("PairKeepSearching=0", File.ReadAllText(Path.Combine(b, HookDllSettings.IniName)));

        var games = await c.Get("api/op/games");
        Assert.True(games["hooks"]!["CAB1"]!["installed"]!.GetValue<bool>());
        Assert.True(games["hooks"]!["CAB2"]!["installed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Picked_switches_go_into_the_new_ini_and_none_still_installs_the_dll()
    {
        await using var c = await Start();
        await c.Post("api/op/settings", new { hookPatches = new { install = true, pairKeepSearching = false, freePlayNoEnd = true, dynamicInputDelay = false } });
        var a = ParityFixtures.GameFolder(c.Dir, "PICK");
        var ra = await c.Post("api/op/games/add", new { path = a, name = "PICK" });
        Assert.Equal("installed", ra["hook"]!["state"]!.GetValue<string>());
        var ini = File.ReadAllText(Path.Combine(a, HookDllSettings.IniName));
        Assert.Contains("PairKeepSearching=0", ini); Assert.Contains("FreePlayNoEnd=1", ini); Assert.DoesNotContain("DynamicInputDelay=", ini);   // [2026-12-13] netcode lock: always on, no line
        var opts = c.Rt.Hooks.Read(a);
        Assert.Equal(new[] { false, true, true }, opts.Patches.Select(p => p.On));

        // an existing ini (the player's own switches) is kept even with a different saved choice
        var k = ParityFixtures.GameFolder(c.Dir, "KEEP");
        File.WriteAllText(Path.Combine(k, HookDllSettings.IniName), "[hook]\r\nPairKeepSearching=1\r\n");
        var rk = await c.Post("api/op/games/add", new { path = k, name = "KEEP" });
        Assert.True(rk["hook"]!["keptIni"]!.GetValue<bool>());
        var kept = File.ReadAllText(Path.Combine(k, HookDllSettings.IniName));
        Assert.Contains("PairKeepSearching=1", kept);   // the player's switch is kept
        Assert.Contains("FreePlayNoEnd=1", kept);       // missing keys are added

        await c.Post("api/op/settings", new { hookPatches = new { install = false, pairKeepSearching = true, freePlayNoEnd = true, dynamicInputDelay = true } });
        Assert.False((await c.Get("api/op/settings"))["hookPatches"]!["install"]!.GetValue<bool>());
        var n = ParityFixtures.GameFolder(c.Dir, "NONE");
        var rn = await c.Post("api/op/games/add", new { path = n, name = "NONE" });
        Assert.Equal("installed", rn["hook"]!["state"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(n, ExeFingerprints.HookDllName)));
        Assert.Contains("PairKeepSearching=0", File.ReadAllText(Path.Combine(n, HookDllSettings.IniName)));
    }

    [Fact]
    public void Setup_has_a_game_patches_step_and_the_folder_step_has_no_patches_box()
    {
        var setup = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("setup.html")!);
        // [2026-12-03] the patch choice sits under the last step, Install the hook
        Assert.Contains("data-step=\"hook\"", setup);
        Assert.Contains("2. Install the hook", setup);
        Assert.Contains("name=\"hookmode\" value=\"all\" checked", setup);
        Assert.Contains("value=\"pick\"", setup); Assert.Contains("value=\"none\"", setup);
        foreach (var k in new[] { "PairKeepSearching", "FreePlayNoEnd", "DynamicInputDelay" }) Assert.Contains($"id=\"s-hk-{k}\"", setup);
        Assert.Contains("the game exe is never changed", setup);
        Assert.Contains("1. Pick your game folder", setup);
        Assert.DoesNotContain("s-addhook", setup);
        Assert.True(setup.IndexOf("data-step=\"folder\"", StringComparison.Ordinal) < setup.IndexOf("data-step=\"hook\"", StringComparison.Ordinal));
        var games = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("games.html")!);
        Assert.Contains("id=\"addhook\"", games);
        var js = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("app.js")!);
        Assert.Contains("const savePatches = async () =>", js);
        Assert.Contains("hookPatches: hp", js);
    }
}
