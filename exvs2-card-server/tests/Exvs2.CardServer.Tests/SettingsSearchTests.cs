using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Settings search: the search box at the top of Settings that filters every Settings tab as you type.</summary>
public sealed class SettingsSearchTests
{
    static string Asset(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    [Fact]
    public void Settings_page_loads_the_search_script_after_the_tabs_script()
    {
        var html = Asset("settings.html");
        var tabs = html.IndexOf("/settings-tabs.js", StringComparison.Ordinal);
        var search = html.IndexOf("/settings-search.js", StringComparison.Ordinal);
        Assert.True(tabs > 0 && search > tabs, "settings-search.js must load after settings-tabs.js");
        Assert.NotNull(ClientWeb.Asset("settings-search.js"));
    }

    [Fact]
    public void Tabs_script_tells_the_search_which_tab_is_open()
    {
        var js = Asset("settings-tabs.js");
        Assert.Contains("window.exvs2SettingsTabs", js);
        Assert.Contains("current: () => opened", js);
    }

    [Fact]
    public void Search_box_text_is_plain_and_has_a_clear_button()
    {
        var js = Asset("settings-search.js");
        Assert.Contains("placeholder: \"Search settings\"", js);
        Assert.Contains("\"aria-label\": \"Clear search\"", js);
        Assert.Contains("? \"No settings match\"", js);   // the one status line under the search box
        Assert.Contains("e.key === \"Escape\"", js);
        Assert.Contains("\"data-nodirty\": \"\"", js);   // typing in the box is not an unsaved settings edit
    }

    [Fact]
    public void Search_styles_use_the_theme_colors_without_shine_or_tilt()
    {
        var css = Asset("app.css");
        var i = css.IndexOf("/* [2026-12-08] Settings search", StringComparison.Ordinal);
        Assert.True(i > 0);
        var block = css[i..];
        Assert.Contains("::highlight(ss-hit)", block);
        Assert.Contains("body.ss-on .ss-hide{display:none!important}", block);
        Assert.DoesNotContain("skew", block);
        Assert.DoesNotContain("perspective", block);
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    // The matching rules (case, every word, synonyms, word starts) run in Node when it is installed.
    const string CoreHarness = """
        const c = require(process.argv[2]);
        const cases = [
          ["Cab resolution", "resolution", true],
          ["Cab display mode", "RESOLUTION", true],
          ["Gamepad play", "controller", true],
          ["Emulated XInput", "controller", false],
          ["padding", "pad", false],
          ["Discovery port", "ports", true],
          ["Notifications (match found, someone searching)", "notification", true],
          ["Start LM when the Client starts", "lm start", true],
          ["Start LM when the Client starts", "lm update", false],
          ["Look", "theme", true],
          ["Open router ports for my cabs automatically", "upnp", true],
          ["Keep at most copies of each kind", "backup", false],
          ["Back up my configs before the Client writes its own", "backups", true],
        ];
        let bad = 0;
        for (const [t, q, e] of cases) { const r = c.matches(t, q); if (r !== e) bad++; console.log((r === e ? "ok" : "FAIL") + " " + JSON.stringify(t) + " / " + JSON.stringify(q)); }
        console.log("bad=" + bad);
        """;

    [Fact]
    public void Matching_rules_ignore_case_need_every_word_and_use_synonyms()
    {
        var node = FindNode();
        if (node is null) return;   // no Node on this machine
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-ssearch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), CoreHarness);
            File.WriteAllBytes(Path.Combine(dir, "settings-search.js"), ClientWeb.Asset("settings-search.js")!);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js")); psi.ArgumentList.Add(Path.Combine(dir, "settings-search.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            Assert.Contains("bad=0", o);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
