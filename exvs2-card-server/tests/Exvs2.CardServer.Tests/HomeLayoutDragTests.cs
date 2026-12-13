using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13 Home layout] Home: Customize lets the player drag the cards (handle bars, arrow keys), a saved order is applied on
/// load, Reset layout restores the default, and the Cabs card keeps every row and button inside its box.</summary>
public sealed class HomeLayoutDragTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Home_page_has_the_customize_bar_with_a_hint_and_reset_layout()
    {
        var html = Asset("home.html"); var js = Asset("home-layout.js"); var css = Asset("home.css");
        Assert.Contains("Drag cards to rearrange", html);
        Assert.Contains(">Reset layout</button>", html);
        Assert.Contains("id=\"h-cust-more\"", html);                      // Show or hide cards stays
        Assert.DoesNotContain("h-cust-dim", html);                        // the old side drawer no longer covers the cards
        Assert.Contains("class=\"h-sr\" id=\"h-cust-live\" role=\"status\"", html);
        // handle bars exist only while customizing; the grid has no draggable cards of its own
        Assert.Contains(".home .h-handle{display:none}", css);
        Assert.Contains(".home .h-grid.h-editing .h-handle{display:flex", css);
        Assert.Contains("grid.classList.toggle(\"h-editing\", editing)", js);
        Assert.Contains("const g = editing && e.button === 0", js);
        Assert.Contains("addEventListener(\"pointerdown\"", js);          // pointer events: mouse, pen and touch
        Assert.Contains("touch-action:none", css);
        Assert.Contains("\"Move \" + name + \". Drag it, or use the arrow keys.\"", js);   // keyboard way, named for screen readers
        Assert.DoesNotContain("innerHTML", js);
        // the layout still saves through the same Client setting
        Assert.Contains("api(\"/api/op/settings\", { homeLayout: cur })", js);
    }

    [Fact]
    public void Cabs_card_rows_fit_inside_the_card_at_any_width()
    {
        var css = Asset("home.css");
        Assert.Contains(".home .h-cabs tr{display:grid;grid-template-columns:auto minmax(0,1fr) auto;", css);
        Assert.Contains(".home .h-cabs .h-nmrow .nmt{flex:1 1 auto;min-width:0;white-space:normal;overflow:hidden;display:-webkit-box;-webkit-line-clamp:2", css);
        Assert.Contains(".home .h-cabs td.acts{flex-wrap:wrap;", css);
        Assert.Contains("@media (max-width:760px){.home .h-cabs tr{grid-template-columns:auto minmax(0,1fr)}", css);
        // the full name stays available as the tooltip
        Assert.Contains("r.name.title = c.title;", Asset("home.js"));
    }

    [Fact]
    public void Saved_order_is_applied_dragging_and_keys_save_it_and_reset_layout_clears_it()
    {
        var node = FindNode();
        if (node is null) return;   // no Node on this machine
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-homelayout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), Harness);
            File.WriteAllBytes(Path.Combine(dir, "home-layout.js"), ClientWeb.Asset("home-layout.js")!);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js")); psi.ArgumentList.Add(Path.Combine(dir, "home-layout.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", ""); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var got = o.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
            // place(): before a card, end of the left column (just above the split), end of the right column / the list, one column
            Assert.Equal("players,cabs,quick,log,startup,seats,split,servers,help,versions", got["placeBefore"]);
            Assert.Equal("cabs,quick,log,startup,seats,players,split,servers,help,versions", got["placeLeftEnd"]);
            Assert.Equal("cabs,log,startup,seats,split,players,servers,help,versions,quick", got["placeRightEnd"]);
            Assert.Equal("cabs,log,startup,seats,split,players,servers,help,versions,quick", got["placeOneEnd"]);
            Assert.Equal("cabs,quick,log,startup,seats,split,players,servers,help,versions", got["placeUnknown"]);
            // a saved order is applied to the two columns; a card turned off is hidden but keeps its place
            Assert.Equal("players|cabs|log", got["colsLeft"]);
            Assert.Equal("quick|servers|help", got["colsRight"]);
            Assert.Equal("startup,seats,versions", got["offCards"]);
            // outside Customize nothing can be dragged or moved with keys
            Assert.Equal("0", got["winListenersClosed"]);
            Assert.Equal("0", got["apiAfterKeyClosed"]);
            Assert.Equal("false", got["editingClass0"]);
            // Customize on: handles work
            Assert.Equal("true", got["editingClass1"]);
            Assert.Equal("4", got["winListenersOpen"]);                    // move, up, cancel, Esc for one drag
            Assert.Equal("players|log|cabs", got["afterDown"]);           // ArrowDown on Cabs
            Assert.Equal("true", got["focusKept"]);
            Assert.Equal("players|log/quick|servers|cabs|help", got["afterRight"]);   // ArrowRight: Cabs goes to the right column, at the same height
            Assert.StartsWith("players,log,split,quick,servers,cabs,help", got["savedAfterRight"]);
            // dragging with the pointer: the pure move used on drop
            Assert.Equal("true", got["moveToSaved"]);
            // Reset layout: the default order is saved and shown again
            Assert.Equal("cabs,quick,log,startup,seats,split,players,servers,help,versions", got["afterReset"]);
            Assert.Equal("cabs,quick,log,startup,seats,split,players,servers,help,versions|auto", got["savedAfterReset"]);
            Assert.Equal("cabs|quick|log", got["resetLeft"]);
            // closing Customize turns the handles off again
            Assert.Equal("false", got["editingClass2"]);
            // hiding a card from its handle
            Assert.Equal("true", got["hidden"]);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    // A small stand-in for the page: elements with children, attributes, classes and listeners; no layout.
    const string Harness = """
        const fs = require("fs");
        const out = [];
        const say = (k, v) => out.push(k + "=" + v);
        class N {
          constructor(tag, attrs) {
            this.tagName = tag; this.children = []; this.dataset = {}; this.attrs = {}; this.listeners = {}; this.parentNode = null; this.hidden = false; this.style = {}; this.cls = new Set(); this.textContent = "";
            for (const [k, v] of Object.entries(attrs || {})) {
              if (k === "class") String(v).split(" ").filter(Boolean).forEach(c => this.cls.add(c));
              else if (k === "text") this.textContent = v;
              else if (k.startsWith("data-")) this.dataset[k.slice(5).replace(/-./g, m => m[1].toUpperCase())] = String(v);
              else if (k.startsWith("on") && typeof v === "function") (this.listeners[k.slice(2)] ||= []).push(v);
              else this[k] = v;
            }
          }
          get classList() { const s = this.cls; return { add: c => s.add(c), remove: c => s.delete(c), contains: c => s.has(c), toggle: (c, on) => { (on === undefined ? !s.has(c) : on) ? s.add(c) : s.delete(c); } }; }
          append(...k) { for (const c of k) { if (typeof c === "string") continue; if (c.parentNode) c.parentNode.children.splice(c.parentNode.children.indexOf(c), 1); c.parentNode = this; this.children.push(c); } }
          prepend(...k) { this.append(...k); for (const c of k.reverse()) { this.children.splice(this.children.indexOf(c), 1); this.children.unshift(c); } }
          replaceChildren(...k) { this.children.forEach(c => { c.parentNode = null; }); this.children = []; this.append(...k); }
          setAttribute(k, v) { this.attrs[k] = v; } removeAttribute(k) { delete this.attrs[k]; } hasAttribute(k) { return k in this.attrs; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          querySelectorAll(sel) { return this.found && this.found[sel] || []; }
          querySelector(sel) { return this.found && this.found[sel] && this.found[sel][0] || null; }
          focus() { document.activeElement = this; }
          closest(sel) { for (let n = this; n; n = n.parentNode) { if (sel === "[data-w]" && n.dataset.w) return n; if (sel === ".h-grab" && n.cls.has("h-grab")) return n; } return null; }
          getClientRects() { return [1]; }
          fire(t, e) { (this.listeners[t] || []).forEach(f => f(e || {})); }
        }
        globalThis.el = (tag, attrs, ...kids) => { const n = new N(tag, attrs); n.append(...kids); return n; };
        globalThis.window = globalThis;
        let winListeners = 0;
        window.addEventListener = () => { winListeners++; }; window.removeEventListener = () => { winListeners--; };
        window.scrollY = 0; window.scrollBy = () => { }; window.innerHeight = 800;
        globalThis.setTimeout = f => { f(); return 1; }; globalThis.clearTimeout = () => { }; globalThis.setInterval = () => 1; globalThis.clearInterval = () => { };
        const calls = [];
        globalThis.api = (path, body) => { calls.push({ path, body: JSON.parse(JSON.stringify(body)) }); return Promise.resolve({}); };
        globalThis.banner = () => { };
        const reg = {};
        const mk = (id, tag, attrs) => (reg[id] = new N(tag || "div", attrs));
        mk("h-cust", "section", { hidden: true }); reg["h-cust"].hidden = true;
        mk("h-cust-list", "ol"); mk("h-cust-more", "details"); mk("h-cust-live", "p"); mk("h-customize", "button"); mk("h-cust-done", "button"); mk("h-cust-reset", "button");
        reg["h-cust"].found = { "#h-cust-done": [reg["h-cust-done"]] };
        reg["h-cust"].querySelector = s => s === "#h-cust-done" ? reg["h-cust-done"] : null;
        globalThis.document = { getElementById: id => reg[id] || null, addEventListener() { }, activeElement: null, body: new N("body") };
        (0, eval)(fs.readFileSync(process.argv[2], "utf8"));
        const L = window.exvs2HomeLayout;
        const ids = ["cabs", "quick", "log", "startup", "seats", "players", "servers", "help", "versions"];
        const mkGrid = () => {
          const g = new N("div"); const cards = {};
          ids.forEach(id => { cards[id] = new N("section", { "data-w": id }); cards[id].append(); g.append(cards[id]); });
          g.found = { "[data-w]": Object.values(cards) };
          return { g, cards };
        };
        const DEF = [["cabs", 1], ["quick", 1], ["log", 1], ["startup", 0], ["seats", 0], ["split", 1], ["players", 1], ["servers", 1], ["help", 1], ["versions", 0]].map(([id, on]) => ({ id, on: !!on }));
        const list = l => l.map(c => c.id).join(",");
        // place()
        say("placeBefore", list(L.place(DEF, "players", 0, "cabs", false)));
        say("placeLeftEnd", list(L.place(DEF, "players", 0, null, false)));
        say("placeRightEnd", list(L.place(DEF, "quick", 1, null, false)));
        say("placeOneEnd", list(L.place(DEF, "quick", 0, null, true)));
        say("placeUnknown", list(L.place(DEF, "nope", 0, null, false)));
        // the page: a saved order is applied
        const { g, cards } = mkGrid();
        const H = L(g);
        const names = col => col.children.filter(n => !n.hasAttribute("data-off")).map(n => n.dataset.w).join("|");
        const saved = { columns: "auto", cards: [{ id: "players", on: true }, { id: "cabs", on: true }, { id: "log", on: true }, { id: "split", on: true }, { id: "quick", on: true }, { id: "servers", on: true }, { id: "help", on: true }, { id: "startup", on: false }, { id: "seats", on: false }, { id: "versions", on: false }] };
        H.set(saved);
        const [c0, c1] = g.children;
        say("colsLeft", names(c0));
        say("colsRight", names(c1));
        say("offCards", Object.values(cards).filter(n => n.hasAttribute("data-off")).map(n => n.dataset.w).join(","));
        // outside Customize: a key on a handle and a press on a handle do nothing
        const grabOf = id => cards[id].children[0].children[0];
        const before = calls.length;
        grabOf("cabs").fire("keydown", { key: "ArrowDown", preventDefault() { } });
        g.fire("pointerdown", { button: 0, target: grabOf("cabs"), clientX: 5, clientY: 5, preventDefault() { } });
        say("winListenersClosed", winListeners);
        say("apiAfterKeyClosed", calls.length - before);
        say("editingClass0", g.classList.contains("h-editing"));
        // Customize on
        reg["h-customize"].fire("click");
        say("editingClass1", g.classList.contains("h-editing"));
        g.fire("pointerdown", { button: 0, target: grabOf("cabs"), clientX: 5, clientY: 5, preventDefault() { } });
        say("winListenersOpen", winListeners);
        winListeners = 0;
        // Cabs is at the left column's second place: ArrowDown moves it below Log
        const ev = k => ({ key: k, preventDefault() { } });
        const leftVisible = () => c0.children.filter(n => !n.hasAttribute("data-off") && !n.hidden).map(n => n.dataset.w).join("|");
        const rightVisible = () => c1.children.filter(n => !n.hasAttribute("data-off") && !n.hidden).map(n => n.dataset.w).join("|");
        H.set({ columns: "1", cards: DEF });   // a late answer from the Client is ignored while Customize is open
        say("afterDown0", leftVisible());
        grabOf("cabs").fire("keydown", ev("ArrowDown"));
        say("afterDown", leftVisible());
        say("focusKept", document.activeElement === grabOf("cabs"));
        grabOf("cabs").fire("keydown", ev("ArrowRight"));
        say("afterRight", leftVisible() + "/" + rightVisible());
        say("savedAfterRight", list(calls[calls.length - 1].body.homeLayout.cards));
        say("moveToSaved", H.moveTo("help", 0, "players") && list(calls[calls.length - 1].body.homeLayout.cards).startsWith("help,players"));
        // Hide on a card's handle
        cards["quick"].children[0].children[2].fire("click");
        say("hidden", cards["quick"].hasAttribute("data-off") && calls[calls.length - 1].body.homeLayout.cards.find(c => c.id === "quick").on === false);
        // Reset layout
        reg["h-cust-reset"].fire("click");
        const lastBody = calls[calls.length - 1].body.homeLayout;
        say("afterReset", list(lastBody.cards));
        say("savedAfterReset", list(lastBody.cards) + "|" + lastBody.columns);
        say("resetLeft", c0.children.filter(n => !n.hasAttribute("data-off")).map(n => n.dataset.w).join("|"));
        reg["h-cust-done"].fire("click");
        say("editingClass2", g.classList.contains("h-editing"));
        console.log(out.join("\n"));
        """;
}
