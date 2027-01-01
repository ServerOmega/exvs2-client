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
        Assert.DoesNotContain("DynamicInputDelay", keys);   // [2026-12-13] always on for every player, so not shown
        Assert.Contains("FocusOnlyKeyboard", keys);
        // [2026-12-13] SubFrameTimeSync is shared netcode: listed read-only while netcode is locked
        Assert.True(v["catalog"]!.AsArray().Single(o => o!["key"]!.GetValue<string>() == "SubFrameTimeSync")!["locked"]!.GetValue<bool>());
        Assert.False(v["catalog"]!.AsArray().Single(o => o!["key"]!.GetValue<string>() == "FocusOnlyKeyboard")!["locked"]!.GetValue<bool>());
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
    public async Task Input_delay_options_are_listed_in_advanced_and_shared_netcode_ones_follow_the_netcode_lock()
    {
        await using var c = await Start();
        var v = await c.Get("api/op/hook-options");
        var cat = v["catalog"]!.AsArray();
        foreach (var k in new[] { "MinInputDelay", "EarlyInputSend", "EarlySendDelayCredit" })
        {
            var o = cat.Single(x => x!["key"]!.GetValue<string>() == k)!;
            Assert.Equal("advanced", o["group"]!.GetValue<string>());
            Assert.False(string.IsNullOrWhiteSpace(o["label"]!.GetValue<string>()));
            Assert.False(string.IsNullOrWhiteSpace(o["note"]!.GetValue<string>()));
        }
        var min = cat.Single(x => x!["key"]!.GetValue<string>() == "MinInputDelay")!;
        Assert.Equal("choice", min["kind"]!.GetValue<string>());
        Assert.Equal(new[] { "2", "3", "4" }, min["options"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("2", min["default"]!.GetValue<string>());
        // MinInputDelay and EarlyInputSend are shared netcode: read-only while netcode is locked
        Assert.True(min["locked"]!.GetValue<bool>());
        Assert.Contains("unlock", min["lockedNote"]!.GetValue<string>());
        Assert.True(cat.Single(x => x!["key"]!.GetValue<string>() == "EarlyInputSend")!["locked"]!.GetValue<bool>());
        // [2026-12-14] the credit is a netcode key the Client resets to the shipped value on every start, so it is locked too
        var credit = cat.Single(x => x!["key"]!.GetValue<string>() == "EarlySendDelayCredit")!;
        Assert.True(credit["locked"]!.GetValue<bool>());
        Assert.False(cat.Single(x => x!["key"]!.GetValue<string>() == "MicroDupSendMs")!["locked"]!.GetValue<bool>());   // player can turn micro duplicate sends off
        Assert.False(cat.Single(x => x!["key"]!.GetValue<string>() == "SharedInputDelay")!["locked"]!.GetValue<bool>());   // player can turn shared input delay off
        Assert.False(cat.Single(x => x!["key"]!.GetValue<string>() == "TapLatch")!["locked"]!.GetValue<bool>());   // controller keys stay free
        Assert.Equal("EarlyInputSend", credit["parent"]!.GetValue<string>());
        // debug and held timing keys stay out ([2026-12-13] LatencyProbe and LateFrameStart are listed under Advanced now)
        foreach (var k in new[] { "LateFrameStartMarginMs", "Trace", "SharedIpReuseAddr", "DynamicInputDelay", "DesyncGuardEndMatch", "DesyncGuardTest" })
            Assert.DoesNotContain(cat, x => x!["key"]!.GetValue<string>() == k);
        // the log switch stays in the list
        Assert.Contains(cat, x => x!["key"]!.GetValue<string>() == "Log");
        // hidden from the UI only: the key and its default stay in the hook ini the Client writes
        Assert.Contains("SharedIpReuseAddr=", HookDllSettings.DefaultIni());

        c.Rt.Hooks.LockNetcode = false;
        var u = await c.Get("api/op/hook-options");
        Assert.False(u["catalog"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "MinInputDelay")!["locked"]!.GetValue<bool>());
        Assert.False(u["catalog"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "SubFrameTimeSync")!["locked"]!.GetValue<bool>());
        Assert.DoesNotContain(u["catalog"]!.AsArray(), x => x!["key"]!.GetValue<string>() == "DynamicInputDelay");   // never offered, even unlocked
    }

    [Fact]
    public async Task Saving_the_credit_changes_only_that_key_keeps_crlf_without_bom_and_keeps_per_cab_values()
    {
        await using var c = await Start();
        var a = ParityFixtures.GameFolder(c.Dir, "CAB1");
        var b = ParityFixtures.GameFolder(c.Dir, "CAB2");
        await c.Post("api/op/games/add", new { path = a, name = "CAB1" });
        await c.Post("api/op/games/add", new { path = b, name = "CAB2" });
        var baseIni = HookDllSettings.DefaultIni().Replace("\r\nEarlySendDelayCredit=1\r\n", "\r\nEarlySendDelayCredit=0\r\n");
        // cab 1 and cab 2 differ on a per-cab option (Official LM: work with one cab)
        var iniB = baseIni.Replace("\r\nLmSingleCab=1\r\n", "\r\nLmSingleCab=0\r\n");
        var iniA = baseIni;
        Assert.NotEqual(iniA, iniB);
        Assert.Contains("\r\nEarlySendDelayCredit=0\r\n", baseIni);
        File.WriteAllText(Path.Combine(a, HookDllSettings.IniName), iniA, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(b, HookDllSettings.IniName), iniB, new UTF8Encoding(false));

        var r = await c.Post("api/op/hook-options", new { key = "EarlySendDelayCredit", value = "1" });
        Assert.True(r["ok"]!.GetValue<bool>());
        foreach (var (folder, before) in new[] { (a, iniA), (b, iniB) })
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, HookDllSettings.IniName));
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            var after = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain("\n", after.Replace("\r\n", ""));
            var diff = before.Split("\r\n").Zip(after.Split("\r\n")).Where(p => p.First != p.Second).ToList();
            Assert.Single(diff);
            Assert.Equal("EarlySendDelayCredit=0", diff[0].First);
            Assert.Equal("EarlySendDelayCredit=1", diff[0].Second);
        }
        Assert.Contains("\r\nLmSingleCab=1\r\n", File.ReadAllText(Path.Combine(a, HookDllSettings.IniName)));
        Assert.Contains("\r\nLmSingleCab=0\r\n", File.ReadAllText(Path.Combine(b, HookDllSettings.IniName)));

        // minimum input delay: 2-4 only, and refused while netcode is locked
        var locked = await c.PostRaw("api/op/hook-options", new { key = "MinInputDelay", value = "3" });
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        c.Rt.Hooks.LockNetcode = false;
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("MinInputDelay", "1"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("MinInputDelay", "5"));
        var ok = await c.Post("api/op/hook-options", new { key = "MinInputDelay", value = "3" });
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Contains("\r\nMinInputDelay=3\r\n", File.ReadAllText(Path.Combine(a, HookDllSettings.IniName)));

        // A BOM and LF line endings alone are not a change: saving the value the file already has leaves those bytes.
        var lf = iniB.Replace("\r\n", "\n");
        var bomLf = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(lf)).ToArray();
        File.WriteAllBytes(Path.Combine(b, HookDllSettings.IniName), bomLf);
        var same = await c.Post("api/op/hook-options", new { key = "EarlySendDelayCredit", value = "0" });
        Assert.True(same["ok"]!.GetValue<bool>());
        Assert.Equal(bomLf, File.ReadAllBytes(Path.Combine(b, HookDllSettings.IniName)));

        // A real value change is written as CRLF without a BOM. The other cab's own values stay.
        var r2 = await c.Post("api/op/hook-options", new { key = "EarlySendDelayCredit", value = "1" });
        Assert.True(r2["ok"]!.GetValue<bool>());
        var b2 = File.ReadAllBytes(Path.Combine(b, HookDllSettings.IniName));
        Assert.False(b2.Length >= 3 && b2[0] == 0xEF && b2[1] == 0xBB && b2[2] == 0xBF);
        var t2 = Encoding.UTF8.GetString(b2);
        Assert.Contains("\r\n", t2);
        Assert.DoesNotContain("\n", t2.Replace("\r\n", ""));
        Assert.Contains("\r\nEarlySendDelayCredit=1\r\n", t2);
        Assert.Contains("\r\nLmSingleCab=0\r\n", t2);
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
        Assert.Contains("el(\"details\", { class: \"hookgrp hookadv\"", js);   // [2026-12-08] Advanced starts collapsed
        Assert.Contains("advOpen", js);
        Assert.Contains("mountHookOptions?.(\"#s-hookopts\"", app);
        Assert.Contains("mountHookOptions?.(\"#hookopts\"", app);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("app.css")!);
        var at = css.IndexOf("/* [2026-12-03] Hook options", StringComparison.Ordinal);
        Assert.True(at >= 0);
        Assert.DoesNotContain("transform:", css[at..]);
        Assert.DoesNotContain("box-shadow:", css[at..]);
    }
}
