using System.Net;
using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Setup's hook step and Settings › Hook share one options API and one component.</summary>
public class HookOptionsWebTests
{
    private sealed class NotRunning : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private sealed class Running : ICabRunningCheck { public string? RunningIn(string folder) => "vsac29_Release.exe is running"; }

    private static async Task<TestClient> Start()
    {
        var c = await TestClient.Start();
        var ship = Path.Combine(c.Dir, "ship"); Directory.CreateDirectory(ship);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 1, 0 });
        c.Rt.Hooks = new HookDllSettings(new NotRunning(), ship);
        return c;
    }

    [Fact]
    public async Task Get_lists_the_catalog_and_defaults_before_any_folder_exists()
    {
        await using var c = await Start();
        var v = await c.Get("api/op/hook-options");
        Assert.Contains("Add a game folder first", v["summary"]!.GetValue<string>());
        Assert.False(v["anyRunning"]!.GetValue<bool>());
        Assert.True(v["netcodeLocked"]!.GetValue<bool>());
        var keys = v["catalog"]!.AsArray().Select(o => o!["key"]!.GetValue<string>()).ToList();
        Assert.Contains("TimeRentalInfinite", keys);
        Assert.Contains("PingOverlay", keys);
        Assert.Contains("FrameTiming", keys);
        Assert.DoesNotContain("Trace", keys);
        Assert.DoesNotContain("PadLog", keys);
        var did = v["catalog"]!.AsArray().Single(o => o!["key"]!.GetValue<string>() == "DynamicInputDelay");
        Assert.True(did!["locked"]!.GetValue<bool>());
        Assert.Equal("0", v["values"]!.AsArray().Single(o => o!["key"]!.GetValue<string>() == "TimeRentalInfinite")!["value"]!.GetValue<string>());
        var st = await c.PostRaw("api/op/hook-options", new { key = "TimeRentalInfinite", value = "1" });
        Assert.Equal(HttpStatusCode.BadRequest, st.StatusCode);
    }

    [Fact]
    public async Task Post_writes_every_cabs_ini_keeps_comments_and_says_when_a_cab_is_running()
    {
        await using var c = await Start();
        var a = ParityFixtures.GameFolder(c.Dir, "CAB1");
        var b = ParityFixtures.GameFolder(c.Dir, "CAB2");
        await c.Post("api/op/games/add", new { path = a, name = "CAB1" });
        await c.Post("api/op/games/add", new { path = b, name = "CAB2" });
        File.WriteAllText(Path.Combine(a, HookDllSettings.IniName), "; keep me\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nTimeRentalInfinite=0\r\n");

        var r = await c.Post("api/op/hook-options", new { key = "TimeRentalInfinite", value = "1" });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Contains("every cab", r["message"]!.GetValue<string>());
        var ta = File.ReadAllText(Path.Combine(a, HookDllSettings.IniName));
        Assert.Contains("; keep me", ta);
        Assert.Contains("TimeRentalInfinite=1", ta);
        Assert.Contains("\r\n", ta);
        Assert.False(ta.StartsWith('\uFEFF'));
        Assert.Contains("TimeRentalInfinite=1", File.ReadAllText(Path.Combine(b, HookDllSettings.IniName)));
        Assert.Single(Directory.GetFiles(a, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));

        var locked = await c.PostRaw("api/op/hook-options", new { key = "SmartDelay", value = "0" });
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        var body = await locked.Content.ReadAsStringAsync();
        Assert.Contains("same for every player", body, StringComparison.OrdinalIgnoreCase);

        c.Rt.Hooks = new HookDllSettings(new Running(), Path.Combine(c.Dir, "ship")) { LockNetcode = true };
        var run = await c.Post("api/op/hook-options", new { key = "NoMenuTimers", value = "1" });
        Assert.True(run["ok"]!.GetValue<bool>());
        Assert.True(run["anyRunning"]!.GetValue<bool>());
        Assert.Contains("next time it starts", run["message"]!.GetValue<string>());
        Assert.Contains("NoMenuTimers=1", File.ReadAllText(Path.Combine(a, HookDllSettings.IniName)));
    }

    [Fact]
    public void Setup_and_settings_share_the_hook_options_component()
    {
        var setup = Encoding.UTF8.GetString(ClientWeb.Asset("setup.html")!);
        var settings = Encoding.UTF8.GetString(ClientWeb.Asset("settings.html")!);
        var tabs = Encoding.UTF8.GetString(ClientWeb.Asset("settings-tabs.js")!);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("hook-options.js")!);
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("id=\"s-hookopts\"", setup);
        Assert.Contains("hook-options.js", setup);
        Assert.Contains("<details class=\"adv\" id=\"s-hookpatches\"><summary>Patches (all on by default)</summary>", setup);
        Assert.Contains("id=\"hookopts\"", settings);
        Assert.Contains("data-stab=\"hook\"", settings);
        Assert.Contains("hook-options.js", settings);
        Assert.Contains("[\"hook\", \"Hook settings\"]", tabs);
        Assert.Contains("hook: \"online\"", tabs);
        Assert.Contains("id === \"hook\"", tabs);
        Assert.Contains("/api/op/hook-options", js);
        Assert.Contains("window.mountHookOptions", js);
        Assert.Contains("mountHookOptions?.(\"#s-hookopts\"", app);
        Assert.Contains("mountHookOptions?.(\"#hookopts\"", app);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("app.css")!);
        var at = css.IndexOf("/* [2026-12-03] Hook options", StringComparison.Ordinal);
        Assert.True(at >= 0);
        Assert.DoesNotContain("transform:", css[at..]);
        Assert.DoesNotContain("box-shadow:", css[at..]);
    }
}
