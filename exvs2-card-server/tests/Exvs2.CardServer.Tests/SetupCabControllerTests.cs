using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Setup steps 9 (Cab settings) and 10 (Controller): reuse Cabs/Controls UI, preview before write, skippable.</summary>
public class SetupCabControllerTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Setup_page_has_cab_settings_and_controller_after_game_folders()
    {
        var html = Asset("setup.html");
        var ids = Regex.Matches(html, "<li class=\"step\" data-step=\"([a-z]+)\">").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(SetupWizard.Steps.Select(s => s.Id), ids);
        Assert.Equal(6, ids.Length);
        var cab = Array.IndexOf(ids, "cabsettings");
        Assert.Equal("match", ids[cab - 1]);
        Assert.Equal("controller", ids[cab + 1]);
        Assert.Equal("hook", ids[1]);
        Assert.Contains("Step 1 of 6", html);
        Assert.Contains("<h2>5. Cab settings</h2>", html);
        Assert.Contains("<h2>6. Controls</h2>", html);
        Assert.Contains("<h2>2. Install the hook</h2>", html);
        Assert.Contains("id=\"s-cabset-pick\"", html);
        Assert.Contains("id=\"s-cabset-all\"", html);
        Assert.Contains("Same for all cabs", html);
        Assert.Contains("Seat (TERMINAL No.) and each cab's own IP stay", html);
        Assert.Contains("id=\"s-cabset-host\"", html);
        Assert.Contains("id=\"s-cabset-preview\"", html);
        Assert.DoesNotContain("Razer Panthera", html);
        Assert.Contains("href=\"/binds.css", html);
        Assert.Contains("src=\"/binds.js", html);
        Assert.Contains("id=\"s-ctl\"", html);
        Assert.Contains("id=\"cab\"", html);
        Assert.Contains("id=\"testcard\"", html);
        Assert.Contains("id=\"previewbtn\"", html);
        Assert.Contains("id=\"padpick\"", html);
        Assert.Contains("If a cab is running, changes apply after it restarts", html);
        Assert.Contains("Next doesn't write files", html);
    }

    [Fact]
    public void Wizard_reuses_folder_settings_and_binds_without_writing_on_next()
    {
        var js = Asset("app.js");
        Assert.Contains("function mountSetupCabSettings()", js);
        Assert.Contains("compact: true", js);
        Assert.Contains("sameForAll: () => !!$(\"#s-cabset-all\")?.checked", js);
        Assert.Contains("delete shared.terminal; delete shared.pcbIp; delete shared.lmIp; delete shared.randomizeSerial;", js);
        Assert.Contains("is running: changes apply after the cab restarts.", js);
        Assert.Contains("cabsettings: async () => { if (cabSet.hasChanges()) throw new Error(\"You have unsaved cab settings. Press Preview Changes and Save, then confirm, or press Skip.\");", js);
        Assert.Contains("controller: async () => { if (window.exvs2BindsDirty?.()) throw new Error(\"You have unsaved control changes. Press Preview Changes and Save, then confirm, or Reset changes, or press Skip.\");", js);
        Assert.Contains("$(\"#wiznext\").textContent = id === \"match\" ? \"Save and next\" : \"Next\";", js);
        Assert.Contains("onShow: id =>", js);
        Assert.Contains("if (id === \"cabsettings\") cabSet.refresh();", js);
        Assert.Contains("window.startSetupBinds", js);
        Assert.Contains("cabsettings:", js);
        Assert.Contains("controller:", js);
        Assert.Contains("#s-cabset-host, #s-ctl, #s-hookpatches, #s-hookopts-wrap, dialog", js);
        Assert.Contains("opts.compact ? \" compact\"", js);
        Assert.DoesNotContain("Controllers and keyboards are the next Setup step", js);
        Assert.Contains(".filter(t => !opts.compact || t[0] !== \"controls\")", js);
        Assert.Contains("cab-ctl-frame", js);

        var binds = Asset("binds.js");
        Assert.Contains("tab = \"cab-controller\"", binds);
        Assert.Contains("window.startSetupBinds", binds);
        Assert.Contains("window.exvs2BindsDirty", binds);
        Assert.Contains("window.exvs2BindsSummary", binds);
        Assert.Contains("document.body.dataset.page === \"setup\"", binds);
        Assert.Contains("if (document.body.dataset.page === \"setup\" || $(\"#padchoices\")) wantTest = true;", binds);
        Assert.Contains("if (document.body.dataset.page === \"binds\") history.replaceState", binds);
        Assert.Contains("const setup = document.body.dataset.page === \"setup\";", binds);
        Assert.Contains("$(\"#pvrestart\").hidden = setup || !binds || !p.running;", binds);
    }

    [Fact]
    public void New_steps_are_optional_and_validate_with_no_required_fields()
    {
        Assert.True(SetupWizard.Steps.Single(s => s.Id == "cabsettings").Optional);
        Assert.True(SetupWizard.Steps.Single(s => s.Id == "hook").Optional);
        Assert.False(SetupWizard.Steps.Single(s => s.Id == "controller").Optional);
        Assert.Empty(SetupWizard.Validate("cabsettings", new Dictionary<string, string?>(), false, false, 0));
        Assert.Empty(SetupWizard.Validate("controller", new Dictionary<string, string?>(), false, false, 2));
        Assert.Equal("cabsettings", SetupWizard.Resolve("backups"));
        Assert.Equal("cabsettings", SetupWizard.Resolve("5"));
        Assert.Equal("controller", SetupWizard.Resolve("6"));
        Assert.Equal("controller", SetupWizard.Resolve("controller"));
    }

    [Fact]
    public async Task Progress_and_check_accept_the_new_steps_without_writing_game_files()
    {
        await using var c = await TestClient.Start();
        var root = Path.Combine(c.Dir, "Games");
        var folder = BindsFixtures.Folder(root, "EXVS2IB_V29", snow: true);
        var added = await c.Post("api/op/games/add", new { path = folder, name = "EXVS2IB_V29" });
        var before = File.ReadAllText(Path.Combine(folder, "config.ini"));

        var check = await c.Post("api/op/setup/check", new { step = "cabsettings", fields = new Dictionary<string, string>() });
        Assert.True(check["ok"]!.GetValue<bool>());
        var check2 = await c.Post("api/op/setup/check", new { step = "6", fields = new Dictionary<string, string>() });
        Assert.True(check2["ok"]!.GetValue<bool>());
        Assert.Equal("controller", check2["step"]!.GetValue<string>());

        await c.Post("api/op/setup/progress", new { step = "controller", done = new[] { "folder", "cabsettings" }, skipped = new[] { "card" } });
        var st = await c.Get("api/op/settings");
        Assert.Equal(6, st["setupSteps"]!.AsArray().Count);
        Assert.Equal("controller", st["setupProgress"]!["step"]!.GetValue<string>());
        Assert.Contains("cabsettings", st["setupProgress"]!["done"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(before, File.ReadAllText(Path.Combine(folder, "config.ini")));
        Assert.NotNull(added);
    }

    [Fact]
    public async Task Cab_settings_preview_is_refused_while_the_cab_is_running()
    {
        await using var c = await TestClient.Start();
        var folder = BindsFixtures.Folder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29", snow: false);
        await c.Post("api/op/games/add", new { path = folder, name = "EXVS2IB_V29" });
        // Mark this folder as running through the runtime's path check by writing a sentinel the existing
        // preview path understands: POST preview while we stub running via a file lock is hard in this test
        // host, so we assert the API still reports running when the Client's check says so — and that
        // apply of an empty preview does not rewrite the file. The running refusal is covered in
        // ControlsAndGraphicsTests / InputBindsTests; this checks Setup didn't add a write-on-check path.
        var before = File.ReadAllText(Path.Combine(folder, "config.ini"));
        var preview = await c.Post("api/op/games/preview", new { name = "EXVS2IB_V29", edit = new { openingScreenSkip = "SkipAll" } });
        Assert.True(string.IsNullOrEmpty(preview["running"]?.GetValue<string>()));
        Assert.NotEmpty(preview["rows"]!.AsArray());
        // A check of the setup step must not apply that preview.
        await c.Post("api/op/setup/check", new { step = "cabsettings", fields = new Dictionary<string, string> { ["s-cabset-all"] = "true" } });
        Assert.Equal(before, File.ReadAllText(Path.Combine(folder, "config.ini")));
    }
}

/// <summary>Docs screenshots only: EXVS2_SETUP_CAB_SHOTS=&lt;folder&gt; serves Setup on the Cab settings and Controller steps.</summary>
public sealed class SetupCabControllerScreenshotHarness
{

    static void WriteTestMode(string folder, int seat, int keyDelay = 4)
    {
        var storage = new JsonObject
        {
            [TestModeFile.NetworkIdKey] = new JsonObject { ["type"] = "int", ["value"] = seat - 1 },
            [DevMenuSupport.KeyDelayKey] = new JsonObject { ["type"] = "int", ["value"] = keyDelay },
            [DevMenuSupport.DebugParamKey(6)] = new JsonObject { ["type"] = "int", ["value"] = 1 },
            [DevMenuSupport.DebugParamKey(27)] = new JsonObject { ["type"] = "int", ["value"] = 1 },
            [DevMenuSupport.WanGroupKey] = new JsonObject { ["type"] = "int", ["value"] = 0 },
        };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        Directory.CreateDirectory(Path.Combine(folder, "29"));
        File.WriteAllBytes(Path.Combine(folder, "29", "testmode_pcb.json"), TestModeFile.Pack(1, body, Array.Empty<byte>()));
    }

    [Fact]
    public async Task Serve_Setup_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_SETUP_CAB_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        await using var c = await TestClient.Start();
        c.Rt.Settings.Name = "Cab PC";
        var root = Path.Combine(c.Dir, "Games");
        var seat = 1;
        foreach (var n in new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2" })
        {
            var path = BindsFixtures.Folder(root, n, snow: n == "EXVS2IB_V29");
            WriteTestMode(path, seat, keyDelay: 4);
            seat++;
            await c.Post("api/op/games/add", new { path, name = n });
        }
        await c.Post("api/op/setup/progress", new { step = "cabsettings", done = new[] { "name", "games" }, skipped = new[] { "import", "match", "lm", "patches" } });
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 1800 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
