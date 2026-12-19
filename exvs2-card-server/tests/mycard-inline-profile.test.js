"use strict";
// [2026-12-13 inline profile] Node fake-DOM tests for:
//  - My card > Profile shows the owner's profile inline (no "View my profile" button, no popup),
//  - the My card left menu lists Player settings above Customize, with the default page and deep links unchanged,
//  - Stats > Combat shows the signed-in card's profile inline,
//  - the profile popup (Players page, leaderboards, ...) still opens as a dialog through the shared loader.
// Run: node --test exvs2-card-server/tests/mycard-inline-profile.test.js
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");
const { makeDocument, elFactory } = require("./fakedom.js");

const WWW = path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
const src = f => fs.readFileSync(path.join(WWW, f), "utf8");
const tick = () => new Promise(r => setImmediate(r));
async function settle() { for (let i = 0; i < 20; i++) await tick(); }

const PROFILE = { found: true, mine: true, shared: true, name: "TESTPILOT", level: 8, title: "Ace", favorites: [], topSuits: [], recent: [],
  record: { wins: 3, losses: 1, winRate: 75 } };

// ---------------------------------------------------------------- My card editor
function cardHarness({ hash = "", images = true, connection = {} } = {}) {
  const doc = makeDocument("card");
  for (const id of ["editor", "card-panels", "plcard-host", "triad-host", "cardemblem", "cardlevel", "cardfacts", "renform", "renhint"]) doc.add(id === "card-panels" ? "div" : "div", id);
  const makeEl = elFactory(doc);
  const el = (tag, attrs, ...kids) => {
    const node = makeEl(tag, attrs, ...kids);
    if (tag === "option") node.value = String(attrs.value);
    return node;
  };
  const calls = [], writes = [], renders = [], winL = {};
  const location = { hash, search: "", pathname: "/card" };
  const history = { replaceState: (a, b, url) => { const i = String(url).indexOf("#"); location.hash = i < 0 ? "" : String(url).slice(i); } };
  const win = {
    addEventListener: (t, f) => { (winL[t] ||= []).push(f); },
    exvs2BarsLegend: () => el("div"),
    exvs2RenderProfile: (host, opts) => { renders.push({ host, opts }); host.replaceChildren(el("p", { text: "PROFILE:" + (opts.name || "") })); },
    exvs2OpenProfile: () => { throw new Error("popup opened from My card"); },
    exvs2Editor: { save: async () => {} },
  };
  const api = async (url, body) => {
    calls.push(url);
    if (body) writes.push({ url, body });
    if (url === "/api/card/connfilter") return connection;
    if (url === "/api/op/match-prefs/p2p") { connection.maxP2PPingMs = body.maxP2PPingMs; return {}; }
    if (url === "/api/imagesource") return { available: images };
    if (url === "/api/card/profile-share") return { share: true, key: "k1" };
    return [];
  };
  const ctx = {
    window: win, document: doc, location, history, el, api, URLSearchParams, console, setTimeout, clearTimeout, queueMicrotask,
    busy: async (_button, action) => action(), banner: () => {},
    $: (s, r = doc) => r.querySelector(s), fetch: async () => ({ ok: true, json: async () => [] }),
    CustomEvent: class { constructor(type, init) { this.type = type; this.detail = init && init.detail; } },
  };
  vm.createContext(ctx);
  vm.runInContext(src("cardedit.js"), ctx);
  const ed = { name: "TESTPILOT", profile: {}, customize: {}, controls: {}, level: { level: 8, exp: 10 }, favorites: [], messages: {} };
  const open = async () => { doc.dispatchEvent({ type: "exvs2:editor", detail: ed }); await settle(); };
  const editor = () => doc.getElementById("editor");
  const groups = () => editor().querySelectorAll(".oe-sgroup").map(g => [...g.querySelector(".oe-sgroup-h").all()].find(e => e.tagName === "B").textContent);
  const items = label => { const g = editor().querySelectorAll(".oe-sgroup").find(x => [...x.querySelector(".oe-sgroup-h").all()].find(e => e.tagName === "B").textContent === label); return g ? g.querySelectorAll(".oe-sitem-t").map(x => x.textContent) : []; };
  const selected = () => editor().querySelectorAll(".oe-sitem").filter(b => b.getAttribute("aria-selected") === "true").map(b => b.querySelector(".oe-sitem-t").textContent);
  const heading = () => editor().querySelector(".oe-vstitle")?.textContent;
  const clickItem = async t => { const b = editor().querySelectorAll(".oe-sitem").find(x => x.querySelector(".oe-sitem-t").textContent === t); b.click(); await settle(); };
  const hashTo = async h => { location.hash = h; for (const f of winL.hashchange || []) f({}); await settle(); };
  return { doc, calls, writes, renders, location, open, editor, groups, items, selected, heading, clickItem, hashTo, win };
}

test("P2P preference: capability-gated operator control persists separately from the card filter", async () => {
  const h = cardHarness({ hash: "#connection", connection: {
    maxP2PPingMs: 120, canEditMaxP2PPing: true, serverState: "off", p2pPing: { enabled: true, choicesMs: [80, 120, 160, 200] },
  } });
  await h.open();
  const pick = h.editor().querySelector('select[aria-label="Max player ping (P2P)"]');
  assert.ok(pick);
  assert.equal(pick.value, "120");
  assert.equal(pick.disabled, false);
  assert.deepEqual(pick.querySelectorAll("option").map(o => o.value), ["0", "80", "120", "160", "200"]);
  pick.value = "80";
  const save = h.editor().querySelector('button[aria-label="Save Connection"]');
  save.dispatch("click", { currentTarget: save });
  await settle();
  assert.deepEqual(JSON.parse(JSON.stringify(h.writes.find(w => w.url === "/api/op/match-prefs/p2p").body)), { maxP2PPingMs: 80 });
  assert.ok(h.writes.some(w => w.url === "/api/card/connfilter"));
  assert.match(h.editor().textContent, /not connection bars to the server/);
  assert.match(h.editor().textContent, /even with Never widen/);
  assert.match(h.editor().textContent, /P2P ping limit is separate/);
  assert.doesNotMatch(h.editor().textContent, /Matches ignore these settings/);
  for (const connection of [{ canEditMaxP2PPing: true }, { canEditMaxP2PPing: false, p2pPing: { enabled: true } }]) {
    const old = cardHarness({ hash: "#connection", connection }); await old.open();
    assert.equal(old.editor().querySelector('select[aria-label="Max player ping (P2P)"]').disabled, true);
  }
});

test("Avoid laggy players: hidden on old servers, per-card On default and restricted Always is explained", async () => {
  const connection = { serverState: "off", p2pPing: { avoidLag: { enabled: true, choices: ["off", "on", "always"],
    thresholdMs: 290, metric: "p50", holdSeconds: 30, cooldownMinutes: 60 } } };
  const h = cardHarness({ hash: "#connection", connection }); await h.open();
  const select = h.editor().querySelector('select[aria-label="Avoid laggy players"]');
  assert.equal(select.value, "on");
  assert.equal(select.closest(".oe-inner").hidden, false);
  select.value = "off";
  const save = h.editor().querySelector('button[aria-label="Save Connection"]');
  save.dispatch("click", { currentTarget: save }); await settle();
  assert.equal(h.writes.find(w => w.url === "/api/card/connfilter").body.avoidLagPairs, "off");
  assert.match(h.editor().textContent, /290 ms \(p50\).*60 minutes.*30 s/);
  assert.match(h.editor().textContent, /Lag avoidance is separate/);
  assert.doesNotMatch(h.editor().textContent, /Matches ignore these settings/);
  const old = cardHarness({ hash: "#connection" }); await old.open();
  assert.equal(old.editor().querySelector('select[aria-label="Avoid laggy players"]').closest(".oe-inner").hidden, true);
  connection.avoidLagPairs = "always";
  connection.p2pPing.avoidLag.choices = ["off", "on"];
  const restricted = cardHarness({ hash: "#connection", connection }); await restricted.open();
  const chosen = restricted.editor().querySelector('select[aria-label="Avoid laggy players"]');
  assert.equal(chosen.value, "always");
  const always = chosen.querySelectorAll("option").find(o => o.value === "always");
  assert.equal(always.disabled, true);
  assert.equal(always.textContent, "On (Always not allowed on this server)");
});

test("My card menu: Player settings is above Customize, items keep their order", async () => {
  const h = cardHarness(); await h.open();
  assert.deepEqual(h.groups(), ["Player settings", "Customize"]);
  assert.deepEqual(h.items("Player settings"), ["Name", "Favorite suits", "Messages", "Training", "Gamepad", "Play options", "Region", "Profile", "Connection"]);
  assert.deepEqual(h.items("Customize"), ["Titles", "Gauge", "Navi", "Pilot costumes", "MS skins", "Battle BGM", "Stickers"]);
});

test("My card default page is still Name; deep links and #customize / #settings still work", async () => {
  const h = cardHarness(); await h.open();
  assert.equal(h.heading(), "Name");
  assert.deepEqual(h.selected(), ["Name"]);
  await h.hashTo("#profile"); assert.equal(h.heading(), "Profile");
  await h.hashTo("#titles"); assert.equal(h.heading(), "Titles");
  await h.hashTo("#customize"); assert.equal(h.heading(), "Titles");
  await h.hashTo("#connection"); assert.equal(h.heading(), "Connection");
  const st = cardHarness({ hash: "#settings" }); await st.open(); assert.equal(st.heading(), "Name");
  const d = cardHarness({ hash: "#profile" }); await d.open();
  assert.equal(d.heading(), "Profile");
  assert.deepEqual(d.selected(), ["Profile"]);
  await d.clickItem("Gauge"); assert.equal(d.heading(), "Gauge"); assert.equal(d.location.hash, "#gauge");
});

test("My card Profile page draws the profile inline, with no button and no popup", async () => {
  const h = cardHarness({ hash: "#profile" }); await h.open();
  const body = h.editor().querySelector(".oe-pagebody");
  const box = body.querySelector(".pf-inline");
  assert.ok(box, "inline profile container");
  assert.equal(h.renders.length, 1);
  assert.equal(h.renders[0].host, box);
  assert.equal(h.renders[0].opts.mine, true);
  assert.equal(h.renders[0].opts.name, "TESTPILOT");
  assert.match(box.textContent, /PROFILE:TESTPILOT/);
  assert.equal(body.querySelectorAll("button").filter(b => /View my profile/i.test(b.textContent)).length, 0);
  assert.doesNotMatch(body.textContent, /View my profile/);
  assert.equal(h.doc.querySelectorAll("dialog").length, 0);
  assert.match(body.textContent, /Your profile is shared with other players\./);
  const prof = h.editor().querySelectorAll(".oe-sitem").find(b => b.querySelector(".oe-sitem-t").textContent === "Profile");
  assert.doesNotMatch(prof.textContent, /View my profile/);
});

test("My card does not load the profile while another page is shown; it loads when Profile is opened", async () => {
  const h = cardHarness(); await h.open();
  assert.equal(h.renders.length, 0);
  await h.clickItem("Profile");
  assert.equal(h.renders.length, 1);
});

test("My card keeps the image source folder hint when pictures aren't available", async () => {
  const h = cardHarness({ hash: "#profile", images: false }); await h.open();
  assert.match(h.editor().textContent, /Set Settings > Image source folder/);
  const ok = cardHarness({ hash: "#profile", images: true }); await ok.open();
  assert.doesNotMatch(ok.editor().textContent, /Set Settings > Image source folder/);
});

// ---------------------------------------------------------------- shared renderer in app.js
function slice(s, from, to) { const a = s.indexOf(from), b = s.indexOf(to, a); assert.ok(a >= 0 && b > a, from); return s.slice(a, b); }

function appHarness({ routes = {} } = {}) {
  const app = src("app.js");
  const doc = makeDocument("players");
  const el = elFactory(doc);
  const calls = [];
  const code = [
    slice(app, "async function openProfile(", "// [2026-11-23] \"1 battle\""),
    slice(app, "// [2026-12-08 profile] The shared picture helper", "window.exvs2MarkProfileLinks"),
  ].join("\n");
  const api = async url => {
    calls.push(url);
    for (const [k, v] of Object.entries(routes)) if (url.startsWith(k)) { if (v instanceof Error) throw v; return typeof v === "function" ? v(url) : v; }
    throw new Error("unexpected " + url);
  };
  const ctx = { document: doc, window: {}, el, api, URLSearchParams, console, fetch: async () => ({ ok: true, json: async () => [] }),
    regionChip: r => el("span", { text: r }), exvs2ClassName: () => "Pilot" };
  ctx.window.exvs2ClassName = ctx.exvs2ClassName;
  vm.createContext(ctx);
  vm.runInContext(code, ctx);
  return { doc, el, calls, ctx };
}

test("shared renderer: popup still opens as a dialog with the profile view", async () => {
  const h = appHarness({ routes: { "/api/profile?": Object.assign({}, PROFILE, { mine: false, name: "OTHER" }) } });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  const d = h.doc.querySelector("dialog.pf");
  assert.ok(d && d.open, "dialog shown");
  assert.match(d.textContent, /OTHER/);
  assert.ok(d.querySelector(".pf-close"));
  assert.deepEqual(h.calls.filter(c => c.startsWith("/api/profile")), ["/api/profile?name=OTHER"]);
});

test("shared renderer: inline mine uses the owner's profile key and draws the same view without a dialog", async () => {
  const h = appHarness({ routes: { "/api/card/profile-share": { share: true, key: "abc" }, "/api/profile?": PROFILE } });
  const host = h.doc.add("div", "host");
  await h.ctx.window.exvs2RenderProfile(host, { mine: true, name: "TESTPILOT" }); await settle();
  assert.ok(host.classList.contains("pf") && host.classList.contains("pfx") && host.classList.contains("pf-inline"));
  assert.deepEqual(h.calls, ["/api/card/profile-share", "/api/profile?key=abc"]);
  assert.match(host.textContent, /TESTPILOT/);
  assert.equal(h.doc.querySelectorAll("dialog").length, 0);
  // same markup as the popup's body
  const p = appHarness({ routes: { "/api/profile?": PROFILE } });
  await p.ctx.openProfile({ key: "abc" }); await settle();
  const shape = n => n.tagName + "." + n.className + "(" + n.children.filter(c => c.tagName).map(shape).join(",") + ")";
  assert.equal(shape(host.querySelector(".pf-body")), shape([...p.doc.querySelector("dialog.pf").all()].find(e => e.classList.contains("pf-body"))));
});

test("shared renderer: inline falls back to the card name, and shows a plain message when signed out or on error", async () => {
  const h = appHarness({ routes: { "/api/card/profile-share": new Error("401"), "/api/card/me": { name: "TESTPILOT" }, "/api/profile?": PROFILE } });
  const host = h.doc.add("div", "host");
  await h.ctx.window.exvs2RenderProfile(host, { mine: true }); await settle();
  assert.deepEqual(h.calls, ["/api/card/profile-share", "/api/card/me", "/api/profile?name=TESTPILOT"]);
  const out = appHarness({ routes: { "/api/card/profile-share": new Error("401"), "/api/card/me": new Error("401") } });
  const h2 = out.doc.add("div", "host");
  await out.ctx.window.exvs2RenderProfile(h2, { mine: true }); await settle();
  assert.match(h2.textContent, /Sign in with your card/);
  const err = appHarness({ routes: { "/api/profile?": () => { throw Object.assign(new Error("Profile failed"), { status: 500 }); } } });
  const h3 = err.doc.add("div", "host");
  await err.ctx.window.exvs2RenderProfile(h3, { name: "X" }); await settle();
  assert.match(h3.textContent, /Profile failed/);
});

// ---------------------------------------------------------------- Stats page
function statsHarness({ signedIn = true } = {}) {
  const doc = makeDocument("stats");
  doc.add("section", "statsprofile");
  doc.add("div", "statsprofilebody");
  const renders = [], calls = [];
  const win = { exvs2RenderProfile: async (host, opts) => { renders.push({ host, opts }); } };
  const api = async url => { calls.push(url); if (url === "/api/card/profile-share") { if (!signedIn) throw Object.assign(new Error("401"), { status: 401 }); return { share: true, key: "k" }; } return {}; };
  const ctx = { window: win, document: doc, api, el: elFactory(doc), console };
  vm.createContext(ctx);
  const s = src("stats.js");
  vm.runInContext(s.slice(s.indexOf("// [2026-12-13 profile tab] Stats > Profile tab")), ctx);
  return { doc, renders, calls };
}

// Stats tab bar: built from stats.html, driven by the tab script in stats.js.
function tabsHarness(hash = "") {
  const html = src("stats.html");
  const doc = makeDocument("stats");
  const bar = doc.add("div", "stattabs");
  const tabs = [...html.matchAll(/<button type="button" class="tab([^"]*)" role="tab" data-tab="([^"]+)">([^<]+)<\/button>/g)].map(m => {
    const b = doc.createElement("button"); b.className = "tab" + m[1]; b.setAttribute("data-tab", m[2]); b.textContent = m[3]; bar.append(b); return b;
  });
  bar.querySelectorAll = sel => sel === ".tab" ? tabs : [];
  const panels = [...html.matchAll(/<(?:section|div)[^>]*data-stattab="([^"]+)"([^>]*)>/g)].map(m => {
    const p = doc.createElement("section"); p.setAttribute("data-stattab", m[1]); p.hidden = /\bhidden\b/.test(m[2]); doc.body.append(p); return p;
  });
  const winL = {}, location = { hash, pathname: "/stats", search: "" };
  const win = { addEventListener: (t, f) => { (winL[t] ||= []).push(f); } };
  const history = { replaceState: (a, b, url) => { const i = String(url).indexOf("#"); location.hash = i < 0 ? "" : String(url).slice(i); } };
  const ctx = { window: win, document: doc, location, history };
  vm.createContext(ctx);
  const js = src("stats.js");
  const a = js.indexOf('const bar = document.getElementById("stattabs");');
  vm.runInContext(js.slice(js.lastIndexOf("(() => {", a), js.indexOf("})();", a) + 5), ctx);
  const state = () => ({
    selected: tabs.filter(t => t.dataset.tab && t.classList.contains("on")).map(t => t.dataset.tab).join(","),
    visible: [...new Set(panels.filter(p => !p.hidden).map(p => p.dataset.stattab))].join(","),
    hash: location.hash,
  });
  const click = t => tabs.find(b => b.dataset.tab === t).click();
  const hashTo = h => { location.hash = h; for (const f of winL.hashchange || []) f({}); };
  return { tabs: tabs.map(t => t.dataset.tab), panels: panels.map(p => p.dataset.stattab), state, click, hashTo };
}

test("Stats tab row starts with Profile, and Profile is the default with no hash", () => {
  const h = tabsHarness("");
  assert.deepEqual(h.tabs, ["profile", "combat", "suits", "level", "class"]);
  assert.ok(h.panels.includes("profile"));
  assert.deepEqual(h.state(), { selected: "profile", visible: "profile", hash: "" });
});

test("Stats deep links #combat, #suits, #level, #class and their aliases still open their tabs; #profile opens Profile", () => {
  for (const [hash, want] of [["#combat", "combat"], ["#suits", "suits"], ["#suit", "suits"], ["#usage", "suits"], ["#bursts", "suits"],
    ["#level", "level"], ["#player-level", "level"], ["#class", "class"], ["#class-rate", "class"], ["#profile", "profile"], ["#nonsense", "profile"]]) {
    const h = tabsHarness(hash);
    assert.equal(h.state().selected, want, hash);
    assert.equal(h.state().visible, want, hash);
  }
  const h = tabsHarness("");
  h.click("suits"); assert.deepEqual(h.state(), { selected: "suits", visible: "suits", hash: "#suits" });
  h.click("profile"); assert.deepEqual(h.state(), { selected: "profile", visible: "profile", hash: "#profile" });
  h.hashTo("#combat"); assert.equal(h.state().visible, "combat");
  h.hashTo(""); assert.equal(h.state().visible, "profile");
});

test("Stats Profile tab is its own panel, not inside Combat, and draws the signed-in card's profile", async () => {
  const html = src("stats.html");
  const combat = html.slice(html.indexOf('<section data-stattab="combat"'), html.indexOf('<section class="card" data-stattab="suits"'));
  assert.doesNotMatch(combat, /id="statsprofile/);
  assert.ok(html.indexOf('data-stattab="profile"') < html.indexOf('<section data-stattab="combat"'));
  const h = statsHarness(); await settle();
  assert.equal(h.renders.length, 1);
  assert.equal(h.renders[0].opts.mine, true);
  assert.equal(h.renders[0].host, h.doc.getElementById("statsprofilebody"));
});

test("Stats Profile tab shows one plain line when no card is signed in", async () => {
  const h = statsHarness({ signedIn: false }); await settle();
  const body = h.doc.getElementById("statsprofilebody");
  assert.equal(h.renders.length, 0);
  assert.equal(h.doc.getElementById("statsprofile").hidden, false);
  assert.equal(body.children.length, 1);
  assert.equal(body.textContent, "Sign in with your card on My card to see your profile here.");
  assert.equal(body.classList.contains("pf-inline"), false);
});

test("The Profile tab label is in every locale file", () => {
  for (const loc of ["en", "ja", "ko", "zh-Hans", "zh-Hant"]) {
    const t = JSON.parse(src("i18n/" + loc + ".json"));
    assert.ok(t["stats.profile"], loc);
    assert.ok(t["card.profile"], loc);
  }
  assert.equal(JSON.parse(src("i18n/en.json"))["stats.profile"], "Profile");
});
