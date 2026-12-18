using System.Net;
using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class ExperimentalSecondSendTests : IDisposable
{
    private sealed class Closed : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private sealed class Running : ICabRunningCheck { public string? RunningIn(string folder) => "running"; }
    private readonly string _root = Directory.CreateTempSubdirectory("second-send-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("auto")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("8")]
    public void Opt_in_keeps_only_valid_sender_values_through_startup_and_does_not_change_fingerprint(string value)
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes(HookDllSettings.DefaultIni()));
        var standard = NetcodeFingerprint.Of(doc);
        doc.Set("hook", "MicroDupSendMs", value);
        doc.Set("hook", "MicroDupOnLossMs", "7");
        doc.Set("hook", "SmartDelayMargin", "8");
        doc.RemoveWithComment("hook", HookDllSettings.Defaults20261212Marker);
        var path = Path.Combine(_root, HookDllSettings.IniName);
        File.WriteAllBytes(path, doc.ToBytes());
        var hooks = new HookDllSettings(new Closed(), _root) { ExperimentalSecondSend = true };
        hooks.MigrateDefaults20261208(_root);
        hooks.EnsureIniKeys(_root);
        var after = IniText.Parse(File.ReadAllBytes(path));
        Assert.Equal(value, after.Get("hook", "MicroDupSendMs"));
        Assert.Equal("7", after.Get("hook", "MicroDupOnLossMs"));
        Assert.Equal("2", after.Get("hook", "SmartDelayMargin"));
        Assert.Equal(standard, NetcodeFingerprint.Of(after));
        Assert.Empty(hooks.CheckNetcodeMismatches(_root));
        Assert.False(hooks.IsSettingLocked("MicroDupSendMs"));
        Assert.True(hooks.IsSettingLocked("SmartDelayMargin"));
        hooks.SetValue(_root, "MicroDupSendMs", "6");
        Assert.Throws<GameFolderException>(() => hooks.SetValue(_root, "SmartDelayMargin", "8"));
        Assert.Throws<GameFolderException>(() => hooks.SetValue(_root, "MicroDupSendMs", "9"));
        after.Set("hook", "MicroDupSendMs", "invalid");
        File.WriteAllBytes(path, after.ToBytes());
        Assert.Contains(hooks.CheckNetcodeMismatches(_root), m => m.Key == "MicroDupSendMs");

        hooks.ExperimentalSecondSend = false;
        hooks.EnsureIniKeys(_root);
        after = IniText.Parse(File.ReadAllBytes(path));
        Assert.Equal("auto", after.Get("hook", "MicroDupSendMs"));
        Assert.Equal("2", after.Get("hook", "MicroDupOnLossMs"));
        Assert.True(hooks.IsSettingLocked("MicroDupSendMs"));
    }

    [Fact]
    public async Task Ui_opt_in_persists_allows_full_range_and_off_restores_standard_without_unlocking_other_settings()
    {
        await using var c = await TestClient.Start();
        c.Rt.Hooks = new HookDllSettings(new Closed(), _root);
        var folder = ParityFixtures.GameFolder(c.Dir, "CAB1");
        c.Rt.Games.Add(folder, "CAB1");
        c.Rt.Hooks.EnsureIniKeys(folder);
        var before = await c.Get("api/op/hook-options");
        Assert.False(before["experimentalSecondSend"]!.GetValue<bool>());
        var blocked = await c.PostRaw("api/op/hook-options", new { key = "MicroDupSendMs", value = "1" });
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);

        var enabled = await c.Post("api/op/hook-options/second-send", new { enabled = "true" });
        Assert.True(enabled["ok"]!.GetValue<bool>());
        Assert.True(c.Rt.Settings.ExperimentalSecondSend);
        Assert.True(ClientSettings.Load(c.Rt.Config.DataDir).ExperimentalSecondSend);
        using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(c.Rt.Config.DataDir, "client.json"))))
            Assert.True(json.RootElement.GetProperty("experimentalSecondSend").GetBoolean());
        var catalog = enabled["view"]!["catalog"]!.AsArray();
        Assert.False(catalog.Single(o => o!["key"]!.GetValue<string>() == "MicroDupSendMs")!["locked"]!.GetValue<bool>());
        Assert.True(catalog.Single(o => o!["key"]!.GetValue<string>() == "MinInputDelay")!["locked"]!.GetValue<bool>());
        Assert.Equal("text", catalog.Single(o => o!["key"]!.GetValue<string>() == "MicroDupSendMs")!["kind"]!.GetValue<string>());
        await c.Post("api/op/hook-options", new { key = "MicroDupSendMs", value = "1" });
        await c.Post("api/op/hook-options", new { key = "MicroDupOnLossMs", value = "0" });
        var entry = c.Rt.Games.List().Single();
        Assert.DoesNotContain(c.Rt.Parity.NetcodeGate.Fresh(entry).Items, m => HookDllSettings.IsSecondSendKey(m.Key));
        Assert.True(c.Rt.Parity.NetcodeGate.AllowBoot(entry));
        var ini = Path.Combine(folder, HookDllSettings.IniName);
        var valid = File.ReadAllText(ini);
        File.WriteAllText(ini, valid.Replace("MicroDupSendMs=1", "MicroDupSendMs=99", StringComparison.Ordinal));
        Assert.False(c.Rt.Parity.NetcodeGate.AllowBoot(entry));
        File.WriteAllText(ini, valid.Replace("SmartDelayMargin=2", "SmartDelayMargin=8", StringComparison.Ordinal));
        Assert.Contains(c.Rt.Parity.NetcodeGate.Fresh(entry).Items, m => m.Key == "SmartDelayMargin");
        File.WriteAllText(ini, valid);
        c.Rt.ResetNetcodeOnLaunch();
        Assert.Contains("MicroDupSendMs=1", File.ReadAllText(Path.Combine(folder, HookDllSettings.IniName)));
        var disabled = await c.Post("api/op/hook-options/second-send", new { enabled = "false" });
        Assert.True(disabled["ok"]!.GetValue<bool>());
        Assert.False(c.Rt.Settings.ExperimentalSecondSend);
        Assert.False(ClientSettings.Load(c.Rt.Config.DataDir).ExperimentalSecondSend);
        Assert.Contains("MicroDupSendMs=auto", File.ReadAllText(Path.Combine(folder, HookDllSettings.IniName)));
        Assert.Contains("MicroDupOnLossMs=2", File.ReadAllText(Path.Combine(folder, HookDllSettings.IniName)));
    }

    [Fact]
    public async Task Changing_opt_in_is_refused_while_a_cab_is_running()
    {
        await using var c = await TestClient.Start();
        c.Rt.Games.Add(ParityFixtures.GameFolder(c.Dir, "CAB1"), "CAB1");
        c.Rt.Hooks = new HookDllSettings(new Running(), _root);
        var result = await c.PostRaw("api/op/hook-options/second-send", new { enabled = "true" });
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.False(c.Rt.Settings.ExperimentalSecondSend);
    }

    [Fact]
    public void Checkbox_and_coupled_fallback_notes_are_translated_in_every_locale()
    {
        var keys = new[] { "experiment", "experiment_note", "close", "loss", "loss_note", "enabled", "disabled" };
        var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(ClientWeb.Asset("i18n.en.json")!)!;
        foreach (var locale in new[] { "ja", "ko", "zh-Hans", "zh-Hant", "es", "pt" })
        {
            var table = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(ClientWeb.Asset($"i18n.{locale}.json")!)!;
            foreach (var key in keys)
            {
                var name = "extra.second_send_" + key;
                Assert.False(string.IsNullOrWhiteSpace(table[name]));
                Assert.NotEqual(en[name], table[name]);
            }
        }
    }

    [Fact]
    public void Checkbox_renders_off_by_default_reveals_input_and_calls_only_the_scoped_api()
    {
        var path = Path.Combine(_root, "hook-options.js");
        File.WriteAllBytes(path, ClientWeb.Asset("hook-options.js")!);
        var test = Path.Combine(_root, "ui-test.js");
        File.WriteAllText(test, """
            const fs = require("fs"), vm = require("vm"), assert = require("assert");
            class E {
              constructor(tag, attrs, kids) { this.tag = tag; Object.assign(this, attrs); this.children = kids.flat().filter(Boolean); this.events = {}; }
              addEventListener(n, f) { this.events[n] = f; }
              replaceChildren(...kids) { this.children = kids; }
              querySelector() { return null; }
            }
            const el = (tag, attrs = {}, ...kids) => new E(tag, attrs, kids);
            const all = e => [e, ...e.children.flatMap(all)];
            let enabled = false, running = false, calls = [];
            const data = () => ({ groups: [{id:"advanced",title:"Advanced"}],
              catalog: [{key:"MicroDupSendMs",group:"advanced",label:"Second send",kind:enabled?"text":"choice",default:"auto",locked:!enabled,options:["auto","0"]}],
              values: [{key:"MicroDupSendMs",value:"auto"}], experimentalSecondSend:enabled, anyRunning:running });
            const api = async (url, body) => { if (body) { calls.push([url,body]); enabled = body.enabled === "true"; return {ok:true,view:data()}; } return data(); };
            const ctx = {window:{},el,api,busy:async (ctl,fn)=>fn()};
            vm.runInNewContext(fs.readFileSync(process.argv[2],"utf8"),ctx);
            (async () => {
              const host = new E("div",{},[]);
              const status = new E("p",{},[]);
              ctx.window.mountHookOptions(host,status);
              await host._reloadHookOptions();
              let box = all(host).find(e=>e.type==="checkbox");
              assert.ok(box,status.textContent || "checkbox did not render");
              assert.strictEqual(box.checked,false);
              assert.ok(!all(host).some(e=>e.type==="text"));
              box.checked = true; await box.events.change();
              assert.strictEqual(calls[0][0],"/api/op/hook-options/second-send");
              assert.strictEqual(calls[0][1].enabled,"true");
              assert.ok(all(host).some(e=>e.type==="text"&&e.value==="auto"&&!e.disabled));
              running = true; await host._reloadHookOptions();
              assert.strictEqual(all(host).find(e=>e.type==="checkbox").disabled,true);
              console.log("ok");
            })().catch(e=>{console.error(e);process.exitCode=1;});
            """);
        var run = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        run.ArgumentList.Add(test);
        run.ArgumentList.Add(path);
        using var process = Process.Start(run)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(20000), "UI test timed out");
        Assert.True(process.ExitCode == 0, error + output);
        Assert.Contains("ok", output);
    }
}
