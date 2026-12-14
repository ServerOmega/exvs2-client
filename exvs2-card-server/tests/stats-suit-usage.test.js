"use strict";
// Stats > Suit usage: the server menu, loading / empty / error states, and "the last pick wins" (a slow answer for an earlier pick never
// overwrites a later one). Runs stats.js against a tiny fake page: node --test tests/stats-suit-usage.test.js
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");

const source = fs.readFileSync(path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot", "stats.js"), "utf8");

function page(handlers, { stored = {} } = {}) {
  const byId = {};
  function node(tag, attrs = {}, kids = []) {
    const n = {
      tag, ...attrs, kids: [...kids], hidden: !!attrs.hidden, listeners: {}, className: attrs.class || "",
      set textContent(v) { this._text = String(v); this.kids = []; }, get textContent() { return this._text ?? this.kids.map(k => (typeof k === "string" ? k : k.textContent)).join(""); },
      replaceChildren(...k) { this.kids = k; this._text = undefined; },
      append(...k) { this.kids.push(...k); },
      addEventListener(t, f) { (this.listeners[t] ||= []).push(f); },
      fire(t) { (this.listeners[t] || []).forEach(f => f({})); },
    };
    if (attrs.text !== undefined) n._text = String(attrs.text);
    return n;
  }
  for (const id of ["usagesrc", "usagesrclabel", "usagesum", "usagehint", "usagenote", "usagemsg", "suitrows", "burstrows", "levelrows", "solorows", "teamrows"]) byId[id] = node("div");
  byId.usagesrclabel.hidden = true; byId.usagemsg.hidden = true; byId.usagenote.hidden = true;
  byId.usagesrc.options = []; byId.usagesrc.value = "";
  const origReplace = byId.usagesrc.replaceChildren;
  byId.usagesrc.replaceChildren = function (...k) { origReplace.call(this, ...k); this.options = k; if (!k.some(o => o.value === this.value)) this.value = k[0]?.value || ""; };
  const calls = [];
  const store = { ...stored };
  const context = {
    window: {}, document: { body: { dataset: { page: "stats" } }, getElementById: () => null, querySelectorAll: () => [], readyState: "complete", addEventListener() {} },
    location: { hash: "#suits", search: "", pathname: "/stats" }, history: { replaceState() {} },
    localStorage: { getItem: k => (k in store ? store[k] : null), setItem: (k, v) => { store[k] = String(v); } },
    el: (tag, attrs = {}, ...kids) => node(tag, attrs, kids),
    $: sel => byId[sel.replace(/^#/, "")],
    api: async url0 => { const url = decodeURIComponent(url0); calls.push(url); const h = handlers[url.split("?")[0] + (url.includes("scope=") ? "?" + url.split("scope=")[1] : "")] || handlers[url]; if (!h) throw Object.assign(new Error("no handler " + url), { status: 404 }); return h(); },
    URLSearchParams,
  };
  context.window.exvs2LoadSuitNames = async () => { };
  vm.createContext(context);
  vm.runInContext(source, context);
  return { byId, calls, store, pick: async v => { byId.usagesrc.value = v; byId.usagesrc.fire("change"); } };
}
const tick = (ms = 0) => new Promise(r => setTimeout(r, ms));
const community = (label, extra = {}) => ({ source: "community", available: true, label, battles: 12, cards: 4, note: "", suits: [{ id: 1101, name: "Freedom", battles: 10, wins: 6, winRate: 60 }], bursts: [{ id: 1, battles: 12, wins: 6, winRate: 50 }], signedIn: false, ...extra });
const SOURCES = { servers: [{ id: "a1", name: "North" }, { id: "b2", name: "East" }], activeServerId: "a1", hasMasterList: true, signedIn: true };

test("menu order is All servers, saved servers by name, This Client, My card; All servers is the first pick", async () => {
  const p = page({ "/api/stats/usage/sources": async () => SOURCES, "/api/stats/usage?all": async () => community("All servers") });
  await tick(5);
  assert.deepEqual(p.byId.usagesrc.options.map(o => o.textContent), ["All servers", "North", "East", "This Client", "My card"]);
  assert.deepEqual(p.byId.usagesrc.options.map(o => o.value), ["all", "s:a1", "s:b2", "client", "mine"]);
  assert.equal(p.byId.usagesrc.value, "all");
  assert.equal(p.byId.usagesrclabel.hidden, false);
  assert.ok(p.calls.includes("/api/stats/usage?scope=all"));
});

test("without a master list the active saved server is first; with neither, This Client; My card only when signed in", async () => {
  let p = page({ "/api/stats/usage/sources": async () => ({ ...SOURCES, hasMasterList: false, signedIn: false }), "/api/stats/usage?s:a1": async () => community("North") });
  await tick(5);
  assert.equal(p.byId.usagesrc.value, "s:a1");
  assert.ok(!p.byId.usagesrc.options.some(o => o.value === "mine"));
  p = page({ "/api/stats/usage/sources": async () => ({ servers: [], hasMasterList: false, signedIn: false }), "/api/stats/usage?client": async () => ({ source: "local", available: true, battles: 0, cards: 2, suits: [], bursts: [], signedIn: false }) });
  await tick(5);
  assert.equal(p.byId.usagesrc.value, "client");
  assert.match(p.byId.usagesum.textContent, /0 online battle\(s\) played here/);
  assert.match(p.byId.suitrows.textContent, /No online battles yet\./);
});

test("the last pick is remembered, and a pick that is gone falls back to the default", async () => {
  const handlers = { "/api/stats/usage/sources": async () => SOURCES, "/api/stats/usage?all": async () => community("All servers"), "/api/stats/usage?s:b2": async () => community("East") };
  let p = page(handlers);
  await tick(5);
  await p.pick("s:b2"); await tick(5);
  assert.equal(p.store["exvs2.stats.usage"], "s:b2");
  p = page(handlers, { stored: { "exvs2.stats.usage": "s:b2" } });
  await tick(5);
  assert.equal(p.byId.usagesrc.value, "s:b2");
  p = page(handlers, { stored: { "exvs2.stats.usage": "s:gone" } });
  await tick(5);
  assert.equal(p.byId.usagesrc.value, "all");
});

test("loading shows while a server answers, then the rows, the note and the sum", async () => {
  let release;
  const gate = new Promise(r => { release = r; });
  const p = page({ "/api/stats/usage/sources": async () => SOURCES, "/api/stats/usage?all": async () => { await gate; return community("All servers", { note: "1 of 2 servers answered. Skipped: East." }); } });
  await tick(5);
  assert.equal(p.byId.usagesum.textContent, "Loading…");
  assert.match(p.byId.suitrows.textContent, /Loading…/);
  release(); await tick(5);
  assert.equal(p.byId.usagenote.hidden, false);
  assert.equal(p.byId.usagenote.textContent, "1 of 2 servers answered. Skipped: East.");
  assert.match(p.byId.usagesum.textContent, /12 battle\(s\) counted/);
  assert.match(p.byId.usagesum.textContent, /4 card\(s\)/);
  assert.match(p.byId.suitrows.textContent, /Freedom/);
  assert.match(p.byId.burstrows.textContent, /Fighting/);
});

test("an unavailable source is one plain line, with empty tables", async () => {
  const p = page({ "/api/stats/usage/sources": async () => SOURCES,
    "/api/stats/usage?all": async () => community("All servers"),
    "/api/stats/usage?s:a1": async () => ({ source: "community", available: false, tooOld: true, reason: "North doesn't have suit usage yet (the server needs an update).", label: "North", suits: [], bursts: [] }) });
  await tick(5);
  await p.pick("s:a1"); await tick(5);
  assert.equal(p.byId.usagemsg.hidden, false);
  assert.equal(p.byId.usagemsg.textContent, "North doesn't have suit usage yet (the server needs an update).");
  assert.equal(p.byId.usagesum.textContent, "");
  assert.doesNotMatch(p.byId.suitrows.textContent, /Freedom/);
});

test("a request error shows its message and a signed-out Client says how to sign in", async () => {
  let p = page({ "/api/stats/usage/sources": async () => SOURCES, "/api/stats/usage?all": async () => { throw new Error("The matchmaker could not be reached."); } });
  await tick(5);
  assert.equal(p.byId.usagemsg.textContent, "The matchmaker could not be reached.");
  p = page({ "/api/stats/usage/sources": async () => { throw Object.assign(new Error("signed_out"), { status: 401 }); } });
  await tick(5);
  assert.equal(p.byId.usagemsg.textContent, "Sign in with your card on My card to see stats.");
  assert.equal(p.byId.usagesrclabel.hidden, true);
});

test("a slow answer for an earlier pick never overwrites the pick made after it", async () => {
  let release;
  const slow = new Promise(r => { release = r; });
  const p = page({ "/api/stats/usage/sources": async () => SOURCES,
    "/api/stats/usage?all": async () => { await slow; return community("All servers", { battles: 999 }); },
    "/api/stats/usage?s:b2": async () => community("East", { battles: 7 }) });
  await tick(5);
  await p.pick("s:b2"); await tick(5);
  assert.match(p.byId.usagesum.textContent, /7 battle\(s\) counted/);
  release(); await tick(10);
  assert.match(p.byId.usagesum.textContent, /7 battle\(s\) counted/);
  assert.doesNotMatch(p.byId.usagesum.textContent, /999/);
  assert.match(p.byId.usagehint.textContent, /^From East\./);
});
