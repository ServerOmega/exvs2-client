// Players page benchmark (dev tool, not shipped). Needs jsdom (npm i jsdom). Usage: node players-page-bench.js <parity.js> <players.html> [players=200] [refreshes=30] [label]
// Drives pages.players on a fake 2-server list and reports render time, DOM churn, image creations and fetches per refresh.
"use strict";
// Players page benchmark: loads a version of parity.js into jsdom with the real players.html and fake data, then measures
// one steady refresh. Usage: node players-page-bench.js <parity.js> <players.html> [players=200] [refreshes=30] [label]
// Needs jsdom (npm i jsdom). Fake players only; nothing here talks to a server.
const fs = require("fs");
const path = require("path");
const { JSDOM } = require("jsdom");

const [parityPath, htmlPath, nArg, rArg, labelArg] = process.argv.slice(2);
const N = +(nArg || 200), R = +(rArg || 30), label = labelArg || path.basename(parityPath);

const players = (n, tick) => Array.from({ length: n }, (_, i) => {
  const changed = (i * 7 + tick) % 20 === 0;    // 5% of the players change something each refresh
  return {
    name: "Player" + i, profileKey: i.toString(16).padStart(32, "0"),
    state: changed ? (tick % 2 ? "searching" : "idle") : ["idle", "searching", "in_match", "searching"][i % 4],
    mode: ["mix-match", "class-solo", "class-team", ""][i % 4], connection: "wired", quality: "stable", bars: changed ? 3 : 4, rttMs: 20 + (i % 40),
    region: ["USW", "EU", "JP", "TWN"][i % 4], via: "", favMsId: 1000 + (i % 60), classId: 1 + (i % 4), grade: 1 + (i % 10), level: 1 + (i * 3) % 400,
    clientVersion: "0.1.0+abc1234", gameVersion: "IB-1.13-b106547",
  };
});

function setup() {
  const html = fs.readFileSync(htmlPath, "utf8").replace(/<script[^>]*><\/script>/g, "").replace(/<link[^>]*>/g, "");
  const dom = new JSDOM(html, { runScripts: "outside-only", pretendToBeVisual: true, url: "http://localhost/players" });
  const w = dom.window, d = w.document;
  let clock = 1_000_000, tick = 0, hidden = false, els = 0;
  w.Date.now = () => clock;
  Object.defineProperty(d, "hidden", { get: () => hidden, configurable: true });
  const calls = []; let imgs = 0;
  const realCreate = d.createElement.bind(d);
  d.createElement = t => { els++; if (String(t).toLowerCase() === "img") imgs++; return realCreate(t); };
  w.$ = (s, r = d) => r.querySelector(s); w.$$ = (s, r = d) => [...r.querySelectorAll(s)];
  w.el = function el(tag, attrs = {}, ...kids) {
    const e = d.createElement(tag);
    for (const [k, v] of Object.entries(attrs)) {
      if (v == null || v === false) continue;
      if (k === "class") e.className = v; else if (k.startsWith("on")) e.addEventListener(k.slice(2), v); else if (k === "text") e.textContent = v; else e.setAttribute(k, v === true ? "" : v);
    }
    for (const k of kids.flat()) if (k != null) e.append(k instanceof w.Node ? k : d.createTextNode(String(k)));
    return e;
  };
  Object.defineProperty(w, "status", { value: { operatorAccess: true, signedInCard: true }, writable: true, configurable: true });
  w.pages = {}; w.banner = () => {}; w.busy = async (_, f) => f();
  const servers = [{ id: "s1", label: "Server A", active: true, version: "0.7" }, { id: "s2", label: "Server B" }];
  let apiMs = 0;
  w.api = async (url, body) => { const t = performance.now(); try { return await rawApi(url, body); } finally { apiMs += performance.now() - t; } };
  const rawApi = async (url, body) => {
    calls.push(url);
    const half = Math.ceil(N / 2);
    const all = players(N, tick);
    const part = i => ({ state: "online", players: all.filter((_, k) => (k % 2) === i), labels: { suits: {} }, region: "USW", truncated: false });
    if (url === "/api/op/servers") return JSON.parse(JSON.stringify({ servers }));
    if (url === "/api/op/servers/s1/players") return JSON.parse(JSON.stringify({ id: "s1", label: "Server A", ...part(0) }));
    if (url === "/api/op/servers/s2/players") return JSON.parse(JSON.stringify({ id: "s2", label: "Server B", ...part(1) }));
    if (url === "/api/players") return JSON.parse(JSON.stringify({ enabled: true, here: [], server: { id: "s1", label: "Server A", ...part(0) }, labels: { suits: {} } }));
    if (url === "/api/room/current") return { rooms: [] };
    if (url === "/api/classplates") return { ready: true };
    if (url === "/api/op/crossmatch") return { servers: {} };
    if (url === "/api/op/parity") return { playerList: true };
    throw new Error("unexpected " + url);
  };
  w.exvs2QIcon = (bars, conn) => w.el("span", { class: "qicon", text: bars + conn });
  w.exvs2RegionChip = r => r ? w.el("span", { class: "rc", text: r }) : null; w.exvs2ViaChip = () => null; w.exvs2QNone = () => w.el("span", { text: "-" });
  w.exvs2BarsLegend = () => w.el("div", { class: "legend" }); w.exvs2MountPlayerCounts = () => {}; w.exvs2LoadSuitNames = async () => {};
  w.exvs2SuitDisplay = id => "Suit " + id; w.exvs2GamePicPath = (k, id) => "/api/img/suit/" + id + ".webp";
  w.exvs2PlayersTabs = onShow => { onShow?.("players"); };
  w.exvs2PrivateRoomPrompt = () => {};
  // the real pollVisible (app.js), on a fake timer, so the hidden-tab behavior is the real one
  const timers = [];
  w.setInterval = (f, ms) => { timers.push(f); return timers.length; };
  w.eval(`window.pollVisible = (fn, ms, hiddenMs = 30000) => {
    let last = 0;
    const run = async () => { last = Date.now(); try { await fn(); } catch { } };
    const id = setInterval(() => { if (document.hidden && Date.now() - last < hiddenMs - 500) return; return run(); }, ms);
    document.addEventListener("visibilitychange", () => { if (!document.hidden) run(); });
    return id;
  };`);
  w.eval(fs.readFileSync(parityPath, "utf8"));
  return { w, d, calls, timers, imgs: () => imgs, els: () => els, apiMs: () => apiMs, setTick: t => { tick = t; }, advance: ms => { clock += ms; }, setHidden: v => { hidden = v; }, flush: () => new Promise(r => setTimeout(r, 0)) };
}

(async () => {
  const s = setup(); const { w, d } = s;
  const tbody = d.querySelector("#remote");
  let muts = 0;
  const mo = new w.MutationObserver(recs => { for (const r of recs) muts += r.type === "childList" ? r.addedNodes.length + r.removedNodes.length : 1; });
  mo.observe(tbody, { childList: true, attributes: true, characterData: true, subtree: true });
  const obs = { takeRecords: () => { const n = muts; muts = 0; return { length: n }; } };
  const t0 = performance.now();
  await w.pages.players();
  const first = performance.now() - t0;
  const firstImgs = s.imgs(), firstEls = s.els(), firstMuts = obs.takeRecords().length;
  const rows = tbody.querySelectorAll("tr").length;
  const pollTimer = s.timers[0];
  const apiList = [], times = [], mutList = [], imgList = [], callList = [], elList = [];
  for (let k = 1; k <= R; k++) {
    s.setTick(k); s.advance(10000);
    const a0 = s.apiMs(), c0 = s.calls.length, i0 = s.imgs(), e0 = s.els();
    const a = performance.now();
    await pollTimer();
    times.push(performance.now() - a);
    await s.flush();
    apiList.push(s.apiMs() - a0); elList.push(s.els() - e0); mutList.push(obs.takeRecords().length); imgList.push(s.imgs() - i0); callList.push(s.calls.length - c0);
  }
  const sorted = [...times].sort((a, b) => a - b);
  const med = a => { const x = [...a].sort((p, q) => p - q); return x[Math.floor(x.length / 2)]; };
  const callsByUrl = {};
  for (const u of s.calls.slice(s.calls.length - callList.reduce((p, q) => p + q, 0))) callsByUrl[u] = (callsByUrl[u] || 0) + 1;
  // a refresh in which nothing changed at all (same tick twice)
  s.advance(10000); await pollTimer(); obs.takeRecords(); const i1 = s.imgs(), e1 = s.els();
  s.advance(10000); const m0 = s.calls.length; const z = performance.now(); await pollTimer(); const zt = performance.now() - z; await s.flush();
  const idle = { ms: zt, mutations: obs.takeRecords().length, imgs: s.imgs() - i1, elementsCreated: s.els() - e1, fetches: s.calls.length - m0 };
  // a tab in the background for 10 minutes (a poll every 10 s)
  s.setHidden(true); const h0 = s.calls.length;
  for (let k = 0; k < 60; k++) { s.advance(10000); const f = s.timers[0]; await f(); }
  const hiddenFetches = s.calls.length - h0;
  const out = {
    label, players: N, rows,
    firstPaintMs: +first.toFixed(1), firstPaintImgs: firstImgs, firstPaintElements: firstEls, firstPaintMutations: firstMuts,
    refreshMsMedian: +med(times).toFixed(2), refreshMsP95: +sorted[Math.floor(sorted.length * 0.95)].toFixed(2), fakeApiMsPerRefreshMedian: +med(apiList).toFixed(2), refreshMsMean: +(times.reduce((p, q) => p + q, 0) / times.length).toFixed(2),
    domNodesTouchedPerRefreshMedian: med(mutList), elementsCreatedPerRefreshMedian: med(elList), imgsCreatedPerRefreshMedian: med(imgList), fetchesPerRefreshMedian: med(callList), fetchesByUrl: callsByUrl,
    refreshWithNothingChanged: idle,
    fetchesInTenMinutesHidden: hiddenFetches,
  };
  console.log(JSON.stringify(out, null, 1));
  process.exit(0);
})().catch(e => { console.error(e); process.exit(1); });
