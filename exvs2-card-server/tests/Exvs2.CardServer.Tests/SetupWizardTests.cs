using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Setup as a step-by-step wizard: order, /setup/{n} addresses, step checks and saved progress.</summary>
public class SetupWizardTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Six_steps_in_order_and_controls_is_last_and_required()
    {
        var ids = SetupWizard.Steps.Select(s => s.Id).ToArray();
        Assert.Equal(new[] { "folder", "hook", "card", "match", "cabsettings", "controller" }, ids);
        var html = Asset("setup.html");
        var inPage = Regex.Matches(html, "<li class=\"step\" data-step=\"([a-z]+)\">").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(ids, inPage);   // every step is on the page, in the same order
        for (var i = 0; i < ids.Length; i++)
            Assert.Matches(new Regex($"data-step=\"{ids[i]}\"><h2>{i + 1}\\. "), html);
        Assert.Contains("1. Pick your game folder", html);
        Assert.Contains("2. Install the hook", html);
        Assert.Contains("3. Your card", html);
        Assert.Contains("4. Matchmaking server", html);
        Assert.Contains("5. Cab settings", html);
        Assert.Contains("6. Controls", html);
        Assert.Contains("Six quick steps", html);
        Assert.All(SetupWizard.Steps.Take(5), s => Assert.True(s.Optional));
        Assert.False(SetupWizard.Steps.Last().Optional);
        Assert.Equal("controller", SetupWizard.Steps.Last().Id);
        // removed steps live in Settings only
        foreach (var gone in new[] { "quick", "name", "import", "pictures", "lm", "patches", "games", "backups", "port", "region", "password", "review" })
            Assert.DoesNotContain($"data-step=\"{gone}\"", html);
    }

    [Theory]
    [InlineData("1", "folder")]
    [InlineData("2", "hook")]
    [InlineData("3", "card")]
    [InlineData("4", "match")]
    [InlineData("5", "cabsettings")]
    [InlineData("6", "controller")]
    [InlineData("HOOK", "hook")]
    [InlineData(" card ", "card")]
    // old 15-step addresses land on the step that took their place
    [InlineData("quick", "folder")]
    [InlineData("games", "folder")]
    [InlineData("name", "card")]
    [InlineData("import", "card")]
    [InlineData("pictures", "card")]
    [InlineData("tag", "cabsettings")]
    [InlineData("LM", "cabsettings")]
    [InlineData(" patches ", "cabsettings")]
    [InlineData("backups", "cabsettings")]
    [InlineData("port", "controller")]
    [InlineData("region", "controller")]
    [InlineData("password", "controller")]
    [InlineData("review", "controller")]
    [InlineData("0", null)]
    [InlineData("7", null)]
    [InlineData("15", null)]
    [InlineData("-1", null)]
    [InlineData("nope", null)]
    [InlineData("", null)]
    public void Step_addresses_resolve_by_number_or_id(string raw, string? want) => Assert.Equal(want, SetupWizard.Resolve(raw));

    [Fact]
    public void Progress_cleaning_rejects_unknown_steps_dedupes_and_saved_beats_skipped()
    {
        var p = SetupWizard.Clean(new SetupProgressEdit { Step = "5", Done = new() { "match", "card", "card" }, Skipped = new() { "folder", "match" } });
        Assert.Equal("cabsettings", p.Step);
        Assert.Equal(new[] { "card", "match" }, p.Done);   // in step order, once each
        Assert.Equal(new[] { "folder" }, p.Skipped);       // "match" was saved, so it isn't also skipped
        Assert.Throws<Exvs2.CardServer.Http.ApiException>(() => SetupWizard.Clean(new SetupProgressEdit { Step = "bogus" }));
        // hook can be skipped; Controls (the last step) can be saved but never skipped
        Assert.Equal(new[] { "hook" }, SetupWizard.Clean(new SetupProgressEdit { Done = new() { "hook" } }).Done);
        Assert.Equal(new[] { "hook" }, SetupWizard.Clean(new SetupProgressEdit { Skipped = new() { "hook" } }).Skipped);
        var ex = Assert.Throws<Exvs2.CardServer.Http.ApiException>(() => SetupWizard.Clean(new SetupProgressEdit { Skipped = new() { "controller" } }));
        Assert.Contains("can't be skipped", ex.Message);
        // a partial update keeps what it doesn't send
        var q = SetupWizard.Clean(new SetupProgressEdit { Step = "match" }, p);
        Assert.Equal(p.Done, q.Done); Assert.Equal(p.Skipped, q.Skipped); Assert.Equal("match", q.Step);
        // an older page still posting old ids: they count toward the step that replaced them, or are dropped
        var old = SetupWizard.Clean(new SetupProgressEdit { Step = "lm", Done = new() { "quick", "name", "import" }, Skipped = new() { "backups", "pictures" } });
        Assert.Equal("cabsettings", old.Step);
        Assert.Equal(new[] { "folder", "card" }, old.Done);
        Assert.Empty(old.Skipped);   // backups dropped; pictures → card, which is saved
    }

    [Fact]
    public void Older_progress_migrates_by_step_id_and_legacy_index()
    {
        // 15-step progress mid-way: saved old steps count toward the step that took them over, the rest are dropped.
        var mid = SetupWizard.Migrate(new SetupProgress { Step = "lm", Done = new() { "quick", "name", "import", "match" }, Skipped = new() { "pictures", "tag" } });
        Assert.Equal("hook", mid.Step);   // hook moved to step 2 and was never seen
        Assert.Equal(new[] { "folder", "card", "match" }, mid.Done);
        Assert.Empty(mid.Skipped);

        // never jumps past a new step the operator hasn't seen: no folder yet, so resume on step 1
        var onTag = SetupWizard.Migrate(new SetupProgress { Step = "tag", Done = new() { "name", "match" }, Skipped = new() { "import", "tag" } });
        Assert.Equal("folder", onTag.Step);
        Assert.Equal(new[] { "match" }, onTag.Done);
        Assert.Equal(new[] { "card" }, onTag.Skipped);

        // legacy 1-based index (the list before Quick start): 2 = import, 4 = match, 5 = tag
        var byIndex = SetupWizard.Migrate(new SetupProgress { Step = "5", Done = new() { "quick", "2", "4" }, Skipped = new() { "5" } });
        Assert.Equal("hook", byIndex.Step);   // mapped to cab settings, then clamped to the unseen hook step
        Assert.Equal(new[] { "folder", "card", "match" }, byIndex.Done);
        Assert.Empty(byIndex.Skipped);

        var review = SetupWizard.Migrate(new SetupProgress { Step = "review", Done = new() { "quick", "import", "match", "cabsettings", "controller", "backups" } });
        Assert.Equal("hook", review.Step);
        Assert.Equal(new[] { "folder", "card", "match", "cabsettings", "controller" }, review.Done);

        // idempotent, and scheme-2 progress is left exactly as it is
        var again = SetupWizard.Migrate(mid);
        Assert.Equal(mid.Step, again.Step); Assert.Equal(mid.Done, again.Done); Assert.Equal(mid.Skipped, again.Skipped);
        var cur = SetupWizard.Migrate(new SetupProgress { Step = "match", Done = new() { "folder" } });
        Assert.Equal("hook", cur.Step); Assert.Equal(new[] { "folder" }, cur.Done);
        var currentScheme = SetupWizard.Migrate(new SetupProgress { Step = "match", Done = new() { "folder" }, Scheme = SetupWizard.CurrentScheme });
        Assert.Equal("match", currentScheme.Step);
        Assert.Equal("", SetupWizard.Migrate(new SetupProgress { Step = "nowhere" }).Step);
        Assert.Null(SetupWizard.ResolveCurrent("tag"));
        Assert.Null(SetupWizard.ResolveCurrent("review"));
    }


    [Fact]
    public void Client_settings_load_migrates_older_progress()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-setup-mig-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "client.json"), "{\"setupProgress\":{\"step\":\"backups\",\"done\":[\"quick\",\"name\",\"games\"],\"skipped\":[\"import\",\"tag\"]}}");
            var s = ClientSettings.Load(dir);
            Assert.Equal("hook", s.SetupProgress.Step);   // backups → cab settings, but hook (now step 2) was never seen
            Assert.Equal(new[] { "folder" }, s.SetupProgress.Done);
            Assert.Equal(new[] { "card" }, s.SetupProgress.Skipped);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    static Dictionary<string, string> Check(string step, Dictionary<string, string?> f, bool tag = false, bool relay = false, int folders = 0) => SetupWizard.Validate(step, f, tag, relay, folders);

    [Fact]
    public void Each_step_checks_its_own_fields_with_a_friendly_message()
    {
        Assert.Equal("Pick your game folder first, or press Skip.", Check("folder", new())["qs-folders"]);
        Assert.Empty(Check("folder", new(), folders: 1));

        Assert.Empty(Check("card", new()));
        Assert.Contains("picpath", string.Join(" ", Check("card", new() { ["s-picpath"] = "/no/such/wwwroot" }).Keys));

        Assert.Empty(Check("match", new() { ["s-match"] = "", ["s-matchport"] = "28090" }));   // empty = offline is allowed
        Assert.Contains("s-plainhttp", Check("match", new() { ["s-match"] = "203.0.113.10", ["s-matchport"] = "28090", ["s-master"] = "https://203.0.113.10" }).Keys);
        Assert.Empty(Check("match", new() { ["s-match"] = "203.0.113.10", ["s-matchport"] = "28090", ["s-master"] = "https://203.0.113.10", ["s-plainhttp"] = "true" }));
        Assert.Empty(Check("match", new() { ["s-match"] = "192.168.1.10", ["s-matchport"] = "28090" }));   // LAN HTTP is not asked about
        Assert.Empty(Check("match", new() { ["s-match"] = "https://203.0.113.10:28443", ["s-matchport"] = "28443" }));
        Assert.Contains("s-plainhttp", Check("match", new() { ["s-master"] = "http://203.0.113.10" }).Keys);
        Assert.Contains("s-matchport", Check("match", new() { ["s-match"] = "203.0.113.10", ["s-matchport"] = "70000" }).Keys);
        Assert.Contains("s-match", Check("match", new() { ["s-match"] = "ftp://x y" }).Keys);
        Assert.Contains("s-master", Check("match", new() { ["s-master"] = "ftp://master" }).Keys);

        Assert.Empty(Check("cabsettings", new())); Assert.Empty(Check("controller", new()));
        Assert.Empty(Check("hook", new())); Assert.Empty(Check("hook", new() { ["hookmode"] = "pick" }));
        Assert.Contains("hookmode", Check("hook", new() { ["hookmode"] = "weird" }).Keys);

        // removed steps can't be checked any more (their settings are in Settings)
        foreach (var gone in new[] { "nope", "quick", "name", "lm", "games", "backups", "password", "review" })
            Assert.Throws<Exvs2.CardServer.Http.ApiException>(() => Check(gone, new()));
    }

    [Fact]
    public async Task Check_endpoint_answers_errors_without_echoing_values_or_saving()
    {
        await using var c = await TestClient.Start();
        var bad = await c.Post("api/op/setup/check", new { step = "match", fields = new Dictionary<string, string> { ["s-match"] = "ftp://x y", ["s-matchport"] = "99999" } });
        Assert.False(bad["ok"]!.GetValue<bool>());
        Assert.Equal("match", bad["step"]!.GetValue<string>());
        Assert.NotNull(bad["errors"]!["s-matchport"]);
        Assert.DoesNotContain("99999", bad.ToJsonString());
        var folder = await c.Post("api/op/setup/check", new { step = "folder", fields = new Dictionary<string, string>() });
        Assert.False(folder["ok"]!.GetValue<bool>());
        Assert.Equal("Pick your game folder first, or press Skip.", folder["errors"]!["qs-folders"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/setup/check", new { step = "tag" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/setup/check", new { step = "password" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/setup/check", new { step = "bogus" })).StatusCode);
    }

    [Fact]
    public async Task Check_endpoint_flags_public_plain_http_and_offers_https()
    {
        await using var c = await TestClient.Start();
        var r = await c.Post("api/op/setup/check", new { step = "match", fields = new Dictionary<string, string> { ["s-match"] = "203.0.113.10", ["s-matchport"] = "28090" } });
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.NotNull(r["errors"]!["s-plainhttp"]);
        Assert.True(r["plainHttp"]!.GetValue<bool>());
        Assert.Equal("https://203.0.113.10:28443/match", r["httpsUpgradeUrl"]!.GetValue<string>());
        var ok = await c.Post("api/op/setup/check", new { step = "match", fields = new Dictionary<string, string> { ["s-match"] = "203.0.113.10", ["s-matchport"] = "28090", ["s-plainhttp"] = "true" } });
        Assert.True(ok["ok"]!.GetValue<bool>(), ok.ToJsonString());
        Assert.Equal("https://203.0.113.10:28443/match", ok["httpsUpgradeUrl"]!.GetValue<string>());
        var https = await c.Post("api/op/setup/check", new { step = "match", fields = new Dictionary<string, string> { ["s-match"] = "https://203.0.113.10:28443", ["s-matchport"] = "28443" } });
        Assert.True(https["ok"]!.GetValue<bool>(), https.ToJsonString());
        Assert.False(https["plainHttp"]!.GetValue<bool>());
        Assert.True(https["httpsUpgradeUrl"] is null || https["httpsUpgradeUrl"]!.GetValue<string?>() is null);
    }

    [Fact]
    public async Task Progress_survives_a_reload_and_restart_and_Finish_clears_it()
    {
        await using var c = await TestClient.Start();
        var st = await c.Get("api/op/settings");
        Assert.Equal(6, st["setupSteps"]!.AsArray().Count);
        Assert.Equal("", st["setupProgress"]!["step"]!.GetValue<string>());

        await c.Post("api/op/setup/progress", new { step = "cabsettings", done = new[] { "folder", "match" }, skipped = new[] { "card" } });
        var after = await c.Get("api/op/settings");
        Assert.Equal("cabsettings", after["setupProgress"]!["step"]!.GetValue<string>());
        Assert.Equal(new[] { "folder", "match" }, after["setupProgress"]!["done"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(new[] { "card" }, after["setupProgress"]!["skipped"]!.AsArray().Select(x => x!.GetValue<string>()));
        // kept in client.json (step ids only), so a Client restart resumes there too
        var reloaded = ClientSettings.Load(c.Data);
        Assert.Equal("cabsettings", reloaded.SetupProgress.Step);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/setup/progress", new { step = "nowhere" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/setup/progress", new { skipped = new[] { "controller" } })).StatusCode);

        await c.Post("api/op/settings", new { completeSetup = true });
        var done = await c.Get("api/op/settings");
        Assert.True(done["setupComplete"]!.GetValue<bool>());
        Assert.Equal("", done["setupProgress"]!["step"]!.GetValue<string>());   // re-running Setup starts at step 1
        Assert.Empty(done["setupProgress"]!["done"]!.AsArray());
    }

    [Fact]
    public async Task Setup_step_addresses_serve_the_setup_page_and_bad_ones_go_back_to_setup()
    {
        await using var c = await TestClient.Start();
        foreach (var u in new[] { "setup/1", "setup/3", "setup/6", "setup/folder", "setup/card", "setup/hook", "setup/quick", "setup/pictures", "setup/cabsettings", "setup/controller", "setup/match", "setup/tag", "setup/lm", "setup/review" })
        {
            var r = await c.Http.GetAsync(u);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains("data-page=\"setup\"", await r.Content.ReadAsStringAsync());
        }
        foreach (var u in new[] { "setup/99", "setup/7", "setup/nope" })
        {
            var bad = await c.Http.GetAsync(u);
            Assert.Equal(HttpStatusCode.Redirect, bad.StatusCode);
            Assert.Equal("/setup", bad.Headers.Location!.OriginalString);
        }
    }

    [Fact]
    public void Page_has_progress_back_skip_next_finish_and_keeps_secrets_out_of_the_draft()
    {
        var html = Asset("setup.html"); var js = Asset("app.js");
        foreach (var id in new[] { "wizprog", "wizcount", "wizlist", "wizback", "wizskip", "wiznext", "finish", "skipall" }) Assert.Contains($"id=\"{id}\"", html);
        Assert.DoesNotContain("id=\"wizreview\"", html);
        Assert.Contains("history.pushState({ step: cur }, \"\", url)", js);
        Assert.Contains("window.addEventListener(\"popstate\"", js);
        Assert.Contains("api(\"/api/op/setup/check\"", js);
        Assert.Contains("api(\"/api/op/setup/progress\"", js);
        Assert.Contains("const SETUP_SECRET_IDS = [\"s-relaytoken\", \"s-lmcode\", \"s-pw\", \"s-pwconfirm\"];", js);
        Assert.Contains("SETUP_SECRET_IDS.includes(x.id) ? \"•\".repeat(x.value.length) : x.value", js);   // only the length leaves the page
        Assert.Contains("const plain = f => Object.fromEntries(Object.entries(f).filter(([k]) => !SETUP_SECRET_IDS.includes(k)));", js);
        Assert.Contains("d[id] = plain(fieldsOf(id))", js);   // the draft holds non-secret values only
        Assert.Contains(".wizlist{list-style:none", Asset("app.css"));
        Assert.Contains("@media (max-width:599px){.wiz label.inline.grow", Asset("app.css"));
        // Settings is unchanged by the wizard
        Assert.DoesNotContain("wiznext", Asset("settings.html"));
    }
    // [2026-11-21] Step 6 shows every patch by name, what it does, its kind and default; exe patches listed apart.
    [Fact]
    public void Step_6_patch_catalog_covers_every_hook_patch_in_plain_words()
    {
        var known = Exvs2.CardServer.Local.GameFiles.HookDllSettings.Known.Select(k => k.Key).ToArray();
        var cat = SetupWizard.HookPatches();
        Assert.Equal(known, cat.Select(p => p.Key));                          // the DLL's real list, same order, nothing invented
        Assert.All(cat, p => { Assert.Equal("hook", p.Kind); Assert.True(p.DefaultOn); Assert.False(string.IsNullOrWhiteSpace(p.Description)); Assert.Contains("closed", p.Needs); });
        Assert.Equal(new[] { "Pair partner: keep searching", "Free play: no game over screen", "Improved delay netcode" }, cat.Select(p => p.Name));
        Assert.Equal(new[] { "pairKeepSearching", "freePlayNoEnd", "dynamicInputDelay" }, cat.Select(p => p.Setting));   // = hookPatches keys
        var kd = SetupWizard.KeyDelay();
        Assert.Equal("Input latency (keyDelay, frames)", kd.Name); Assert.Equal(0, kd.Min); Assert.Equal(16, kd.Max);
        Assert.Contains("backed up automatically", SetupWizard.ExeNeeds); Assert.Contains("LM closed", SetupWizard.ExeNeeds);
    }

    [Fact]
    public async Task Step_6_patch_list_endpoint_lists_hook_patches_and_loaded_exe_patches_without_bytes()
    {
        await using var c = await TestClient.Start();
        var empty = await c.Get("api/op/setup/patches");
        Assert.Equal(3, empty["hook"]!.AsArray().Count);
        Assert.Empty(empty["exe"]!.AsArray());
        Assert.Contains("Free play never ends", empty["knownPatchPack"]!.ToJsonString());
        Assert.Equal("Input latency (keyDelay, frames)", empty["related"]![0]!["name"]!.GetValue<string>());

        var (_, _, _, json) = ExePatchFormatTests.MakePatch(name: "Listed (synthetic)");
        var src = Path.Combine(c.Dir, "listed.json"); File.WriteAllText(src, json);
        await c.Post("api/op/patches/import", new { path = src });
        var r = await c.Get("api/op/setup/patches");
        var exe = r["exe"]!.AsArray().Single()!;
        Assert.Equal("Listed (synthetic)", exe["name"]!.GetValue<string>());
        Assert.Equal("Synthetic test patch.", exe["description"]!.GetValue<string>());
        Assert.Contains("LM closed", exe["needs"]!.GetValue<string>());
        var text = r.ToJsonString();
        Assert.DoesNotContain("originalSha256", text); Assert.DoesNotContain("edits", text); Assert.DoesNotContain(c.Dir.Replace("\\", "\\\\"), text);
    }

    [Fact]
    public void Hook_step_names_each_patch_and_explains_all_pick_and_none()
    {
        var html = Asset("setup.html"); var js = Asset("app.js");
        var at = html.IndexOf("data-step=\"hook\"", StringComparison.Ordinal);
        var step = html[at..html.IndexOf("</ol>", at, StringComparison.Ordinal)];
        foreach (var (name, plain) in SetupWizard.HookPlain.Values) { Assert.Contains($"<b>{name}</b>", step); Assert.Contains(plain.Replace("'", "&#39;").Replace("&#39;", "'"), step); }
        Assert.Equal(2, Regex.Matches(step, "Hook DLL · no exe change").Count);   // [2026-12-02] + the locked netcode row:
        Assert.Equal(2, Regex.Matches(step, "Default: on").Count);
        Assert.Contains("id=\"s-hk-DynamicInputDelay\" checked disabled", step);
        Assert.Contains("Same for every player", step); Assert.Contains("Always on", step);
        Assert.DoesNotContain("Network overlay", step);
        Assert.DoesNotContain("Ctrl+Shift+F10", step);
        Assert.DoesNotContain("XBoost", step);
        Assert.Contains("id=\"s-exepatches\"", step); Assert.Contains("Not applied by Setup", step);
        Assert.Contains("The original exe is backed up automatically first", step);
        Assert.Contains("the game exe is never changed", step);
        Assert.Contains("id=\"s-hookinstall\"", step);
        Assert.Contains("id=\"s-hookopts\"", step);
        Assert.Contains("<details class=\"adv\" id=\"s-hookpatches\"><summary>Patches (all on by default)</summary>", step);
        Assert.Contains("api(\"/api/op/setup/patches\")", js);
        Assert.Contains("All on: these ${names.length} patches go into each game folder you add: ${names.join(\", \")}.", js);
        Assert.Contains("Pick patches: tick the ones you want.", js);
        Assert.Contains("No patches: the hook still goes in (online play needs it)", js);
        Assert.Contains("Close the cab and LM first", js);
        // the hook always installs; "none" only turns the optional patches off
        Assert.Contains("const hp = { install: true, pairKeepSearching: mode !== \"none\" && sw(\"PairKeepSearching\")", js);
        Assert.Contains("api(\"/api/op/setup/hook/install\", {})", js);
    }

    [Fact]
    public void Operator_password_is_in_settings_only_with_confirm_and_show_hide()
    {
        var setup = Asset("setup.html");
        Assert.DoesNotContain("id=\"s-pw\"", setup);   // [2026-12-03] Settings only; Setup has a good default (no password, this PC only)
        var settings = Asset("settings.html");
        Assert.Contains("id=\"newpwconfirm\"", settings);
        Assert.Contains("Confirm password", settings);
        Assert.Contains("data-pw=\"curpw\"", settings);
        Assert.Contains("data-pw=\"newpw\"", settings);
        Assert.Contains("data-pw=\"newpwconfirm\"", settings);
        var js = Asset("app.js");
        Assert.Contains("The password and confirmation don't match.", js);
        Assert.Contains("if (np !== nc)", js);
        Assert.Contains(".pw-reveal", js);
        Assert.Contains("Hide password", js);
        Assert.Contains("Show password", js);
        Assert.Contains("if ($(\"#newpwconfirm\")) $(\"#newpwconfirm\").value = \"\"", js);
        Assert.Contains(".pwbox", Asset("app.css"));
    }

    [Fact]
    public async Task Hook_step_reports_each_folder_and_installs_with_one_press()
    {
        await using var c = await TestClient.Start();
        var none = await c.Get("api/op/setup/hook");
        Assert.False(none["ready"]!.GetValue<bool>());
        Assert.Empty(none["folders"]!.AsArray());
        var st = (await c.PostRaw("api/op/setup/hook/install", new { })).StatusCode;   // no folder yet (or no shipped hook): refused, nothing written
        Assert.True(st is HttpStatusCode.BadRequest or HttpStatusCode.Conflict, st.ToString());
    }
}

