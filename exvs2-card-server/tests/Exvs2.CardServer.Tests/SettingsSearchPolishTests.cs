using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] Settings search polish: every labeled setting is searchable (all locales, every tab, every per-cab
/// setting), synonyms and typos work, results open the right tab or Cabs section through one helper, and the search UI text
/// is translated. Matching rules run in Node when it is installed (like the rest of the Settings search tests).</summary>
public sealed class SettingsSearchPolishTests
{
    static string Asset(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    /// <summary>Runs a Node script next to settings-search.js plus any extra files; returns stdout (fails the test on a crash).</summary>
    static string? RunNode(string harness, Dictionary<string, string>? files = null)
    {
        var node = FindNode();
        if (node is null) return null;   // no Node on this machine
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-ssearch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), harness);
            File.WriteAllBytes(Path.Combine(dir, "settings-search.js"), ClientWeb.Asset("settings-search.js")!);
            foreach (var (n, c) in files ?? new()) File.WriteAllText(Path.Combine(dir, n), c);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js")); psi.ArgumentList.Add(Path.Combine(dir, "settings-search.js")); psi.ArgumentList.Add(dir);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(60000));
            Assert.True(p.ExitCode == 0, e);
            return o;
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static string Plain(string html) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " ").Trim();

    const string RulesHarness = """
        const c = require(process.argv[2]);
        let bad = 0;
        const t = (ok, name) => { if (!ok) { bad++; console.log("FAIL " + name); } };
        const m = (text, q, want, tier) => t(c.matches(text, q, tier) === want, JSON.stringify([text, q, tier || 1, want]));
        // case and accents, both ways
        m("Cab resolution", "RESOLUTION", true);
        m("Configuración del idioma", "CONFIGURACION", true);
        m("Configuracion del idioma", "configuración", true);
        m("Résolution", "resolution", true);
        m("Ajustes de pantalla", "Pantalla", true);
        // whole words first, word starts second, typos last
        m("Cab resolution", "resol", false); m("Cab resolution", "resol", true, 2);
        t(c.best(["Cab resolution"], "resolution") === 1, "best whole");
        t(c.best(["Cab resolution"], "resol") === 2, "best prefix");
        t(c.best(["Cab resolution"], "resoltuion") === 3, "best typo");
        t(c.best(["Cab resolution"], "qqqqqq") === 0, "best none");
        m("padding", "pad", false); t(c.best(["padding"], "pad") === 2, "pad is a word start of padding");
        // a typo keeps the first letter, so unrelated words do not turn up as close matches
        m("round about", "sound", false, 3);
        // plurals and every word
        m("Discovery port", "ports", true); m("Open router ports", "port", true);
        m("Start LM when the Client starts", "lm start", true); m("Start LM when the Client starts", "lm update", false);
        // filler words do not count
        m("Ping overlay", "the ping", true);
        // Japanese and Chinese have no spaces; Korean words carry particles
        m("解像度とフレーム制限", "解像度", true); m("フレーム制限", "制限", true); m("ポートを開く", "ポート", true);
        m("解析度與影格上限", "影格", true);
        m("해상도를 선택", "해상도", true); m("포트 번호", "포트", true);
        // synonyms players really type
        const syn = [
          ["Frame limit (60 fps)", "framerate"], ["Frame limit (60 fps)", "frame rate"], ["VSync on", "v-sync"], ["VSync on", "vertical sync"],
          ["Display mode", "fullscreen"], ["Display mode", "windowed"], ["Display mode", "borderless"], ["Resolution", "1080p"],
          ["Input delay", "input lag"], ["Input delay", "lag"], ["In-game ping overlay", "latency"],
          ["Gamepad play", "controller"], ["Emulated XInput", "controller"], ["Keyboard", "pad"],
          ["Open router ports for my cabs automatically", "firewall"], ["Open router ports for my cabs automatically", "nat"],
          ["Open router ports for my cabs automatically", "port forwarding"], ["Cabs", "game folders"],
          ["Look", "dark mode"], ["Look", "skin"], ["Language", "idioma"], ["Language", "english"],
          ["Stand-in LM", "live monitor"], ["Updates", "upgrade"], ["Show my status in Discord (Rich Presence)", "discord"],
          ["Private key", "register"], ["Seat (TERMINAL No.)", "seat"], ["Back up my configs", "restore"],
          ["Start the Client when Windows starts", "startup"], ["Card", "access code"],
        ];
        for (const [text, q] of syn) m(text, q, true);
        // and the ones that must stay apart
        m("Emulated XInput", "input", false); m("Cab resolution", "display mode", false);
        // two-word synonyms count as one search word
        t(c.tokens("input lag").length === 1, "input lag is one token");
        t(c.tokens("frame rate").length === 1, "frame rate is one token");
        // arrows move through the results and stop at both ends
        t(c.step(-1, 3, "ArrowDown") === 0, "down from none"); t(c.step(0, 3, "ArrowUp") === 0, "up at top");
        t(c.step(2, 3, "ArrowDown") === 2, "down at end"); t(c.step(0, 0, "ArrowDown") === -1, "no results");
        console.log("bad=" + bad);
        """;

    [Fact]
    public void Matching_rules_cover_accents_typos_word_starts_cjk_and_player_synonyms()
    {
        var o = RunNode(RulesHarness);
        if (o is null) return;
        Assert.Contains("bad=0", o);
    }

    // Every string in every locale table can be found by typing that same text. The tables hold the text of every label,
    // heading, hint and button on every page, so this is the "a labeled setting is never unsearchable" guard.
    const string SelfHarness = """
        const fs = require("fs");
        const c = require(process.argv[2]);
        let total = 0; const bad = [];
        for (const f of fs.readdirSync(process.argv[3]).filter(n => n.startsWith("t-"))) {
          const t = JSON.parse(fs.readFileSync(process.argv[3] + "/" + f, "utf8"));
          for (const v of Object.values(t)) {
            if (v.length < 2 || v.length > 200) continue;
            total++;
            if (!c.matches(v, v) && !c.matches(v, v, 2)) bad.push(f + ": " + v);
          }
        }
        console.log("total=" + total + " bad=" + bad.length);
        for (const b of bad.slice(0, 20)) console.log(b);
        """;

    [Fact]
    public void Every_translated_string_is_found_by_its_own_text_in_every_locale()
    {
        var files = new Dictionary<string, string>();
        foreach (var loc in ClientI18n.Locales) files["t-" + loc + ".json"] = Asset($"i18n.{loc}.json");
        var o = RunNode(SelfHarness, files);
        if (o is null) return;
        Assert.Contains("bad=0", o);
        Assert.DoesNotContain("total=0 ", o);
    }

    // Each query has to land on a real label from the pages (read out of the page sources, not a copy of them).
    static List<string> Corpus()
    {
        var rows = new List<string>();
        foreach (var page in new[] { "settings.html", "binds.html", "cabs.html", "updates.html", "logs.html" })
        {
            var html = ClientWeb.Asset(page) is { } b ? Encoding.UTF8.GetString(b) : "";
            foreach (Match m in Regex.Matches(html, @"<(label|h2|h3|h4|summary|legend|button)\b[^>]*>(.*?)</\1>", RegexOptions.Singleline))
            {
                var s = Plain(m.Groups[2].Value);
                if (s.Length >= 3) rows.Add(s);
            }
        }
        return rows;
    }

    const string QueryHarness = """
        const fs = require("fs");
        const c = require(process.argv[2]);
        const corpus = JSON.parse(fs.readFileSync(process.argv[3] + "/corpus.json", "utf8"));
        for (const r of c.CAB_SETTINGS) corpus.push(r.slice(2).join(" ") + " Cabs Cab settings " + r[0] + " " + r[1]);
        const rows = corpus.map(x => c.norm(x));
        let bad = 0;
        const must = (q, tier) => { if (!rows.some(r => c.best([r], q) > 0 && c.best([r], q) <= tier)) { bad++; console.log("NOTHING for " + JSON.stringify(q)); } };
        const words = ["fps", "framerate", "frame rate", "vsync", "v-sync", "resolution", "res", "fullscreen", "windowed", "ping", "delay", "input lag",
          "latency", "controller", "pad", "gamepad", "keyboard", "port", "ports", "upnp", "ipv6", "language", "theme", "dark mode", "card", "key", "lm",
          "update", "updates", "game folders", "firewall", "nat", "stutter", "xbox", "seat", "discord", "backup", "password", "hook", "log", "server",
          "network", "wifi", "router", "port forwarding", "notification", "animation", "skin", "startup", "minimize", "access code"];
        for (const q of words) must(q, 1);
        // typos still land on the right thing
        for (const q of ["resoltuion", "controler", "framerat", "latancy", "langauge", "keybord", "passwrod", "notifcation"]) must(q, 3);
        // the empty-results case really is empty
        t = rows.some(r => c.best([r], "zzzqqqxx") > 0);
        if (t) { bad++; console.log("nonsense found something"); }
        console.log("bad=" + bad);
        """;

    [Fact]
    public void Words_players_type_find_a_setting_in_the_page_sources_and_cab_list()
    {
        var o = RunNode(QueryHarness, new() { ["corpus.json"] = JsonSerializer.Serialize(Corpus()) });
        if (o is null) return;
        Assert.Contains("bad=0", o);
    }

    [Fact]
    public void Every_label_on_the_Settings_page_sits_inside_a_tab_so_the_search_can_name_it()
    {
        var html = Asset("settings.html");
        var main = html[html.IndexOf("<main>", StringComparison.Ordinal)..];
        // Walk the section nesting: a label or heading outside any data-stab section would be searchable but
        // would show up under no tab. The Save row and dialogs are not settings.
        var tokens = Regex.Matches(main, @"<section\b[^>]*>|</section>|<dialog\b|</dialog>|<label\b|<h2\b|<h3\b|<summary\b|<div class=""row end"" id=""saverow""");
        int depth = 0, stab = 0, dialog = 0; var loose = new List<string>();
        foreach (Match m in tokens)
        {
            var v = m.Value;
            if (v.StartsWith("<section")) { depth++; if (v.Contains("data-stab=")) stab++; }
            else if (v == "</section>") { depth--; }
            else if (v.StartsWith("<dialog")) dialog++;
            else if (v == "</dialog>") dialog--;
            else if (v.Contains("saverow")) break;
            else if (stab == 0 && dialog == 0) loose.Add(main.Substring(m.Index, Math.Min(60, main.Length - m.Index)));
            if (v == "</section>" && depth == 0) stab = 0;
        }
        Assert.True(loose.Count == 0, "labels outside any Settings tab: " + string.Join(" | ", loose));
        // every tab the search can name has a section
        var tabsJs = Asset("settings-tabs.js");
        foreach (Match t in Regex.Matches(html, @"data-stab=""([a-z]+)"""))
            Assert.Contains("\"" + t.Groups[1].Value + "\"", tabsJs);
    }

    [Fact]
    public void The_cab_settings_list_matches_the_cab_settings_window()
    {
        var o = RunNode("""
            const c = require(process.argv[2]);
            console.log(JSON.stringify(c.CAB_SETTINGS));
            """);
        if (o is null) return;
        var reg = JsonSerializer.Deserialize<string[][]>(o)!;
        var labels = reg.Select(r => r[2]).ToHashSet();
        var groups = reg.Select(r => r[1]).Where(g => g.Length > 0).ToHashSet();
        var app = Asset("app.js");
        var from = app.IndexOf("const playKids = [", StringComparison.Ordinal);
        var to = app.IndexOf("// [2026-11-19] Rename in place", from, StringComparison.Ordinal);
        Assert.True(from > 0 && to > from);
        var src = app[from..to];
        var found = new List<string>();
        foreach (var re in new[] { @"\bfield\(""([^""]+)""", @"\bsw\(\w+, ""([^""]+)""", @"\bgroup\(""([^""]+)""", @"cs-sect"", text: ""([^""]+)""", @"class: ""check"" \}, \w+, ""([^""]+)""" })
            foreach (Match m in Regex.Matches(src, re)) if (!m.Groups[1].Value.EndsWith(' ')) found.Add(m.Groups[1].Value);   // "Change " + n + ... is built at run time
        Assert.True(found.Count > 20, "found " + found.Count + " cab setting labels in app.js");
        var missing = found.Where(f => !labels.Contains(f) && !groups.Contains(f)).Distinct().ToList();
        Assert.True(missing.Count == 0, "cab settings that the search does not list: " + string.Join(" | ", missing));
        // and nothing in the list is a setting that no longer exists
        var gone = reg.Select(r => r[2]).Where(l => !app.Contains("\"" + l + "\"")).ToList();
        Assert.True(gone.Count == 0, "search lists cab settings that are not in the window: " + string.Join(" | ", gone));
        // every entry is plain translatable text
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!.Values.ToHashSet();
        var untranslated = reg.SelectMany(r => new[] { r[1], r[2], r[3] }).Where(s => s.Length > 0 && !en.Contains(s)).Distinct().ToList();
        Assert.True(untranslated.Count == 0, "not in the translation tables: " + string.Join(" | ", untranslated));
    }

    static readonly string[] UiText =
    {
        "Search settings", "Clear search", "Clear search (Esc)", "No settings match", "1 setting matches", "{0} settings match",
        "1 close match", "{0} close matches", "Opens the {0} tab.", "Opens the Cabs page with the setting selected.",
    };

    [Fact]
    public void The_search_box_text_is_translated_in_every_locale()
    {
        var js = Asset("settings-search.js");
        foreach (var s in UiText.Where(x => !x.Contains("{0}") && !x.StartsWith("1 setting"))) Assert.Contains("\"" + s + "\"", js);
        Assert.Contains("\" settings match\"", js);       // counts are built as N + " settings match" / " close matches"
        Assert.Contains("\" close matches\"", js);
        Assert.Contains("\"Opens the \" + ", js);   // "Opens the {0} tab." is built from the tab name
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
            foreach (var s in UiText)
            {
                var key = en.First(kv => kv.Value == s).Key;
                Assert.True(t.ContainsKey(key) && t[key].Length > 0, loc + " is missing " + key);
                if (loc != "en") Assert.NotEqual(s, t[key]);
            }
        }
    }

    [Fact]
    public void Results_in_the_Cabs_page_open_through_one_helper_and_land_on_the_setting()
    {
        var js = Asset("settings-search.js");
        Assert.Contains("function openCabsSection(", js);
        Assert.Contains("window.exvs2OpenCabsSection", js);
        // the only place that builds a Cabs URL is cabsUrl(), so a Cabs layout change touches one function
        Assert.Equal(1, Regex.Matches(js, @"""/cabs\?").Count + Regex.Matches(js, @"'/cabs\?").Count);
        var landing = Asset("cabs-find.js");
        Assert.Contains("exvs2ShowCabTab", landing);
        Assert.NotNull(ClientWeb.Asset("cabs-find.js"));
        Assert.Contains("/cabs-find.js", Asset("cabs.html"));
        Assert.DoesNotContain("Game folders", js);   // that page is gone; the "game folders" synonym points at Cabs
    }

    [Fact]
    public void Search_is_keyboard_friendly_and_flags_stale_results()
    {
        var js = Asset("settings-search.js");
        Assert.Contains("\"ArrowDown\"", js);
        Assert.Contains("\"Enter\"", js);
        Assert.Contains("\"Escape\"", js);
        Assert.Contains("e.ctrlKey", js);          // Ctrl+F focuses the box
        Assert.Contains("\"/\"", js);               // "/" focuses the box
        Assert.Contains("exvs2:language", js);      // results rebuild when the language changes
        Assert.Contains("popstate", js);            // and when the tab changes
        var css = Asset("app.css");
        var block = css[css.IndexOf("/* [2026-12-08] Settings search", StringComparison.Ordinal)..];
        Assert.Contains(".ss-cur", block);
        Assert.Contains(".ss-flash", block);
        Assert.Contains("prefers-reduced-motion", block);
    }

    [Fact]
    public void The_old_search_cases_still_hold_with_the_new_rules()
    {
        var o = RunNode("""
            const c = require(process.argv[2]);
            console.log(c.matches("Emulated XInput", "controller") + " " + c.matches("padding", "pad") + " " + c.matches("Gamepad play", "controller"));
            """);
        if (o is null) return;
        Assert.Equal("true false true", o.Trim());
    }
}
