using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23] Web UI looks (Default, Federation, Zaku, Cockpit HUD, Frame Glow, Zeon): the theme
/// picker, its persistence (this browser's pick, the Client's default from Settings), the shared header/sidebar markup,
/// bundled OFL fonts, reduced motion, and no game art, CDN or server names in the look files.</summary>
public class SkinThemeTests
{
    static string Text(string f) => Encoding.UTF8.GetString(ClientWeb.Asset(f)!);
    static readonly string[] Pages = { "index", "card", "players", "games", "cabs", "replays", "binds", "patches", "updates", "settings", "logs", "setup", "event", "history", "stats", "friends", "rooms", "room", "leaderboard" };

    [Fact]
    public void Every_page_loads_skins_css_right_after_app_css_and_theme_js_before_both()
    {
        foreach (var page in Pages)
        {
            var html = Text(page + ".html");
            Assert.True(Regex.IsMatch(html, "<link rel=\"stylesheet\" href=\"/app\\.css(\\?v=[^\"]*)?\"><link rel=\"stylesheet\" href=\"/skins\\.css(\\?v=[^\"]*)?\">"), page);
            Assert.True(html.IndexOf("/theme.js", StringComparison.Ordinal) < html.IndexOf("/app.css", StringComparison.Ordinal), page);
        }
        var theme = Text("theme.js");
        Assert.Contains("'<script id=\"skins-js\" src=\"/skins.js'", theme);   // parser-inserted in <head>, before the page scripts
    }

    [Fact]
    public void Theme_js_keeps_the_pick_per_browser_with_the_client_default_and_pins_the_gundam_looks_light_or_dark()
    {
        var js = Text("theme.js");
        Assert.Contains("\"exvs2.skin\"", js);
        Assert.Contains("\"exvs2.skin.server\"", js);
        Assert.Contains("setAttribute(\"data-skin\"", js);
        Assert.Contains("fetch(\"/api/ui-skin\"", js);
        Assert.Contains("var SKINS = [\"vsm\", \"fed\", \"zeon\", \"hud\", \"frame\", \"neo\"];", js);
        Assert.Contains("var BASE = { fed: \"light\", zeon: \"dark\", hud: \"dark\", frame: \"dark\", neo: \"dark\" };", js);
        Assert.Contains("window.addEventListener(\"storage\"", js);   // another tab's pick applies live
        Assert.Equal(ClientSkins.Skins, new[] { "vsm", "fed", "zeon", "hud", "frame", "neo" });
    }

    [Fact]
    public void Top_bar_menu_and_settings_picker_offer_every_look_and_apply_live()
    {
        var app = Text("app.js");
        Assert.Contains("el(\"optgroup\", { label: \"Default\", \"data-i18n-attr\": \"label:extra.skin_vsm\" })", app);
        Assert.Contains("el(\"optgroup\", { label: \"Gundam looks\" })", app);
        Assert.Contains("pick.addEventListener(\"change\", () => window.exvs2Theme.setValue(pick.value));", app);
        Assert.Contains("window.addEventListener(\"exvs2:skin\", () => { renderSkinChrome(); renderSkinPickers(); });", app);
        Assert.Contains("const SKIN_NAMES = [[\"vsm\", \"Default\"], [\"fed\", \"Federation\"], [\"zeon\", \"Zaku\"], [\"hud\", \"Cockpit HUD\"], [\"frame\", \"Frame Glow\"], [\"neo\", \"Zeon\"]];", app);
        Assert.Contains("await api(\"/api/op/ui-skin\", { skin: v });", app);
        var settings = Text("settings.html");
        Assert.Contains("<section class=\"card\" data-stab=\"language\" id=\"skinsec\" data-nodirty><h2>Look</h2><div data-skin-picker></div></section>", settings);
        Assert.Contains("[\"language\", \"Language & look\"]", Text("settings-tabs.js"));
    }

    [Fact]
    public void Top_bar_keeps_space_before_play_without_a_subtitle_line_and_look_labels_rename_zeon_to_zaku()
    {
        var css = Text("app.css");
        Assert.Contains("--brand-gap-w:72px;", css);
        Assert.Contains(".bt small{display:flex;align-items:center;gap:12px;", css);
        Assert.Contains(".bt small::after{content:\"\";flex:none;width:var(--brand-gap-w);height:0;background:none;border:0}", css);
        Assert.DoesNotContain(".bt small::after", Text("skins.css"));   // no look draws its own line in the title-to-Play gap
        Assert.DoesNotContain("--brand-line:", css);
        Assert.Contains("\"vsm\": \"Default\"", Text("skins.js"));
        Assert.Contains("\"zeon\": \"Zaku\"", Text("skins.js"));
        Assert.Contains("\"neo\": \"Zeon\"", Text("skins.js"));
        var en = JsonNode.Parse(Text("i18n.en.json"))!.AsObject();
        Assert.Equal("Default", en["extra.skin_vsm"]!.GetValue<string>());
        Assert.Equal("Zaku", en["extra.skin_zeon"]!.GetValue<string>());
        Assert.Equal("Zeon", en["extra.skin_neo"]!.GetValue<string>());
        foreach (var (loc, def, zaku, zeon) in new[] { ("ja", "デフォルト", "ザク", "ジオン"), ("ko", "기본", "자쿠", "지온"), ("zh-Hant", "預設", "薩克", "吉翁"), ("zh-Hans", "默认", "扎古", "吉恩") })
        {
            var t = JsonNode.Parse(Text($"i18n.{loc}.json"))!.AsObject();
            Assert.Equal(def, t["extra.skin_vsm"]!.GetValue<string>());
            Assert.Equal(zaku, t["extra.skin_zeon"]!.GetValue<string>());
            Assert.Equal(zeon, t["extra.skin_neo"]!.GetValue<string>());
        }
    }

    [Fact]
    public void Sidebar_has_icons_and_a_short_line_under_every_page_and_the_top_bar_has_icons()
    {
        var app = Text("app.js");
        foreach (var sub in new[] { "Pilot profile & card", "Recent battles", "Friends & requests", "Fixed partners", "Private lobbies", "Saved battles", "Rankings", "Win rates & suits" })
            Assert.Contains($"\"{sub}\"]", app);
        var skins = Text("skins.js");
        foreach (var icon in new[] { "status", "room", "servers", "players", "playersrv", "cabs", "settings", "card", "history", "friends", "teams", "rooms", "replays", "lb", "stats" })
            Assert.Matches(new Regex(@"\n    " + icon + @": """), skins);
        var css = Text("app.css");
        Assert.Contains(".sidenav a span small{display:block;", css);
        Assert.Contains("--top-h:94px;--side-w:272px;", css);
        Assert.Contains(".sidenav a{flex:none;flex-direction:column;gap:4px;min-height:0;width:84px;", css);   // phone: a row of icon tiles
        // i18n: every new line has a key in every table (machine translated, like the rest)
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonNode.Parse(Text($"i18n.{loc}.json"))!.AsObject();
            foreach (var k in new[] { "extra.skin_sub_card", "extra.skin_sub_stats", "extra.skin_gundam_looks", "extra.skin_vsm", "extra.skin_neo", "extra.skin_hint", "extra.skin_language_and_look" })
                Assert.True(t.ContainsKey(k), loc + " " + k);
        }
    }

    [Fact]
    public void Every_look_has_parts_and_scoped_css_with_reduced_motion_and_only_own_art()
    {
        var css = Text("skins.css");
        var js = Text("skins.js");
        foreach (var k in ClientSkins.Skins)
        {
            Assert.Contains($":root[data-skin={k}]", css);
            Assert.Matches(new Regex(@"\n    " + k + @": \{\n      title: "), js);
        }
        Assert.Contains("@media (prefers-reduced-motion:reduce)", css);
        Assert.Contains("animation:none!important", css);
        // every rule but @font-face / @keyframes / the shared active-page rules is scoped to one look
        foreach (Match m in Regex.Matches(css, @"(?m)^([^@\s/*}][^{]*)\{"))
            Assert.StartsWith(":root[data-skin", m.Groups[1].Value.TrimStart(' '));
        // no CDN, no remote art, no inline style (CSP), our icon only
        Assert.DoesNotMatch(@"https?://(?!www\.w3\.org/)", css + js);
        Assert.DoesNotContain("style=", js);
        Assert.DoesNotContain("<script", js);
        Assert.Contains("src=\\\"/exvs2-icon.png\\\"", js);           // VS Mobile: the Windows Client's own icon
        Assert.Contains("sk-fed-vfin", js);                             // Federation: the yellow V-fin
        Assert.Contains("#ffd21f", Regex.Match(js, "fed: \\{.*?logo: \"(.*?)\",", RegexOptions.Singleline).Groups[1].Value);
        // no server names, addresses or places in the look files
        foreach (var f in new[] { css, js, Text("theme.js") })
        {
            Assert.DoesNotMatch(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", f);
            Assert.DoesNotMatch(@"(?i)\b(example city)\b", f);
        }
    }

    [Fact]
    public void Header_keeps_tabs_clear_of_banner_art_and_drops_cockpit_scanlines()
    {
        var app = Text("app.css");
        // When the tabs wrap under Play (Client width and narrower, or .top.tight), they have space above and below.
        Assert.Contains(".top .topnav{order:5;width:100%;overflow-x:auto;padding:6px 0 16px}", app);
        Assert.Contains(".top.tight{flex-wrap:wrap;padding-top:12px;padding-bottom:0;min-height:0;row-gap:16px}", app);
        Assert.Contains(".top.tight .topnav{order:5;flex:1 1 100%;width:100%;overflow-x:auto;scrollbar-width:thin;padding:6px 0 16px}", app);
        var css = Text("skins.css");
        var js = Text("skins.js");
        // Default and Federation: a solid gradient banner, no diagonal panels behind the tabs.
        Assert.DoesNotContain(@"class=\""slash\""", js);
        Assert.DoesNotContain(@"class=\""plate\""", js);
        Assert.DoesNotContain(":root[data-skin=vsm] .slash{", css);
        Assert.DoesNotContain(":root[data-skin=fed] .top .plate{", css);
        Assert.Contains(":root[data-skin=vsm]{--disp-font:", css);           // still a solid --top-bg gradient
        Assert.Contains("--top-bg:linear-gradient(180deg,#0a3040 0%,#06181c 100%)", css);
        Assert.Contains("--top-bg:linear-gradient(180deg,#ffffff 0%,#eef0f4 55%,#d3d8e0 100%)", css);
        // Zeon: no gold swirl/scroll/flourish ornaments anywhere; a plain thin gold underline and diamond markers stay.
        Assert.DoesNotContain("flour", js);
        Assert.DoesNotContain(".sfl", css);
        Assert.DoesNotContain(":root[data-skin=neo] .flour", css);
        var neoPlayAt = css.IndexOf(":root[data-skin=neo] .play{", StringComparison.Ordinal);
        Assert.True(neoPlayAt >= 0);
        var neoPlay = css[neoPlayAt..css.IndexOf('}', neoPlayAt)];
        Assert.Contains("clip-path:none", neoPlay);
        Assert.DoesNotContain("clip-path:polygon", neoPlay);
        Assert.Contains(":root[data-skin=neo] .trim{position:absolute;left:0;right:0;bottom:0;height:2px;", css);
        // Cockpit HUD: no scanline overlay on the header or the page.
        Assert.DoesNotContain(":root[data-skin=hud] body::after", css);
        Assert.DoesNotContain("#0000004d 0 1px,transparent 1px 3px", css);
    }

    [Fact]
    public async Task Skin_assets_and_bundled_ofl_fonts_are_served_offline()
    {
        await using var c = await TestClient.Start();
        foreach (var (path, type) in new[] { ("skins.css", "text/css"), ("skins.js", "text/javascript"), ("exvs2-icon.png", "image/png") })
        {
            var r = await c.Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal(type, r.Content.Headers.ContentType?.MediaType);
        }
        var png = await c.Http.GetByteArrayAsync("exvs2-icon.png");
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png[..4]);
        var css = Text("skins.css");
        var ofl = Text("fonts.OFL-skins.txt");
        Assert.Contains("SIL Open Font License", ofl);
        foreach (var family in new[] { "Rajdhani", "Saira Semi Condensed", "Oxanium", "JetBrains Mono", "Exo 2", "Cinzel" }) Assert.Contains(family, ofl);
        foreach (var f in ClientSkins.Fonts)
        {
            var r = await c.Http.GetAsync("fonts/" + f);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            if (!f.EndsWith(".woff2")) continue;
            Assert.Equal("font/woff2", r.Content.Headers.ContentType?.MediaType);
            var bytes = await r.Content.ReadAsByteArrayAsync();
            Assert.Equal("wOF2", Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.InRange(bytes.Length, 10_000, 120_000);
            Assert.Contains($"url(\"/fonts/{f}\") format(\"woff2\")", css);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("fonts/Orbitron-Var.woff2")).StatusCode);
        Assert.DoesNotContain("fonts.googleapis.com", css);
    }

    [Fact]
    public async Task Client_default_look_is_saved_on_the_server_validated_and_origin_checked()
    {
        Assert.Equal("", new ClientSettings().UiSkin);
        await using var c = await TestClient.Start();
        var g = await c.Get("api/ui-skin");
        Assert.Equal("vsm", g["skin"]!.GetValue<string>());
        Assert.Equal(ClientSkins.Skins, g["skins"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        foreach (var k in ClientSkins.Skins)
        {
            await c.Post("api/op/ui-skin", new { skin = k });
            Assert.Equal(k == "vsm" ? "" : k, ClientSettings.Load(c.Data).UiSkin);
            Assert.Equal(k, (await c.Get("api/ui-skin"))["skin"]!.GetValue<string>());
        }
        await c.Post("api/op/ui-skin", new { skin = "FED" });
        Assert.Equal("fed", ClientSettings.Load(c.Data).UiSkin);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/ui-skin", new { skin = "gm" })).StatusCode);
        Assert.Equal("fed", ClientSettings.Load(c.Data).UiSkin);
        c.Http.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostRaw("api/op/ui-skin", new { skin = "neo" })).StatusCode);
        c.Http.DefaultRequestHeaders.Remove("Origin");
        Assert.Equal("fed", ClientSettings.Load(c.Data).UiSkin);
        await c.Post("api/op/ui-skin", new { skin = "" });
        Assert.Equal("", ClientSettings.Load(c.Data).UiSkin);
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    // theme.js in a tiny fake browser: <html> attributes, localStorage, a storage event from another tab and the
    // Client's default from /api/ui-skin. Prints what <html> carries after each step.
    const string Harness = """
        const vm = require("vm"), fs = require("fs");
        const attrs = {}, store = new Map(Object.entries(JSON.parse(process.argv[3] || "{}"))), listeners = {}, events = [];
        const root = { setAttribute(k, v) { attrs[k] = String(v); }, removeAttribute(k) { delete attrs[k]; }, getAttribute(k) { return k in attrs ? attrs[k] : null; } };
        let answer = null;
        const g = {
          document: { documentElement: root, getElementById: () => null, currentScript: { src: "http://127.0.0.1/theme.js" }, write() { } },
          localStorage: { getItem: k => store.has(k) ? store.get(k) : null, setItem: (k, v) => store.set(k, String(v)), removeItem: k => store.delete(k) },
          addEventListener: (n, f) => (listeners[n] = listeners[n] || []).push(f),
          dispatchEvent: e => { events.push(e.type + ":" + e.detail.skin); },
          CustomEvent: class { constructor(t, o) { this.type = t; this.detail = o.detail; } },
          fetch: () => new Promise(res => { answer = res; }),
        };
        g.window = g;
        vm.runInContext(fs.readFileSync(process.argv[2], "utf8"), vm.createContext(g));
        const T = g.exvs2Theme, out = [];
        const snap = label => out.push(label + "=" + (attrs["data-skin"] || "-") + "/" + (attrs["data-theme"] || "-") + "/" + T.value() + "/" + (store.get("exvs2.skin") || "-"));
        snap("start");
        T.setValue("vsm-dark"); snap("vsm-dark");
        T.setValue("fed"); snap("fed");
        T.setValue("hud"); snap("hud");
        T.setValue("vsm-system"); snap("vsm-system");
        T.setValue("bogus"); snap("bogus");
        store.set("exvs2.skin", "frame"); listeners.storage.forEach(f => f({ key: "exvs2.skin" })); snap("other-tab");
        T.setSkin(null); snap("own-cleared");
        answer({ ok: true, json: () => ({ skin: "neo" }) });
        setTimeout(() => { snap("server-neo"); out.push("events=" + events.length); console.log(out.join("\n")); }, 20);
        """;

    [Fact]
    public void Theme_js_applies_and_remembers_the_pick_live_in_a_browser()
    {
        var node = FindNode();
        if (node is null) return;   // no Node on this machine: the static checks above still run
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-skin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), Harness);
            File.WriteAllBytes(Path.Combine(dir, "theme.js"), ClientWeb.Asset("theme.js")!);
            string Run(string storage)
            {
                var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add(Path.Combine(dir, "h.js")); psi.ArgumentList.Add(Path.Combine(dir, "theme.js")); psi.ArgumentList.Add(storage);
                using var p = Process.Start(psi)!;
                var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
                Assert.True(p.WaitForExit(20000));
                Assert.True(p.ExitCode == 0, e);
                return o.Replace("\r", "");
            }
            var a = Run("{}").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(new[]
            {
                "start=vsm/-/vsm-system/-",                  // default: VS Mobile following the device
                "vsm-dark=vsm/dark/vsm-dark/vsm",
                "fed=fed/light/fed/fed",                     // Federation pins light
                "hud=hud/dark/hud/hud",                      // the other Gundam looks pin dark
                "vsm-system=vsm/-/vsm-system/vsm",           // back to VS Mobile: the device decides again
                "bogus=vsm/-/vsm-system/vsm",                // unknown values change nothing
                "other-tab=frame/dark/frame/frame",          // another tab's pick applies live
                "own-cleared=vsm/-/vsm-system/-",
                "server-neo=neo/dark/neo/-",                 // no own pick: the Client's default from Settings, live
            }, a[..^1]);
            Assert.StartsWith("events=", a[^1]);
            // a returning browser paints with its saved pick (and its saved light/dark for VS Mobile) before any request
            var b = Run("{\"exvs2.skin\":\"zeon\",\"exvs2.theme\":\"light\",\"exvs2.skin.server\":\"fed\"}").Split('\n')[0];
            Assert.Equal("start=zeon/dark/zeon/zeon", b);
            var d = Run("{\"exvs2.theme\":\"light\",\"exvs2.skin.server\":\"fed\"}").Split('\n')[0];
            Assert.Equal("start=fed/light/fed/-", d);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
