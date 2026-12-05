using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Web UI animations (Auto / On / Off, motion.css + motion.js) and the Controls page's live
/// controller picture (ctlviz.js: Arcade / Gamepad). Static checks on the files, the Client default on the server, and
/// the scripts run in Node with a tiny fake browser: the pick persists, Auto follows prefers-reduced-motion, On plays
/// full motion anyway, a hidden window pauses, classes land on the right elements, and inputs light the right parts of the picture.</summary>
public class MotionAndControllerTests
{
    static string Text(string f) => Encoding.UTF8.GetString(ClientWeb.Asset(f)!);

    [Fact]
    public void Theme_js_loads_motion_files_and_keeps_the_pick_per_browser_with_a_client_default()
    {
        var js = Text("theme.js");
        Assert.Contains("\"exvs2.motion\"", js);
        Assert.Contains("\"exvs2.motion.server\"", js);
        Assert.Contains("setAttribute(\"data-motion\"", js);
        Assert.Contains("fetch(\"/api/ui-motion\"", js);
        Assert.Contains("(prefers-reduced-motion: reduce)", js);
        Assert.Contains("'<link id=\"motion-css\" rel=\"stylesheet\" href=\"/motion.css'", js);
        Assert.Contains("'<script id=\"motion-js\" src=\"/motion.js'", js);
        Assert.Equal(new[] { "auto", "on", "off" }, ClientMotion.Modes);
        // Settings > Language & look: the Client default and this browser's own pick (not in the top-bar theme menu)
        Assert.Contains("<section class=\"card\" data-stab=\"language\" id=\"motionsec\" data-nodirty><h2>Animations</h2><div data-motion-picker></div></section>", Text("settings.html"));
        var app = Text("app.js");
        Assert.Contains("await api(\"/api/op/ui-motion\", { motion: v });", app);
        Assert.Contains("[\"auto\", tt(\"extra.motion_auto\", \"Auto\")]", app);
        Assert.Contains("[\"on\", tt(\"extra.motion_on\", \"On\")]", app);
        Assert.Contains("[\"off\", tt(\"extra.motion_off\", \"Off\")]", app);
        Assert.DoesNotContain("const mo = el(\"optgroup\", { label: \"Animations\" });", app);
        Assert.DoesNotContain("window.exvs2Motion.set(m[1] === \"default\" ? null : m[1]);", app);
        Assert.Contains("el(\"optgroup\", { label: \"Default\", \"data-i18n-attr\": \"label:extra.skin_vsm\" })", app);
        Assert.Contains("el(\"optgroup\", { label: \"Gundam looks\" })", app);
        Assert.Contains("own.addEventListener(\"change\", () => M.set(own.value || null));", app);  // this browser's pick, in Settings
    }

    [Fact]
    public void Panels_are_flat_no_shine_sweeps_and_no_tilt_anywhere_in_the_site_assets()
    {
        // [2026-11-28] No moving sheen over buttons, nav links, toasts or the header, and no 3D tilt of the My card panels.
        foreach (var f in new[] { "motion.css", "motion.js", "skins.css", "app.css", "app.js", "cardedit.css", "cardedit.js" })
        {
            var t = Text(f).Replace("rotateY(360deg)", ""); // the loading emblem's own spin in the Federation look is not a panel
            foreach (var bad in new[] { "mo-tilt", "mo-glare", "cardTilt", "perspective(", "rotateX(", "rotateY(", "sk-vsm-shine" })
                Assert.DoesNotContain(bad, t);
        }
        var css = Text("motion.css");
        Assert.DoesNotContain("translateX(380%) skewX", css);
        Assert.DoesNotContain("keyframes mo-sweep", css);
        Assert.DoesNotContain("a:hover .mo-bar::before{opacity:1;transform:translateX", css);
    }

    [Fact]
    public void Motion_css_has_every_level_pauses_when_hidden_and_animates_only_transform_and_opacity()
    {
        var css = Text("motion.css");
        Assert.Contains(":root[data-motion=off] *,:root[data-motion=off] *::before,:root[data-motion=off] *::after{animation:none!important;transition:none!important}", css);
        Assert.Contains(":root[data-motion=reduced] .top *", css);
        Assert.Contains(":root.mo-hidden *,:root.mo-hidden *::before,:root.mo-hidden *::after{animation-play-state:paused!important}", css);
        Assert.Contains("@media (prefers-reduced-motion:reduce){:root[data-motion=reduced] *", css);
        Assert.DoesNotContain(":root[data-motion] *,:root[data-motion] *::before,:root[data-motion] *::after{animation-iteration-count:1!important", css);
        foreach (var k in ClientSkins.Skins.Where(k => k != "vsm")) Assert.Contains($":root[data-skin={k}]{{--mo-glow:", css);
        // every effect the brief lists has its rules
        foreach (var sel in new[] { ".mo-bar", ".me-name", ".seat.s-free::after", ".seat.mo-ripple", ".hm.mo-in", ".hm.win", ".hm.lose", ".mo-burst", ".mo-scan", ".mo-loading::before", "#banner.mo-toast", "main{animation:mo-page", ".mo-cursor", ".mo-radar" })
            Assert.Contains(sel, css);
        // keyframes change only transform and opacity (no layout or paint work per frame), the looks' own ones too
        foreach (var file in new[] { css, Text("ctlviz.css"), Text("skins.css") })
            foreach (Match k in Regex.Matches(file, @"@keyframes [\w-]+\{((?:[^{}]*\{[^{}]*\})+)\}"))
                foreach (Match d in Regex.Matches(k.Groups[1].Value, @"\{([^{}]*)\}"))
                    foreach (var decl in d.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                        Assert.True(decl.Trim().StartsWith("transform:") || decl.Trim().StartsWith("opacity:"), k.Value + " → " + decl);
        // nothing loops faster than 3 Hz
        foreach (Match m in Regex.Matches(css, @"animation:[\w-]+ ([\d.]+)(m?s)[^;}]*infinite"))
        {
            var s = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) / (m.Groups[2].Value == "ms" ? 1000 : 1);
            Assert.True(s >= 1, m.Value);
        }
        // own art only, no CDN, no inline styles, no server names or addresses
        foreach (var f in new[] { css, Text("motion.js"), Text("ctlviz.js"), Text("ctlviz.css") })
        {
            Assert.DoesNotMatch(@"https?://(?!www\.w3\.org/)", f);
            Assert.DoesNotContain("style=", f);
            Assert.DoesNotMatch(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", f);
            Assert.DoesNotMatch(@"(?i)\b(example city|bandai|namco|xbox logo|playstation logo)\b", f);
        }
    }

    [Fact]
    public void Current_room_has_no_motion_and_keeps_a_static_teal_highlight()
    {
        var css = Text("motion.css");
        var js = Text("motion.js");
        var room = Text("parity.css");
        // VS splash used the changing "Room formed Ns ago" line as its identity, so it replayed every second
        Assert.DoesNotContain(".mo-vs", css);
        Assert.DoesNotContain("showVs", js);
        Assert.DoesNotContain("vsSplash", js);
        Assert.DoesNotContain("mo-vs", js);
        // empty-card radar used #roomlist, which Custom rooms also uses
        Assert.DoesNotContain("getElementById(\"roomlist\")", js);
        Assert.DoesNotContain("mo-searching", js);
        Assert.DoesNotContain(".mo-searching", css);
        // player-row stagger replayed when the live net panel was rebuilt
        Assert.DoesNotContain("roomRows", js);
        Assert.DoesNotContain(".roomtbl tbody tr.mo-in", css);
        // your name is a still teal outline; the pulse is only on the seat map
        Assert.Contains(":root[data-motion] .me-name{", css);
        Assert.DoesNotContain(".me-name::after", css);
        Assert.Contains(":root[data-motion=full] .seat.mine::after,:root[data-motion=full] .seat.s-yours::after{animation:mo-ring", css);
        // live Current room card: a still teal edge; "In match" / "you" badges stay in room.js
        Assert.Contains("#roomlist .card.room.live", room);
        Assert.Contains("border-color: var(--accent, #2db7e5);", room);
        Assert.Contains("text: live ? \"In match\"", Text("room.js"));
        Assert.Contains("text: \"you\"", Text("room.js"));
    }

    [Fact]
    public void Pages_mark_live_numbers_loading_lines_and_your_own_name()
    {
        Assert.Contains("\"data-mo-count\": \"mm-line\"", Text("app.js"));
        Assert.Contains("\"data-mo-count\": \"srvsum-\" + label", Text("app.js"));
        Assert.Contains("\"data-mo-count\": \"lmcount-\"", Text("parity.js"));
        Assert.Contains("\"data-mo-count\": \"mode-w-\" + m.mode", Text("cardplay.js"));
        Assert.Contains("class: s.hidden ? \"muted\" : s.you ? \"me-name\" : \"\"", Text("room.js"));
        Assert.Contains("mo-loading", Text("history.js"));
        Assert.Contains("<p class=\"muted mo-loading\">Loading…</p>", Text("replays.html"));
    }

    [Fact]
    public async Task Motion_assets_are_served_and_the_client_default_is_saved_validated_and_origin_checked()
    {
        Assert.Equal("", new ClientSettings().UiMotion);
        await using var c = await TestClient.Start();
        foreach (var (path, type) in new[] { ("motion.css", "text/css"), ("motion.js", "text/javascript"), ("ctlviz.css", "text/css"), ("ctlviz.js", "text/javascript") })
        {
            var r = await c.Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal(type, r.Content.Headers.ContentType?.MediaType);
        }
        var g = await c.Get("api/ui-motion");
        Assert.Equal("auto", g["motion"]!.GetValue<string>());
        foreach (var m in ClientMotion.Modes)
        {
            await c.Post("api/op/ui-motion", new { motion = m });
            Assert.Equal(m == "auto" ? "" : m, ClientSettings.Load(c.Data).UiMotion);
            Assert.Equal(m, (await c.Get("api/ui-motion"))["motion"]!.GetValue<string>());
        }
        // older Full / Reduced labels are accepted and stored as Auto
        await c.Post("api/op/ui-motion", new { motion = "REDUCED" });
        Assert.Equal("", ClientSettings.Load(c.Data).UiMotion);
        Assert.Equal("auto", (await c.Get("api/ui-motion"))["motion"]!.GetValue<string>());
        await c.Post("api/op/ui-motion", new { motion = "full" });
        Assert.Equal("auto", (await c.Get("api/ui-motion"))["motion"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/ui-motion", new { motion = "turbo" })).StatusCode);
        c.Http.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostRaw("api/op/ui-motion", new { motion = "off" })).StatusCode);
        c.Http.DefaultRequestHeaders.Remove("Origin");
        Assert.Equal("", ClientSettings.Load(c.Data).UiMotion);
    }

    [Fact]
    public void New_strings_are_in_every_table()
    {
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonNode.Parse(Text($"i18n.{loc}.json"))!.AsObject();
            foreach (var k in new[] { "extra.motion_title", "extra.motion_hint", "extra.motion_auto", "extra.motion_on", "extra.motion_off", "extra.motion_menu_auto", "extra.motion_menu_on", "extra.motion_menu_off", "extra.ctlviz_title", "extra.ctlviz_arcade", "extra.ctlviz_hint", "extra.ctlviz_d_search" })
                Assert.True(t.ContainsKey(k), loc + " " + k);
        }
    }

    [Fact]
    public void Controls_page_mounts_the_picture_and_feeds_it_keys_and_pads()
    {
        foreach (var page in new[] { "binds.html", "setup.html" })
        {
            var html = Text(page);
            Assert.Contains("<div id=\"ctlvizhost\"></div><div id=\"tkeywrap\">", html);
            Assert.True(html.IndexOf("/ctlviz.js", StringComparison.Ordinal) < html.IndexOf("/binds.js", StringComparison.Ordinal), page);
        }
        var b = Text("binds.js");
        Assert.Contains("window.exvs2CtlViz?.mount($(\"#ctlvizhost\"));", b);
        Assert.Contains("V.update(\"keyboard\"", b);
        Assert.Contains("V.update(\"pad\"", b);
        Assert.Contains("document.addEventListener(\"keyup\", vizKeys, true);", b);
        var v = Text("ctlviz.js");
        foreach (var part in new[] { "EXVS2_NOIR_MAP", "labelsFromBinds", "setBinds", "85.60", "14.56", "118.54", "26.42", "153.08", "21.93", "186.10", "7.70", "82.13", "-23.88", "114.98", "-11.94", "149.78", "-16.26", "182.12", "-30.81", "Shoot", "Melee", "Jump", "Search", "[\"AX9\", 66]", "dualTag", "symbol(", "data-part=\"${k}\"" }) Assert.Contains(part, v);
        Assert.Contains("T1: \"A\", T2: \"B\", T3: \"C\", T4: \"\", B1: \"D\"", v);
        var cv = Text("ctlviz.css");
        foreach (var c in new[] { "#3b5bb5", "#2f4ea3" }) Assert.Contains(c, cv);
        // matte stick-and-buttons only: no cabinet plate, no sheen or fill gradients on the arcade layout
        Assert.DoesNotContain("cv-panelg", v);
        Assert.DoesNotContain("<rect class=\"cv-panel\"", v);
        Assert.DoesNotContain("id=\"cv-obsf\"", v);
        Assert.DoesNotContain("id=\"cv-bezelg\"", v);
        Assert.DoesNotContain("id=\"cv-ballg\"", v);
        Assert.Contains(".cv-arcade .cv-cap{fill:#3b5bb5", cv);
        Assert.Contains(".cv-arcade .cv-btn.cv-unused .cv-cap{fill:#2f4ea3", cv);
        Assert.Contains(".cv-arcade .cv-ball{fill:#1a1a1a", cv);
        Assert.Contains(".cv-arcade .cv-ring{fill:#1a1a1a", cv);
        Assert.Contains("function vizBinds()", b);
        Assert.Contains("V.setBinds(binds, { xinput: isXi(edits[s.id]?.mode ?? s.mode) })", b);
        Assert.Contains("class=\"cv-num\"", v);
        Assert.Contains("cv-gamepad", v);
        Assert.Contains("cv-shell", v);
        Assert.Contains("cv-rstick", v);
        Assert.Contains("face(\"GP_CROSS\"", v);
        Assert.Contains("face(\"GP_CIRCLE\"", v);
        Assert.Contains("face(\"GP_SQUARE\"", v);
        Assert.Contains("face(\"GP_TRIANGLE\"", v);
        Assert.DoesNotContain("cv-legend", v);
        Assert.DoesNotContain("A Shoot · B Melee", v);
        Assert.Contains("now.hidden = kids.length === 0", v);
        Assert.Contains("box.replaceChildren(...[", b);
        Assert.Contains("].filter(Boolean));", b);
        Assert.Contains("schemeFor(p, \"auto\") === \"xbox\"", b);
        Assert.DoesNotContain("[\"xbox\", \"ps\"].includes(schemeFor(p, \"auto\"))", b);
        // VS Mobile's header "LIVE" badge is .sk-live (a bare ".live" would also collapse Current room cards), so the picture's own state class must not be "live"
        Assert.Contains("toggle(\"cv-live\"", v);
        Assert.DoesNotContain("toggle(\"live\"", v);
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    static string RunNode(string harness, string script, params string[] args)
    {
        var node = FindNode()!;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-motion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), harness);
            File.WriteAllBytes(Path.Combine(dir, "s.js"), ClientWeb.Asset(script)!);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js")); psi.ArgumentList.Add(Path.Combine(dir, "s.js"));
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            return o.Replace("\r", "");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // theme.js: the motion pick in a fake browser (localStorage, prefers-reduced-motion, another tab, the Client default)
    const string ThemeHarness = """
        const vm = require("vm"), fs = require("fs");
        const attrs = {}, store = new Map(Object.entries(JSON.parse(process.argv[3] || "{}"))), listeners = {};
        const reduce = process.argv[4] === "reduce";
        const mql = { matches: reduce, fns: [], addEventListener(n, f) { this.fns.push(f); } };
        const root = { setAttribute(k, v) { attrs[k] = String(v); }, removeAttribute(k) { delete attrs[k]; }, getAttribute(k) { return k in attrs ? attrs[k] : null; } };
        const answers = [];
        const g = {
          document: { documentElement: root, getElementById: () => null, currentScript: { src: "http://127.0.0.1/theme.js" }, write() { } },
          localStorage: { getItem: k => store.has(k) ? store.get(k) : null, setItem: (k, v) => store.set(k, String(v)), removeItem: k => store.delete(k) },
          addEventListener: (n, f) => (listeners[n] = listeners[n] || []).push(f),
          dispatchEvent: () => { }, CustomEvent: class { constructor(t, o) { this.type = t; this.detail = o.detail; } },
          matchMedia: q => mql,
          fetch: url => new Promise(res => answers.push({ url, res })),
        };
        g.window = g;
        vm.runInContext(fs.readFileSync(process.argv[2], "utf8"), vm.createContext(g));
        const M = g.exvs2Motion, out = [];
        const snap = l => out.push(l + "=" + attrs["data-motion"] + "/" + M.get() + "/" + (store.get("exvs2.motion") || "-"));
        snap("start");
        M.set("off"); snap("off");
        M.set("on"); snap("on");
        M.set("auto"); snap("auto");
        M.set("bogus"); snap("bogus");
        M.set(null); snap("cleared");
        store.set("exvs2.motion", "off"); listeners.storage.forEach(f => f({ key: "exvs2.motion" })); snap("other-tab");
        M.set(null);
        answers.find(a => a.url === "/api/ui-motion").res({ ok: true, json: () => ({ motion: "on" }) });
        setTimeout(() => {
          snap("server-on");
          mql.matches = true; mql.fns.forEach(f => f()); snap("device-reduce");
          M.set("on"); snap("on-overrides");
          console.log(out.join("\n"));
        }, 20);
        """;

    [Fact]
    public void Theme_js_applies_the_animation_level_live_and_respects_reduced_motion()
    {
        if (FindNode() is null) return;   // no Node here: the static checks above still run
        var a = RunNode(ThemeHarness, "theme.js", "{}", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[]
        {
            "start=full/auto/-",
            "off=off/off/off",
            "on=full/on/on",
            "auto=full/auto/auto",
            "bogus=full/auto/-",                     // unknown = this browser follows the Client default again
            "cleared=full/auto/-",
            "other-tab=off/off/off",                 // another tab's pick applies live
            "server-on=full/on/-",                   // no own pick: the Client's default from Settings, live
            "device-reduce=full/on/-",               // On keeps full when the device asks to reduce motion
            "on-overrides=full/on/on",
        }, a);
        // Auto follows the device; Off stays Off; On plays full motion even when the device asks to reduce it
        Assert.Equal("start=reduced/auto/-", RunNode(ThemeHarness, "theme.js", "{}", "reduce").Split('\n')[0]);
        Assert.Equal("start=off/off/off", RunNode(ThemeHarness, "theme.js", "{\"exvs2.motion\":\"off\"}", "reduce").Split('\n')[0]);
        Assert.Equal("start=full/on/on", RunNode(ThemeHarness, "theme.js", "{\"exvs2.motion\":\"on\"}", "reduce").Split('\n')[0]);
        // older Full / Reduced picks are read as Auto
        Assert.Equal("start=full/auto/-", RunNode(ThemeHarness, "theme.js", "{\"exvs2.motion.server\":\"full\"}", "").Split('\n')[0]);
        Assert.Equal("start=reduced/auto/-", RunNode(ThemeHarness, "theme.js", "{\"exvs2.motion.server\":\"reduced\"}", "reduce").Split('\n')[0]);
    }

    // motion.js in a fake page: nav links, history cards, a seat that becomes yours, a toast, a counter, a hidden window
    const string MotionHarness = """
        const vm = require("vm"), fs = require("fs");
        function cls() { const s = new Set(); return { add: (...a) => a.forEach(x => s.add(x)), remove: (...a) => a.forEach(x => s.delete(x)), toggle: (x, on) => { if (on === undefined ? !s.has(x) : on) s.add(x); else s.delete(x); }, contains: x => s.has(x), toString: () => [...s].sort().join(" ") }; }
        function node(extra) { const n = { classList: cls(), children: [], dataset: {}, attrs: {}, style: { props: {}, setProperty(k, v) { this.props[k] = v; } }, listeners: {},
          append(...k) { this.children.push(...k); }, querySelector: () => null, setAttribute(k, v) { this.attrs[k] = v; }, getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; },
          addEventListener(n, f) { this.listeners[n] = f; }, remove() { }, closest: () => null, textContent: "", hidden: false, className: "", ...extra };
          Object.defineProperty(n, "className", { get() { return this.classList.toString(); }, set(v) { String(v).split(/\s+/).filter(Boolean).forEach(x => this.classList.add(x)); } });
          return n; }
        const links = [node(), node()];
        links.forEach(a => a.querySelector = sel => a.children.find(c => sel.includes("mo-bar") && c.className.includes("mo-bar")) || null);
        const cards = [node(), node(), node()];
        const map = node({ id: "seatmap", dataset: {} });
        const seat = node({ dataset: { seat: "3", state: "free" }, closest: () => map });
        const banner = node({ id: "banner", hidden: true, textContent: "" });
        const counter = node({ textContent: "5", attrs: { "data-mo-count": "k" } });
        const html = node({ attrs: { "data-motion": process.argv[3] || "full" } });
        const header = node(); header.querySelector = () => null;
        let frames = [], now = 0;
        const doc = { documentElement: html, hidden: false, readyState: "complete", listeners: {},
          addEventListener(n, f) { this.listeners[n] = f; }, getElementById: id => id === "banner" ? banner : null, createElement: () => node(),
          querySelector: sel => sel === "header.top" ? header : null,
          body: { querySelectorAll: sel => sel.startsWith(".sidenav a") ? links : sel === ".hm" ? cards : sel === ".seatmap .seat" ? [seat] : sel === "[data-mo-count]" ? [counter] : [] } };
        let observer = null;
        const g = { document: doc, addEventListener() { }, requestAnimationFrame: f => { frames.push(f); return frames.length; }, cancelAnimationFrame() { },
          performance: { now: () => now }, setTimeout: (f) => 0, MutationObserver: class { constructor(f) { observer = f; } observe() { } } };
        g.window = g;
        vm.runInContext(fs.readFileSync(process.argv[2], "utf8"), vm.createContext(g));
        const flush = () => { for (let i = 0; i < 50 && frames.length; i++) { const f = frames; frames = []; f.forEach(x => x(now)); } };
        const out = [];
        flush();
        out.push("bars=" + links.map(a => a.children.length + ":" + (a.children[0]?.className || "")).join(","));
        out.push("cards=" + cards.map(c => c.className + "@" + c.style.props["--mo-i"]).join(","));
        // a seat this PC's cab takes
        seat.dataset.state = "yours"; observer([{ type: "attributes" }]); flush();
        out.push("seat=" + seat.className);
        // a toast
        banner.hidden = false; banner.textContent = "Saved."; observer([{ type: "childList" }]); flush();
        out.push("toast=" + banner.className);
        // a number changes: it counts (mid-way), then lands on the page's value
        counter.textContent = "25"; observer([{ type: "childList" }]); now = 0; flush();
        now = 300; frames.length || 0;
        out.push("counting=" + g.exvs2MotionFx.counting());
        now = 1000; flush();
        out.push("counter=" + counter.textContent + "/" + g.exvs2MotionFx.counting());
        // the window hides: everything pauses
        doc.hidden = true; doc.listeners.visibilitychange(); out.push("hidden=" + html.classList.contains("mo-hidden"));
        doc.hidden = false; doc.listeners.visibilitychange(); out.push("shown=" + html.classList.contains("mo-hidden"));
        console.log(out.join("\n"));
        """;

    [Fact]
    public void Motion_js_adds_its_classes_counts_numbers_and_pauses_while_hidden()
    {
        if (FindNode() is null) return;
        var a = RunNode(MotionHarness, "motion.js", "full").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("bars=1:mo-bar,1:mo-bar", a[0]);                 // a light bar in every nav link, once
        Assert.Equal("cards=mo-in@0,mo-in@1,mo-in@2", a[1]);           // history cards stagger in order
        Assert.Equal("seat=mo-ripple", a[2]);                          // taking a seat ripples
        Assert.Equal("toast=mo-toast", a[3]);
        Assert.StartsWith("counting=", a[4]);
        Assert.Equal("counter=25/0", a[5]);                            // ends exactly on the page's number
        Assert.Equal("hidden=true", a[6]);
        Assert.Equal("shown=false", a[7]);
        // Off: no ripple, and numbers just switch
        var off = RunNode(MotionHarness, "motion.js", "off").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("seat=", off[2]);
        Assert.Equal("counting=0", off[4]);
        Assert.Equal("counter=25/0", off[5]);
    }

    // ctlviz.js: the mapping from game actions / directions to lit parts, and the remembered layout
    const string VizHarness = """
        const vm = require("vm"), fs = require("fs");
        const store = new Map();
        const g = { localStorage: { getItem: k => store.has(k) ? store.get(k) : null, setItem: (k, v) => store.set(k, String(v)), removeItem: k => store.delete(k) }, document: {} };
        g.window = g;
        vm.runInContext(fs.readFileSync(process.argv[2], "utf8"), vm.createContext(g));
        const V = g.exvs2CtlViz, out = [];
        const parts = a => [...V.partsFor(a)].sort().join(",");
        out.push("A=" + parts(["A"]));
        out.push("AB=" + parts(["AB"]));
        out.push("ABC+Start=" + parts(["ABC", "Start"]));
        out.push("menu=" + parts(["Coin", "Card", "Test", "Service", "Kill", "Nope"]));
        const st = s => { const r = V.stickFrom(s); return r.x + "," + r.y; };
        out.push("keys=" + st({ dirs: ["Up", "Left"] }));
        out.push("dpad=" + st({ dpad: "Down-Right" }));
        out.push("xinput=" + st({ axes: { "Left stick X": 1, "Left stick Y": 1 } }));
        out.push("dinput=" + st({ axes: { X: 0, Y: 1 } }));
        out.push("browser=" + st({ axes: [-1, 0] }));
        out.push("dead=" + st({ axes: [0.1, -0.1] }));
        out.push("words=" + V.dirWords({ x: -0.7, y: -0.7 }).join("+"));
        out.push("start=" + V.pick() + ":" + V.current().layout);
        V.update("pad", { actions: ["A"], gamepad: true }); out.push("auto-gamepad=" + V.current().layout + ":" + [...V.current().lit].join(","));
        V.update("keyboard", { actions: ["D"], dirs: [] }); out.push("auto-keys=" + V.current().layout);
        V.setPick("gamepad"); out.push("pick=" + V.pick() + ":" + V.current().layout + ":" + store.get("exvs2.ctlviz"));
        V.setPick("arcade"); out.push("pick2=" + V.pick() + ":" + store.get("exvs2.ctlviz"));
        V.setPick("auto"); out.push("pick3=" + V.pick() + ":" + (store.get("exvs2.ctlviz") || "-"));
        V.update("keyboard", { actions: [], dirs: ["Right"] }); V.update("pad", { actions: [], dpad: "", axes: null });
        out.push("stick=" + V.current().stick.x + "," + V.current().stick.y);
        const slot = (L, s) => s + (L[s].action || "-");
        const L0 = V.labelsFromBinds(null);
        out.push("fb=" + ["T1","T2","T3","T4","B1"].map(s => slot(L0, s)).join(",") + "/GP=" + L0.GP_CROSS.action);
        const L1 = V.labelsFromBinds({ A: "3", B: "1", C: "2", D: "4" });
        out.push("swap=" + ["T1","T2","T3","T4"].map(s => slot(L1, s)).join(",") + "/B1=" + (L1.B1.action || "-"));
        const L2 = V.labelsFromBinds({ A: "1", B: "2", Start: "10" });
        out.push("partial=" + ["T1","T2","T3","T4","B1"].map(s => slot(L2, s)).join(","));
        const L3 = V.labelsFromBinds({ A: "1", AB: "6", B: "2", C: "3", D: "4" });
        out.push("combo=" + L3.T3.letter + "/" + L3.T3.action);
        const L4 = V.labelsFromBinds({ A: "1,5", B: "2", C: "3", D: "4" });
        out.push("shared=" + L4.T1.action + L4.T4.action);
        V.setBinds({ A: "5", B: "6", C: "7", D: "8" });
        out.push("live=" + (V.current().labels.T4.action || "-") + (V.current().labels.T1.action || "-"));
        V.setBinds(null);
        out.push("reset=" + (V.current().labels.T1.action || "-") + (V.current().labels.B1.action || "-"));
        const P = V.labelsFromBinds({ A: "1", B: "4", C: "6", D: "2", Start: "9", Coin: "9", Card: "9", Test: "13" });
        const slotn = (L, s) => s + (L[s].action || "-") + ":" + (L[s].num || "-");
        out.push("panthera=" + ["T1","T2","T3","T4","B1","B2","B3","B4"].map(s => slotn(P, s)).join(",") + "/Start=" + P.Start.num + "/Coin=" + P.Coin.num + "/Card=" + P.Card.num + "/Test=" + P.Test.num + "/Service=" + (P.Service.num || "-") + "/SQ=" + (P.GP_SQUARE.action || "-") + P.GP_SQUARE.num + "/R1=" + P.GP_R1.action + P.GP_R1.num + "/AX9=" + P.AX9.action + P.AX9.num + "/AX13=" + P.AX13.action + P.AX13.num);
        const X = V.labelsFromBinds({ A: "1", B: "2" }, { xinput: true });
        out.push("xi=" + X.GP_CROSS.action + X.GP_CROSS.num + "," + (X.GP_SQUARE.action || "-") + X.GP_SQUARE.num + "," + (X.GP_L2.num || "-") + "," + X.GP_SHARE.num);
        console.log(out.join("\n"));
        """;

    [Fact]
    public void Controller_picture_lights_the_right_parts_and_remembers_the_layout()
    {
        if (FindNode() is null) return;
        var a = RunNode(VizHarness, "ctlviz.js").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[]
        {
            "A=A",
            "AB=A,B",                                   // combo buttons light every button they press
            "ABC+Start=A,B,C,Start",
            "menu=Card,Coin,Kill,Service,Test",         // the cab lines; unknown actions light nothing
            "keys=-0.71,-0.71",
            "dpad=0.71,0.71",
            "xinput=0.71,-0.71",                        // XInput's stick Y is up-positive
            "dinput=0,1",
            "browser=-1,0",
            "dead=0,0",
            "words=Up+Left",
            "start=auto:arcade",                        // the cab controller tab starts on the Arcade panel
            "auto-gamepad=gamepad:A",                   // Auto follows a gamepad
            "auto-keys=arcade",
            "pick=gamepad:gamepad:gamepad",             // a pick is remembered in this browser
            "pick2=arcade:arcade",
            "pick3=auto:-",
            "stick=1,0",
            "fb=T1A,T2B,T3C,T4-,B1D/GP=A",           // no binds: the usual EXVS stick (A B C on top, D under A); gamepad ✕=A
            "swap=T1B,T2D,T3-,T4-/B1=C",               // labels follow the hook button numbers
            "partial=T1A,T2-,T3-,T4-,B1B",             // unbound buttons stay unlabeled (not the fallback)
            "combo=A+B/AB",
            "shared=AA",                               // one action can sit on two physical buttons
            "live=A-",                                 // setBinds updates current().labels (A on L1 5, T1 unbound)
            "reset=AD",
            "panthera=T1A:1,T2B:4,T3C:6,T4-:5,B1D:2,B2-:3,B3-:8,B4-:7/Start=9/Coin=9/Card=9/Test=13/Service=-/SQ=A1/R1=C6/AX9=Start9/AX13=Test13",   // PS4 order: □1 △4 R1 6 L1 5 over ✕2 ○3 R2 8 L2 7
            "xi=A1,-3,-,7",                          // XInput section: ✕=1, □=3, L2 has no number, Share/View=7
        }, a);
    }

    [Fact]
    public void The_network_banner_can_be_dismissed_per_cab_and_per_address_set_in_all_five_languages()
    {
        var js = Text("app.js");
        Assert.Contains("LAN_DISMISS_KEY", js);
        Assert.Contains("lanDismissSig", js);
        Assert.Contains("hint.localAddresses", js);
        Assert.Contains("extra.lan_hint_dismiss", js);
        foreach (var loc in ClientI18n.Locales)
        {
            var t = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Text($"i18n.{loc}.json"))!;
            foreach (var k in new[] { "extra.lan_hint_dismiss", "extra.lan_hint_dismiss_title", "extra.log_copy_lines", "extra.log_copy_all_visible" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]), loc + " " + k);
        }
    }

    [Fact]
    public void Cab_settings_open_in_a_dialog_with_the_full_controls_page_and_the_log_page_has_a_fixed_height_and_a_line_cap()
    {
        var js = Text("app.js");
        Assert.Contains("modal: true", js + Text("parity.js"));
        Assert.Contains("dialog.cabdlg", Text("app.css"));
        Assert.Contains("/binds?embed=1&cabonly=1&cab=", js);
        Assert.DoesNotContain("Controls (keyboard)", js);
        Assert.DoesNotContain("id=\"folders\"", Text("cabs.html"));
        Assert.DoesNotContain("id=\"folders\"", Text("games.html"));
        Assert.Contains("const CAP = 2000;", js);
        Assert.DoesNotContain("height:60vh", Text("app.css"));
        foreach (var loc in ClientI18n.Locales)
        {
            var t = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Text($"i18n.{loc}.json"))!;
            foreach (var k in new[] { "extra.cabdlg_title", "extra.cabdlg_close", "extra.cabdlg_discard", "extra.cab_controls_hint" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]), loc + " " + k);
        }
    }

    [Fact]
    public void A_repeating_debug_line_is_shown_once_per_window_and_counts_the_repeats_but_other_levels_are_never_collapsed()
    {
        var feed = new Exvs2.CardServer.Local.Logging.LogFeed();
        var was = Exvs2.CardServer.Local.Logging.LogFeed.RepeatWindow;
        try
        {
            Exvs2.CardServer.Local.Logging.LogFeed.RepeatWindow = TimeSpan.FromMilliseconds(200);
            Assert.NotNull(feed.Add("debug", "lm", "discovery reply to 10.0.0.5 (index 14)"));
            for (var i = 0; i < 5; i++) Assert.Null(feed.Add("debug", "lm", "discovery reply to 10.0.0.5 (index 14)"));
            Assert.NotNull(feed.Add("debug", "lm", "discovery reply to 10.0.0.6 (index 15)"));
            Assert.NotNull(feed.Add("info", "lm", "same"));
            Assert.NotNull(feed.Add("info", "lm", "same"));
            Thread.Sleep(260);
            var again = feed.Add("debug", "lm", "discovery reply to 10.0.0.5 (index 14)")!;
            Assert.Contains("repeated 5 more times", again.Text);
            Assert.Equal(5, feed.Since(0, 100).Count);
        }
        finally { Exvs2.CardServer.Local.Logging.LogFeed.RepeatWindow = was; }
    }
}
