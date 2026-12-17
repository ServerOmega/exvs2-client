"use strict";
// Profile viewer: Friend ID (pilot id), Add friend states, and the Friends nav badge.
// Run: node --test exvs2-card-server/tests/profile-friend.test.js
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");
const { makeDocument, elFactory } = require("./fakedom.js");

const WWW = path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
const src = f => fs.readFileSync(path.join(WWW, f), "utf8");
const tick = () => new Promise(r => setImmediate(r));
async function settle() { for (let i = 0; i < 30; i++) await tick(); }
function slice(s, from, to) { const a = s.indexOf(from), b = s.indexOf(to, a); assert.ok(a >= 0 && b > a, from); return s.slice(a, b); }

const PROFILE = { found: true, mine: false, shared: true, name: "OTHER", pilotId: 4242, level: 3, favorites: [], topSuits: [], recent: [] };

function list(tab, items, me, extra) {
  return Object.assign({
    enabled: true, configured: true, down: false,
    me: { friendId: me },
    page: { tab, page: 1, totalPages: 1, total: items.length, items, counts: { friends: 0, incoming: 0, outgoing: 0, blocked: 0 } },
  }, extra || {});
}

function profileHarness({ profile = PROFILE, me = 7, lists, pages, request, act, friendsError, copied } = {}) {
  const app = src("app.js");
  const doc = makeDocument("players");
  const el = elFactory(doc);
  const calls = [];
  const code = [
    slice(app, "async function openProfile(", "// [2026-11-23] \"1 battle\""),
    slice(app, "// [2026-12-08 profile] The shared picture helper", "window.exvs2MarkProfileLinks"),
  ].join("\n");
  const api = async (url, body) => {
    calls.push({ url, body });
    if (url.startsWith("/api/profile?")) return typeof profile === "function" ? profile(url) : profile;
    if (url.startsWith("/api/card/friends?")) {
      if (friendsError) throw friendsError;
      const q = new URL(url, "http://local").searchParams;
      const tab = q.get("tab");
      const page = q.get("page") || "1";
      if (pages) return pages(tab, page);
      const items = (lists && lists[tab]) || [];
      return list(tab, items, me);
    }
    if (url === "/api/card/friends/request") return typeof request === "function" ? request(body) : request;
    if (url === "/api/card/friends/act") return typeof act === "function" ? act(body) : act;
    throw new Error("unexpected " + url);
  };
  const ctx = {
    document: doc, window: {}, el, api, URLSearchParams, console,
    navigator: { clipboard: { writeText: async t => { if (copied) copied.push(t); } } },
    fetch: async () => ({ ok: true, json: async () => [] }),
    regionChip: r => el("span", { text: r }), exvs2ClassName: () => "Pilot",
  };
  ctx.window.exvs2ClassName = ctx.exvs2ClassName;
  vm.createContext(ctx);
  vm.runInContext(code, ctx);
  return { doc, calls, ctx };
}

function dialog(h) { return h.doc.querySelector("dialog.pf"); }
function text(h) { return dialog(h).textContent; }

test("profile shows the Friend ID from the profile and copies it", async () => {
  const copied = [];
  const h = profileHarness({ copied, lists: {} });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  const d = dialog(h);
  assert.match(text(h), /Friend ID/);
  assert.equal(d.querySelector("code").textContent, "4242");
  d.querySelector(".pfx-copy").click(); await settle();
  assert.deepEqual(copied, ["4242"]);
  assert.match(text(h), /Copied\./);
});

test("profile shows the pilot the click already had when the profile has none", async () => {
  const h = profileHarness({ profile: Object.assign({}, PROFILE, { pilotId: null }), lists: {} });
  await h.ctx.openProfile({ name: "OTHER", pilot: "88001" }); await settle();
  assert.equal(dialog(h).querySelector("code").textContent, "88001");
  assert.match(h.calls.map(c => c.url).join("\n"), /pilot=88001/);
});

test("profile omits the Friend ID when neither the profile nor the click has one", async () => {
  const h = profileHarness({ profile: Object.assign({}, PROFILE, { pilotId: null }) });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  assert.equal(dialog(h).querySelector(".pfx-idrow"), null);
  assert.equal(dialog(h).querySelector(".pfx-friend"), null);
  assert.equal(h.calls.filter(c => c.url.startsWith("/api/card/friends")).length, 0);
});

test("your own profile shows the Friend ID and no Add friend button", async () => {
  const h = profileHarness({ profile: Object.assign({}, PROFILE, { mine: true, pilotId: 7 }) });
  await h.ctx.openProfile({ name: "ME" }); await settle();
  assert.equal(dialog(h).querySelector("code").textContent, "7");
  assert.equal(dialog(h).querySelector(".pfx-friend"), null);
  assert.doesNotMatch(text(h), /Add friend/);
});

test("Add friend is hidden when the pilot is your own Friend ID", async () => {
  const h = profileHarness({ profile: Object.assign({}, PROFILE, { pilotId: 7 }), me: 7, lists: {} });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  assert.equal(dialog(h).querySelector("code").textContent, "7");
  assert.equal(dialog(h).querySelector(".pfx-friend"), null);
});

test("Add friend states: none, already friends, request sent, incoming, blocked", async () => {
  const open = async (lists) => {
    const h = profileHarness({ lists });
    await h.ctx.openProfile({ name: "OTHER" }); await settle();
    return h;
  };
  const none = await open({});
  assert.equal(dialog(none).querySelector(".pfx-add").textContent, "Add friend");
  const friends = await open({ friends: [{ pilotId: 4242, kind: "friend" }] });
  assert.match(text(friends), /Already friends/);
  assert.equal(dialog(friends).querySelector(".pfx-add"), null);
  const sent = await open({ outgoing: [{ pilotId: 4242, kind: "outgoing" }] });
  assert.match(text(sent), /Request sent/);
  assert.equal(dialog(sent).querySelector(".pfx-add"), null);
  const incoming = await open({ incoming: [{ pilotId: 4242, kind: "incoming" }] });
  assert.match(text(incoming), /Sent you a request/);
  assert.equal(dialog(incoming).querySelector(".pfx-add").textContent, "Accept");
  const blocked = await open({ blocked: [{ pilotId: 4242, kind: "blocked" }] });
  assert.match(text(blocked), /You blocked this player\./);
  assert.equal(dialog(blocked).querySelector(".pfx-add"), null);
});

test("Add friend sends a request and shows Request sent", async () => {
  const h = profileHarness({ lists: {}, request: { ok: true, result: "Sent", message: "Request sent. You become friends when they accept (or send you one)." } });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  dialog(h).querySelector(".pfx-add").click(); await settle();
  const sent = h.calls.filter(c => c.url === "/api/card/friends/request");
  assert.equal(sent.length, 1);
  assert.equal(JSON.stringify(sent[0].body), JSON.stringify({ friendId: "4242" }));
  assert.match(text(h), /Request sent/);
  assert.equal(dialog(h).querySelector(".pfx-add"), null);
});

test("a refused request shows one line and leaves Add friend", async () => {
  const h = profileHarness({ lists: {}, request: { ok: false, result: "RefusedBlocked", message: "That player has blocked you." } });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  dialog(h).querySelector(".pfx-add").click(); await settle();
  assert.match(text(h), /That player has blocked you\./);
  assert.equal(dialog(h).querySelector(".pfx-add").textContent, "Add friend");
});

test("a failed request shows the error on one line", async () => {
  const h = profileHarness({ lists: {}, request: () => { throw Object.assign(new Error("The matchmaker didn't answer. Try again in a moment."), { status: 502 }); } });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  dialog(h).querySelector(".pfx-add").click(); await settle();
  assert.match(dialog(h).querySelector(".pfx-frienderr").textContent, /The matchmaker didn't answer/);
});

test("Accept uses the existing accept action and then says Already friends", async () => {
  const h = profileHarness({
    lists: { incoming: [{ pilotId: 4242, kind: "incoming" }] },
    act: { ok: true, results: [{ friendId: 4242, ok: true, result: "Accepted", message: "Accepted." }] },
  });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  dialog(h).querySelector(".pfx-add").click(); await settle();
  const act = h.calls.filter(c => c.url === "/api/card/friends/act");
  assert.equal(act.length, 1);
  assert.equal(JSON.stringify(act[0].body), JSON.stringify({ op: "accept", pilotIds: [4242] }));
  assert.match(text(h), /Already friends/);
});

test("signed out hides Add friend", async () => {
  const h = profileHarness({ friendsError: Object.assign(new Error("Sign in with your card first."), { status: 401 }) });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  assert.equal(dialog(h).querySelector("code").textContent, "4242");
  assert.equal(dialog(h).querySelector(".pfx-friend"), null);
});

test("a friend past the first page is still Already friends", async () => {
  const h = profileHarness({
    pages: (tab, page) => list(tab, tab === "friends" && page === "2" ? [{ pilotId: 4242, kind: "friend" }] : [{ pilotId: 9, kind: "friend" }], 7, { page: { tab, page: Number(page), totalPages: 2, total: 2, items: tab === "friends" && page === "2" ? [{ pilotId: 4242, kind: "friend" }] : [{ pilotId: 9, kind: "friend" }], counts: { friends: 2, incoming: 0, outgoing: 0, blocked: 0 } } }),
  });
  await h.ctx.openProfile({ name: "OTHER" }); await settle();
  assert.match(text(h), /Already friends/);
});

test("Friends nav badge shows the incoming count and clears it", async () => {
  const app = src("app.js");
  const doc = makeDocument("players");
  const el = elFactory(doc);
  const link = el("a", { href: "/friends" }, el("b", { text: "Friends" }));
  doc.body.append(link);
  let incoming = 3;
  const api = async url => {
    assert.match(url, /\/api\/card\/friends\?tab=incoming/);
    return list("incoming", [], 7, { page: { tab: "incoming", page: 1, totalPages: 1, total: incoming, items: [], counts: { friends: 0, incoming, outgoing: 0, blocked: 0 } } });
  };
  const ctx = { document: doc, window: { pollVisible() {} }, el, api, console, CustomEvent };
  vm.createContext(ctx);
  vm.runInContext(slice(app, "function paintFriendBadge(", "function renderNav("), ctx);
  ctx.watchFriendRequests(); await settle();
  assert.equal(link.querySelector(".nav-badge").textContent, "3");
  assert.equal(link.querySelector(".nav-badge").getAttribute("title"), "Incoming friend requests");
  doc.dispatchEvent({ type: "exvs2:friend-counts", detail: { incoming: 0 } });
  assert.equal(link.querySelector(".nav-badge"), null);
  incoming = 2;
  doc.dispatchEvent({ type: "exvs2:friend-counts-refresh" }); await settle();
  assert.equal(link.querySelector(".nav-badge").textContent, "2");
  ctx.paintFriendBadge(0);
  assert.equal(link.querySelector(".nav-badge"), null);
});

test("match history names carry the pilot id into the profile link", () => {
  const js = src("cardplay.js");
  assert.match(js, /"data-ppilot": human && f && \/\^\[1-9\]\[0-9\]\{0,9\}\$\/\.test\(String\(f\.pilotId/);
  assert.match(src("social.js"), /exvs2:friend-counts/);
});
