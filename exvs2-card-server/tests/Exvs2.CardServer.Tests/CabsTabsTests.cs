using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13 Cabs tabs] Cabs: the "More" rows become tabs across the top (Cabs, Cards, Seat map, Arrange windows,
/// Advanced), Cabs is the default, arrow keys move between them, the last tab is remembered for the session, and old
/// #hash links and buttons still land on the right tab.</summary>
public sealed class CabsTabsTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Cabs_page_has_tabs_across_the_top_with_cabs_first_and_the_more_rows_are_gone()
    {
        var html = Asset("cabs.html"); var js = Asset("parity.js"); var css = Asset("cabs.css");
        var tabsAt = html.IndexOf("id=\"cabtabs\"", StringComparison.Ordinal);
        Assert.True(tabsAt > html.IndexOf("<h1>Cabs</h1>", StringComparison.Ordinal) && tabsAt < html.IndexOf("class=\"cabstrip\"", StringComparison.Ordinal), "tabs sit above the cab cards");
        Assert.Contains("<div class=\"tabs cabtabs\" id=\"cabtabs\" role=\"tablist\" aria-label=\"Cabs sections\">", html);
        var order = new[] { "cabs", "cards", "seatmap", "arrange", "advanced" };
        var at = order.Select(t => html.IndexOf("data-tab=\"" + t + "\"", StringComparison.Ordinal)).ToArray();
        Assert.All(at, i => Assert.True(i > tabsAt));
        Assert.True(at.SequenceEqual(at.OrderBy(i => i)), "Cabs, Cards, Seat map, Arrange windows, Advanced");
        Assert.Contains("id=\"cabtab-btn-cabs\" data-tab=\"cabs\" aria-selected=\"true\" aria-controls=\"cabpanel-cabs\"", html);
        Assert.Contains("<div id=\"cabpanel-cabs\" data-cabtab=\"cabs\" role=\"tabpanel\" aria-labelledby=\"cabtab-btn-cabs\">", html);
        foreach (var t in new[] { "seatmap", "arrange" }) Assert.Contains("data-cabtab=\"" + t + "\" role=\"tabpanel\"", html);
        // every panel names its tab, and the More rows and their heading are gone
        foreach (var t in order) Assert.Contains("aria-labelledby=\"cabtab-btn-" + t + "\"", html);
        Assert.DoesNotContain("cabmore", html);
        Assert.DoesNotContain("cab-mrow", html);
        Assert.DoesNotContain("cabmore", css);
        Assert.DoesNotContain("cab-mrow", css);
        // every control that was on the page is still there
        foreach (var id in new[] { "order", "startcabs", "stopall", "matchsplit", "cabincl", "cabrows", "cabout", "addcabbtn", "addfolderbtn", "addlinked", "rmmissing", "addform",
            "seatcard", "seatmap", "arrangecard", "lxcard", "cabadv", "extlm", "delay", "nolm", "mc-linked", "mc-cards", "cv-cards", "cv-export", "mc-ips", "mc-ipon" })
            Assert.Contains("id=\"" + id + "\"", html);
        // the shared tab look (dark blue selected tab) plus a teal line, and keyboard focus
        Assert.Contains(".tab.on{background:var(--brand)", Asset("app.css"));
        Assert.Contains(".cabtabs .tab:focus-visible", css);
        Assert.Contains("sessionStorage", js);
        Assert.Contains("ArrowRight", js);
    }

    [Fact]
    public void Tabs_switch_with_clicks_and_keys_remember_the_session_and_follow_deep_links()
    {
        var node = FindNode();
        if (node is null) return;   // no Node on this machine
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-cabstabs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), Harness);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            psi.ArgumentList.Add(Write(dir, "parity.js", ClientWeb.Asset("parity.js")!));
            psi.ArgumentList.Add(Write(dir, "cabs.html", ClientWeb.Asset("cabs.html")!));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", ""); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var got = o.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
            Assert.Equal("cabs,cards,seatmap,arrange,advanced", got["tabOrder"]);
            Assert.Equal("cabs|cabs", got["plain"]);                          // Cabs is the default
            Assert.Equal("0,-1,-1,-1,-1", got["tabindexPlain"]);              // one Tab stop, arrows do the rest
            Assert.Equal("cards|cards|#cards|cards", got["clickCards"]);
            Assert.Equal("-1,0,-1,-1,-1", got["tabindexCards"]);
            Assert.Equal("cabs|cabs|(none)|cabs", got["clickCabs"]);
            Assert.Equal("advanced|advanced", got["remembered"]);             // last tab this session
            Assert.Equal("cards|cards", got["hashCards"]);                    // a #hash wins over the remembered tab
            Assert.Equal("seatmap|seatmap", got["hashSeatmap"]);
            Assert.Equal("cabs|cabs", got["alias#folders"]);
            Assert.Equal("advanced|advanced", got["alias#ips"]);
            Assert.Equal("advanced|advanced", got["alias#multi-cab"]);
            Assert.Equal("advanced|advanced", got["alias#linked"]);
            Assert.Equal("advanced|advanced", got["alias#linux"]);
            Assert.Equal("arrange|arrange", got["alias#windows"]);
            Assert.Equal("seatmap|seatmap", got["alias#seats"]);
            Assert.Equal("cabs|cabs", got["alias#cab"]);
            Assert.Equal("cards|cards", got["alias#nope"]);                   // unknown hash: the remembered tab
            Assert.Equal("cabs|cabs", got["wantCab"]);                        // ?cab= (per-cab Settings) opens Cabs
            Assert.Equal("cards|cards", got["wantCabHash"]);
            Assert.Equal("arrange|arrange|arrange", got["hashchangeArrange"]);
            Assert.Equal("cabs|cabs", got["hashchangeEmpty"]);
            Assert.Equal("cards|cards|#cards|cards", got["showCards"]);        // card chip / Change card...
            Assert.Equal("advanced|advanced|#advanced", got["showAdvanced"]); // Create extra cabs
            Assert.Equal("cabs|cabs|(none)", got["showFolders"]);
            Assert.Equal("cards|cards|cards|cards", got["arrowRight1"]);
            Assert.Equal("seatmap|seatmap|seatmap", got["arrowRight2"]);
            Assert.Equal("cards|cards|cards", got["arrowLeft"]);
            Assert.Equal("advanced|advanced|advanced", got["end"]);
            Assert.Equal("cabs|cabs|cabs", got["wrap"]);
            Assert.Equal("cabs|cabs|cabs", got["home"]);
            Assert.Equal("advanced|advanced|advanced", got["wrapBack"]);
            Assert.Equal("false|advanced|advanced", got["otherKey"]);
            Assert.Equal("advanced|advanced|advanced", got["oneCabArrow"]);   // hidden multi-cab tabs are skipped
            Assert.Equal("cabs|cabs", got["oneCabHashSeatmap"]);
            Assert.Equal("arrange|arrange", got["multiRememberedArrange"]);
            Assert.Equal("cabs|cabs", got["thenOneCab"]);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    static string Write(string dir, string name, byte[] bytes) { var p = Path.Combine(dir, name); File.WriteAllBytes(p, bytes); return p; }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    // A small stand-in for the page: the tab buttons and panels as written in cabs.html, with classes, attributes and
    // listeners; sessionStorage, the URL hash and hashchange; no layout.
    const string Harness = """
const fs = require("fs");
const src = fs.readFileSync(process.argv[2], "utf8");
const html = fs.readFileSync(process.argv[3], "utf8");
const out = [];
const say = (k, v) => out.push(k + "=" + v);
// tabs and panels as written in cabs.html
const tabDefs = [...html.matchAll(/<button type="button" class="tab([^"]*)" role="tab" id="([^"]+)" data-tab="([^"]+)"/g)].map(m => ({ cls: m[1].trim().split(" ").filter(Boolean), id: m[2], tab: m[3] }));
const panelDefs = [...html.matchAll(/<[a-z]+ [^>]*data-cabtab="([^"]+)"/g)].map(m => m[1]);
class N {
  constructor(tag) { this.tagName = tag; this.dataset = {}; this.attrs = {}; this.listeners = {}; this.cls = new Set(); this.hidden = false; this.tabIndex = 0; this.children = []; }
  get classList() { const s = this.cls; return { add: c => s.add(c), remove: c => s.delete(c), contains: c => s.has(c), toggle: (c, on) => { (on === undefined ? !s.has(c) : on) ? s.add(c) : s.delete(c); } }; }
  setAttribute(k, v) { this.attrs[k] = String(v); } getAttribute(k) { return this.attrs[k]; }
  addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
  fire(t, e) { (this.listeners[t] || []).forEach(f => f(e || {})); }
  focus() { document.activeElement = this; }
  scrollIntoView() { scrolled = this.dataset.cabtab; }
}
let scrolled = null;
let observers = [];
globalThis.MutationObserver = class { constructor(cb) { this.cb = cb; } observe() { observers.push(this.cb); } };
const winL = {};
globalThis.window = globalThis;
window.addEventListener = (t, f) => { (winL[t] ||= []).push(f); };
const store = {};
globalThis.sessionStorage = { getItem: k => (k in store ? store[k] : null), setItem: (k, v) => { store[k] = String(v); } };
globalThis.location = { hash: "", search: "", pathname: "/cabs" };
globalThis.history = { replaceState: (a, b, url) => { const i = url.indexOf("#"); location.hash = i < 0 ? "" : url.slice(i); const q = url.indexOf("?"); location.search = q < 0 ? "" : url.slice(q, i < 0 ? undefined : i); } };
const hashTo = h => { location.hash = h; (winL.hashchange || []).forEach(f => f({})); };

function boot(opts) {
  opts = opts || {};
  observers = []; scrolled = null;
  location.hash = opts.hash || ""; location.search = opts.search || "";
  const bar = new N("div"); bar.dataset = {};
  const tabs = tabDefs.map(d => { const b = new N("button"); d.cls.forEach(c => b.cls.add(c)); b.id = d.id; b.dataset.tab = d.tab; return b; });
  bar.querySelectorAll = sel => sel === '[role="tab"]' ? tabs : [];
  const panels = panelDefs.map(t => { const p = new N("div"); p.dataset.cabtab = t; p.hidden = true; return p; });
  const body = new N("body"); if (opts.cabs) body.dataset.cabs = opts.cabs;
  globalThis.document = { body, activeElement: null, getElementById: id => id === "cabtabs" ? bar : null,
    querySelectorAll: sel => sel === "[data-cabtab]" ? panels : [],
    querySelector: sel => { const m = /^\[data-cabtab="([^"]+)"\]:not\(\[hidden\]\)$/.exec(sel); return m ? panels.find(p => p.dataset.cabtab === m[1] && !p.hidden) || null : null; } };
  for (const k of Object.keys(winL)) delete winL[k];
  const a = src.indexOf("function mountCabTabs()"), b = src.indexOf("\n}\n", a) + 3;
  (0, eval)(src.slice(a, b) + "\nmountCabTabs();");
  const state = () => tabs.filter(t => t.getAttribute("aria-selected") === "true").map(t => t.dataset.tab).join(",") + "|" +
    [...new Set(panels.filter(p => !p.hidden).map(p => p.dataset.cabtab))].join(",");
  const setCabs = c => { body.dataset.cabs = c; observers.forEach(f => f()); };
  const key = k => { let prevented = false; bar.fire("keydown", { key: k, preventDefault() { prevented = true; } }); return prevented; };
  return { bar, tabs, panels, state, setCabs, key, tab: id => tabs.find(t => t.dataset.tab === id) };
}

say("tabOrder", tabDefs.map(d => d.tab).join(","));
// plain /cabs, nothing remembered: Cabs
let h = boot();
say("plain", h.state());
say("tabindexPlain", h.tabs.map(t => t.tabIndex).join(","));
// click Cards
h.tab("cards").fire("click");
say("clickCards", h.state() + "|" + location.hash + "|" + store["exvs2.cabs.tab"]);
say("tabindexCards", h.tabs.map(t => t.tabIndex).join(","));
// click Cabs again: back to the cab cards, clean URL
h.tab("cabs").fire("click");
say("clickCabs", h.state() + "|" + (location.hash || "(none)") + "|" + store["exvs2.cabs.tab"]);
// remembered for the session
h.tab("advanced").fire("click");
h = boot();
say("remembered", h.state());
// a #hash wins over the remembered tab
h = boot({ hash: "#cards" });
say("hashCards", h.state());
h = boot({ hash: "#seatmap" });
say("hashSeatmap", h.state());
// old links
for (const [from, want] of [["#folders", "cabs"], ["#ips", "advanced"], ["#multi-cab", "advanced"], ["#linked", "advanced"], ["#linux", "advanced"], ["#windows", "arrange"], ["#seats", "seatmap"], ["#cab", "cabs"], ["#nope", "cabs"]]) {
  store["exvs2.cabs.tab"] = "cards";
  h = boot({ hash: from });
  say("alias" + from, h.state());
}
delete store["exvs2.cabs.tab"];
// /cabs?cab=<folder> opens Cabs even when another tab was remembered
store["exvs2.cabs.tab"] = "advanced";
h = boot({ search: "?cab=abc" });
say("wantCab", h.state());
h = boot({ search: "?cab=abc", hash: "#cards" });
say("wantCabHash", h.state());
delete store["exvs2.cabs.tab"];
// hash changes while on the page
h = boot();
hashTo("#arrange");
say("hashchangeArrange", h.state() + "|" + store["exvs2.cabs.tab"]);
hashTo("");
say("hashchangeEmpty", h.state());
// buttons elsewhere: the card chip, Change card..., Create extra cabs
h = boot();
window.exvs2ShowCabTab("cards");
say("showCards", h.state() + "|" + location.hash + "|" + scrolled);
window.exvs2ShowCabTab("advanced");
say("showAdvanced", h.state() + "|" + location.hash);
window.exvs2ShowCabTab("folders");
say("showFolders", h.state() + "|" + (location.hash || "(none)"));
// arrow keys
h = boot();
h.tab("cabs").focus();
h.key("ArrowRight");
say("arrowRight1", h.state() + "|" + (document.activeElement.dataset.tab) + "|" + store["exvs2.cabs.tab"]);
h.key("ArrowRight");
say("arrowRight2", h.state() + "|" + document.activeElement.dataset.tab);
h.key("ArrowLeft");
say("arrowLeft", h.state() + "|" + document.activeElement.dataset.tab);
h.key("End");
say("end", h.state() + "|" + document.activeElement.dataset.tab);
h.key("ArrowRight");
say("wrap", h.state() + "|" + document.activeElement.dataset.tab);
h.key("Home");
say("home", h.state() + "|" + document.activeElement.dataset.tab);
h.key("ArrowLeft");
say("wrapBack", h.state() + "|" + document.activeElement.dataset.tab);
say("otherKey", h.key("a") + "|" + h.state());
// one cab: Seat map and Arrange windows are hidden, arrows skip them, links to them fall back to Cabs
h = boot({ cabs: "one" });
h.tab("cabs").focus();
h.key("ArrowRight"); h.key("ArrowRight");
say("oneCabArrow", h.state() + "|" + document.activeElement.dataset.tab);
h = boot({ hash: "#seatmap", cabs: "one" });
say("oneCabHashSeatmap", h.state());
store["exvs2.cabs.tab"] = "arrange";
h = boot();
say("multiRememberedArrange", h.state());
h.setCabs("one");
say("thenOneCab", h.state());
delete store["exvs2.cabs.tab"];
console.log(out.join("\n"));
""";
}
