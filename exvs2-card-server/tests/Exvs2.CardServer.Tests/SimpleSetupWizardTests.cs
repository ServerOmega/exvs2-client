using System.Text;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Local.Input;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Six-step Setup (game folder → hook → card → matchmaking → cab settings → controls), controller
/// hotplug on Controls, and the two Controls bugs: a listed pad that couldn't be picked, and the lagging cab highlight.</summary>
public class SimpleSetupWizardTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static string Step(string html, string id)
    {
        var m = Regex.Match(html, $"<li class=\"step\" data-step=\"{id}\">.*?(?=<li class=\"step\" data-step=|</ol>)", RegexOptions.Singleline);
        Assert.True(m.Success, id);
        return m.Value;
    }

    // ---------- step 1: the folder pick sets up the cab and the stand-in LM ----------
    [Fact]
    public void Folder_step_is_one_pick_with_no_address_typing_and_lm_choices_only_in_settings()
    {
        var html = Asset("setup.html"); var js = Asset("app.js");
        var step = Step(html, "folder");
        Assert.Contains("id=\"qs-browse\"", step);
        Assert.Contains("Browse for the game folder", step);
        Assert.Contains("id=\"qs-ready\"", step);
        Assert.Contains("<details class=\"adv\" id=\"qs-advanced\"><summary>Details</summary>", step);   // address plan only under Details
        Assert.Contains("Who plays on this setup?", step);   // the one question is always shown
        Assert.Contains("The Client does the rest", step);
        Assert.Contains("backed up first", step);
        Assert.DoesNotContain("id=\"s-lanip\"", html);
        Assert.DoesNotContain("name=\"lmmode\"", html);
        // picking a folder runs the Quick start apply at once (no extra confirm), and Next applies a ticked folder
        Assert.Contains("if (p && p !== before) { addPath(p, \"Picked here\"); pathInp.value = \"\"; await run(); }", js);
        Assert.Contains("window.exvs2QuickStart = { pending: () => ticked().length > 0, run,", js);
        Assert.Contains("if (q?.pending()) {", js);
        Assert.Contains("api(\"/api/op/lm/quick/apply\", { paths: ticked(), mode: mode(), applyFirewall: !!fw?.checked, confirmDhcp: !!dhcp?.checked })", js);
        var qs = js[js.IndexOf("function mountQuickStart()", StringComparison.Ordinal)..];
        qs = qs[..qs.IndexOf("\n}\n", StringComparison.Ordinal)];
        Assert.DoesNotContain("confirm(", qs);
        Assert.DoesNotContain("Continue Setup", qs);
        // never hardcodes an address
        Assert.DoesNotMatch(new Regex(@"""\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}"""), qs);
    }

    // ---------- step 1: detected folders start unticked; Browse / typed paths stay ticked ----------
    [Fact]
    public void Detected_folders_start_unticked_and_the_apply_button_needs_a_tick()
    {
        var js = Asset("app.js");
        var qs = js[js.IndexOf("function mountQuickStart()", StringComparison.Ordinal)..];
        qs = qs[..qs.IndexOf("\n}\n", StringComparison.Ordinal)];
        // auto-detected folders on this PC start unticked so the player picks theirs
        Assert.Contains("map(f => ({ ...f, ticked: false }))", qs);
        Assert.DoesNotContain("Untick any you don't want", qs);
        Assert.Contains("Tick at least one game folder.", qs);
        Assert.Contains("Tick the ones you want, then press Set up these game folders.", qs);
        // the Set up button is disabled when nothing is ticked
        Assert.Contains("if (!n) apply.disabled = true;", qs);
        Assert.Contains("if (!ticked().length) { say(\"Tick at least one game folder.\"); return false; }", qs);
        // a folder the player adds with Browse or Add this path starts ticked
        Assert.Contains("folders.push({ path, name, reason: reason || \"Added here\", listed: false, ticked: true });", qs);
        Assert.Contains("if (folders.some(f => sameP(f.path, path))) { const f = folders.find(x => sameP(x.path, path)); f.ticked = true; renderFolders(); return true; }", qs);
    }

    // ---------- step 3: new card or import; pictures optional ----------
    [Fact]
    public void Card_step_offers_new_or_import_and_pictures_are_optional()
    {
        var html = Asset("setup.html"); var js = Asset("app.js");
        var step = Step(html, "card");
        Assert.Contains("name=\"cardmode\" value=\"new\" checked", step);
        Assert.Contains("name=\"cardmode\" value=\"import\"", step);
        Assert.Contains("id=\"s-cardname\"", step);
        Assert.Contains("placeholder=\"Optional\"", step);
        Assert.Contains("Leave this blank if you want to name it later.", step);
        Assert.True(SetupWizard.Validate("card", new Dictionary<string, string?> { ["s-cardname"] = "Nice Nature" }, true, true, 1).Count == 0);
        Assert.True(SetupWizard.Validate("card", new Dictionary<string, string?> { ["s-cardname"] = "" }, true, true, 1).Count == 0);
        Assert.True(SetupWizard.Validate("card", new Dictionary<string, string?> { ["s-cardname"] = new string('x', 13) }, true, true, 1).ContainsKey("s-cardname"));
        Assert.Equal("That name is too long. Use 12 characters or fewer.", SetupWizard.Validate("card", new Dictionary<string, string?> { ["s-cardname"] = new string('x', 13) }, true, true, 1)["s-cardname"]);
        Assert.True(SetupWizard.Validate("card", new Dictionary<string, string?> { ["s-cardname"] = "John😀" }, true, true, 1).ContainsKey("s-cardname"));
        Assert.Contains("id=\"s-cardimport\" hidden", step);
        Assert.Contains("id=\"imppreview\"", step);
        // pictures stay visible on New card: the section is after the hidden import panel, not inside it
        Assert.Contains("<section class=\"picbox\" id=\"s-picbox\">", step);
        Assert.Contains("Import pictures from Server Infinite", step);
        Assert.Contains("id=\"s-picimport\">Import pictures</button>", step);
        Assert.DoesNotContain("<details class=\"adv\" id=\"s-picbox\">", step);
        Assert.Matches(new Regex(@"id=""s-cardimport"" hidden>[\s\S]*</div>\s*<section class=""picbox"" id=""s-picbox"">"), step);
        Assert.Contains("Press Preview, then Import. Or pick New card.", js);
        Assert.Contains("api(\"/api/op/images/import/preview\"", js);
        // the card list never shows a card's access code or id
        var draw = js[js.IndexOf("const drawCards = async", StringComparison.Ordinal)..];
        draw = draw[..draw.IndexOf("\n  };", StringComparison.Ordinal)];
        Assert.Contains("text: c.masked ? \"Has a card.", draw);   // only whether a card is there, never its masked code
        Assert.DoesNotContain("text: c.masked }", draw);
        Assert.DoesNotContain("accessCode", draw);
        Assert.Contains(".cardpick{", Asset("app.css"));
        Assert.Contains(".picbox{", Asset("app.css"));
    }

    // ---------- step 4: matchmaking server, HTTPS first ----------
    [Fact]
    public void Match_step_keeps_the_master_list_and_https_first()
    {
        var html = Asset("setup.html"); var js = Asset("app.js");
        var step = Step(html, "match");
        Assert.Contains("id=\"s-master\"", step);
        Assert.Contains("id=\"s-match\"", step);
        Assert.Contains("id=\"s-plainhttpbox\"", step);
        Assert.Contains("if (r.preferredMatchUrl) {", js);
        // HTTPS is automatic: Next picks it when the server answers, so no "Use HTTPS" button; plain HTTP is one checkbox
        Assert.DoesNotContain("id=\"s-usehttps\"", step);
        Assert.Contains("id=\"s-plainhttp\"", step);
        Assert.Contains("plainHttp: !!$(\"#s-plainhttp\")?.checked", js);
    }

    // ---------- step 2: hook ----------
    [Fact]
    public void Hook_folder_states_have_one_plain_line_each()
    {
        var ready = SetupHookStep.Classify("Cab 1", true, "aa", "AA", true, false, null);
        Assert.Equal("ready", ready.State);
        Assert.Equal("test", SetupHookStep.Classify("Cab 1", true, "bb", "aa", false, true, null).State);   // a listed dev hook is kept
        Assert.Equal("old", SetupHookStep.Classify("Cab 1", true, "bb", "aa", true, false, null).State);
        var other = SetupHookStep.Classify("Cab 1", true, "bb", "aa", false, false, null);
        Assert.Equal("other", other.State);
        Assert.Contains("backed up first", other.Text);
        var missing = SetupHookStep.Classify("Cab 2", true, null, "aa", false, false, "exvs2.exe");
        Assert.Equal("missing", missing.State);
        Assert.True(missing.Running);
        Assert.Contains("Close this cab", missing.Text);   // a running cab is never touched: the line says to close it
        Assert.Equal("gone", SetupHookStep.Classify("Cab 3", false, null, "aa", false, false, null).State);
        foreach (var f in new[] { ready, other, missing })
        {
            Assert.DoesNotContain("\n", f.Text);
            Assert.DoesNotContain("aa", f.Text.ToLowerInvariant().Replace("already", ""));   // no hashes in the text
        }
    }

    [Fact]
    public void Hook_summary_is_one_line()
    {
        var r = SetupHookStep.Classify("Cab 1", true, "aa", "aa", true, false, null);
        var m = SetupHookStep.Classify("Cab 2", true, null, "aa", false, false, null);
        var t = SetupHookStep.Classify("Cab 3", true, "cc", "aa", false, true, null);
        Assert.Equal("The hook is installed. You're ready for online play.", SetupHookStep.Summarize(true, new[] { r }));
        Assert.Equal("The hook is installed in all 2 cabs. You're ready for online play.", SetupHookStep.Summarize(true, new[] { r, t }));
        Assert.Equal("1 of 2 cabs still need the hook. Press Install the hook.", SetupHookStep.Summarize(true, new[] { r, m }));
        Assert.Equal("The hook isn't installed yet. Press Install the hook.", SetupHookStep.Summarize(true, new[] { m }));
        Assert.Equal("Add your game folder first (step 1).", SetupHookStep.Summarize(true, Array.Empty<SetupHookStep.FolderHook>()));
        Assert.Contains("reinstall the Client", SetupHookStep.Summarize(false, new[] { r }));
    }

    [Fact]
    public async Task Hook_endpoint_lists_added_folders()
    {
        await using var c = await TestClient.Start();
        var game = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = game, name = "V29" });
        var v = await c.Get("api/op/setup/hook");
        var f = v["folders"]!.AsArray().Single()!;
        Assert.Equal("V29", f["name"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(f["text"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(v["summary"]!.GetValue<string>()));
        Assert.DoesNotContain(game.Replace("\\", "\\\\"), v.ToJsonString());   // no paths on the hook page
    }

    [Fact]
    public void Controls_is_the_last_step_with_finish_and_no_skip()
    {
        var js = Asset("app.js");
        Assert.Contains("const isLast = id === last();", js);
        Assert.Contains("$(\"#wizskip\").hidden = isLast || !(s.setupSteps[cur]?.optional);", js);
        Assert.Contains("$(\"#wiznext\").hidden = isLast; $(\"#finish\").hidden = !isLast;", js);
        Assert.Contains("The hook isn't installed in every game folder yet, so online play won't work there. Finish anyway?", js);
        // the client maps old 15-step progress the same way the server does
        Assert.Contains("const SETUP_RETIRED = { quick: \"folder\", games: \"folder\", name: \"card\", import: \"card\", pictures: \"card\", tag: \"cabsettings\", lm: \"cabsettings\", patches: \"cabsettings\", backups: \"cabsettings\", port: \"controller\", region: \"controller\", password: \"controller\", review: \"controller\" };", js);
        foreach (var (old, now) in SetupWizard.Retired) Assert.Contains($"{old}: \"{now}\"", js);
        foreach (var (old, now) in SetupWizard.RetiredProgress) Assert.Contains($"{old}: \"{now}\"", js[js.IndexOf("SETUP_RETIRED_PROGRESS", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("drawReview", js);
    }

    [Fact]
    public void Hook_step_next_has_a_save_handler_and_a_missing_handler_never_blocks_setup()
    {
        var js = Asset("app.js");
        var html = Asset("setup.html");
        Assert.Contains("<li class=\"step\" data-step=\"hook\">", html);
        Assert.Contains("<h2>2. Install the hook</h2>", html);
        // Next on hook used to throw "save[id] is not a function" after hook moved from last to step 2.
        var saveBlock = js[js.IndexOf("const save = {", StringComparison.Ordinal)..];
        saveBlock = saveBlock[..saveBlock.IndexOf("\n  };", StringComparison.Ordinal)];
        Assert.Contains("hook: async () =>", saveBlock);
        Assert.Contains("Install the hook first, or press Skip.", saveBlock);
        Assert.Contains("The hook is in every game folder.", saveBlock);
        Assert.Contains("You can install the hook later in Settings.", saveBlock);
        Assert.Contains("typeof save[id] !== \"function\"", js);
        Assert.Contains("hook: \"on Hook settings.\"", js);
        // folder and card still use their own Next paths, so they do not need a save handler
        Assert.DoesNotContain("folder: async", saveBlock);
        Assert.DoesNotContain("card: async", saveBlock);
    }

    // ---------- hotplug ----------
    private sealed class PlugPads : IPadSource
    {
        public List<PadDevice> Pads = new();
        public int Probes;
        public bool Throw;
        public bool Available => true;
        public IReadOnlyList<PadDevice> List() => Pads.ToList();
        public IReadOnlyList<PadState> States() => Array.Empty<PadState>();
        public string Probe() { Probes++; if (Throw) throw new InvalidOperationException("driver"); return string.Join(",", Pads.Select(p => p.Key)); }
    }

    static PadDevice Pad(string key, string name) => new(key, name, key.StartsWith('x') ? "xinput" : "directinput", 0, 12, 2, true);

    [Fact]
    public void Pad_watch_bumps_the_revision_on_plug_and_unplug_and_probes_at_most_once_a_second()
    {
        var src = new PlugPads();
        var now = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
        var w = new PadWatch(src, () => now);
        Assert.Equal(0, w.Check());          // first look only sets the baseline
        src.Pads.Add(Pad("x0", "Controller (XBOX 360 For Windows)"));
        Assert.Equal(0, w.Check());          // within the second: no new probe
        Assert.Equal(1, src.Probes);
        now = now.AddSeconds(1.1);
        Assert.Equal(1, w.Check());          // plugged in
        now = now.AddSeconds(1.1);
        Assert.Equal(1, w.Check());          // nothing changed
        src.Pads.Clear();
        now = now.AddSeconds(1.1);
        Assert.Equal(2, w.Check());          // unplugged
        src.Throw = true;
        now = now.AddSeconds(1.1);
        Assert.Equal(2, w.Check());          // a driver hiccup is not a change and never throws
    }

    [Fact]
    public async Task Pad_state_poll_carries_the_list_revision()
    {
        await using var c = await TestClient.Start();
        var src = new PlugPads();
        c.Rt.Pads = src;
        var a = await c.Get("api/op/pads/state");
        var rev0 = a["listRev"]!.GetValue<long>();
        src.Pads.Add(Pad("d1", "Razer Panthera PS4"));
        await Task.Delay(1100);
        var b = await c.Get("api/op/pads/state");
        Assert.Equal(rev0 + 1, b["listRev"]!.GetValue<long>());
        var l = await c.Get("api/op/pads");
        Assert.Equal(rev0 + 1, l["listRev"]!.GetValue<long>());
    }

    [Fact]
    public void Controls_page_reloads_the_pad_list_on_plug_and_says_so()
    {
        var js = Asset("binds.js");
        Assert.Contains("st.listRev", js);
        Assert.Contains("Controller connected: ", js);
        Assert.Contains("Controller disconnected: ", js);
        Assert.Contains("gamepadconnected", js);    // browser fallback where the server can't list pads
        Assert.Contains("padsSeq", js);             // an older pad list never replaces a newer one
        Assert.Contains(".padtoast{", Asset("binds.css"));
    }

    // ---------- bug: a listed pad couldn't be picked while another was saved ----------
    [Fact]
    public void Picking_a_listed_pad_keeps_it_highlighted_until_saved()
    {
        var js = Asset("binds.js");
        Assert.Contains("ed.padKey", js);
        // a pad that can't be used says why and offers to move it here, instead of a dead button
        Assert.Contains("is used by ${usedBy}.", js);
        Assert.Contains("Use it here instead", js);
        Assert.Contains("function takePadHere", js);
        Assert.Contains("takePadFrom", js);
        Assert.Contains("editsByCab", js);
        Assert.Contains("markPick", js);
        Assert.Contains("refreshConflicts", js);
        Assert.Contains("#padwhy", Asset("binds.css"));
        Assert.DoesNotMatch(new Regex(@"padchoice[^\n]*disabled\s*=\s*true"), js);
    }

    // ---------- bug: the cab highlight lagged ----------
    [Fact]
    public void Cab_highlight_moves_at_once_and_stale_loads_are_ignored()
    {
        var js = Asset("binds.js");
        Assert.Contains("cabPicks", js);
        Assert.Contains("loadSeq", js);
        Assert.Contains("statusSeq", js);
    }
}
