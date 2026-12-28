"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");

const source = fs.readFileSync(path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot", "social.js"), "utf8");

function harness(responses, ownerPilot = 7, opts = {}) {
  const nodes = [], calls = [], message = { hidden: true };
  function el(tag, attrs = {}, ...kids) {
    const node = { tag, ...attrs, kids, append(...items) { this.kids.push(...items); }, after(...items) { this.kids.push(...items); },
      addEventListener() {}, remove() {} };
    nodes.push(node); return node;
  }
  const O = { put(n, ...kids) { n.kids = kids; }, iconBtn() { return null; }, svg() { return null; }, ICON: { search: "" } };
  const context = {
    window: { exvs2Oe: O, confirm: () => opts.confirm !== false }, document: { body: { dataset: { page: "friends" } } },
    location: { search: "", hash: "", pathname: "/friends" }, URLSearchParams, el,
    $: selector => selector === "#friendsmsg" ? message : selector === "#friends-signin" ? null : el("main"),
    navigator: {}, history: {}, banner() {}, busy: (_, action) => action(),
    api: async (url, body) => {
      calls.push({ url, body });
      if (body) {
        if (opts.allowHome && url === "/api/card/friends/home") return opts.homeReply || { ok: true, message: "Your friends list now lives on this server." };
        throw new Error("Unexpected mutation from cached UI");
      }
      if (url === "/api/card/me") return { pilotId: ownerPilot };
      if (url === "/api/card/teams") return { teams: [] };
      return responses.shift()();
    },
  };
  const setup = source.slice(0, source.indexOf("  mine.append(fsec);"))
    + "window.test = {loadFriends,act,setTab:t=>ftab=t,section:fsec,isReadOnly:()=>readOnly}; })();";
  vm.runInNewContext(setup, context);
  function visibleText(n = context.window.test.section) {
    if (!n || typeof n !== "object") return "";
    return [n.text || "", ...(n.kids || []).flat(Infinity).map(visibleText)].join("\n");
  }
  function visibleNodes(n = context.window.test.section) {
    return n && typeof n === "object" ? [n, ...(n.kids || []).flat(Infinity).flatMap(visibleNodes)] : [];
  }
  return { ...context.window.test, nodes, calls, message, text: visibleText, visibleNodes };
}

function outage(change = {}) {
  const payload = {
    ok: false, stale: true, readOnly: true, cachedAtUtc: "2026-12-09T20:00:00Z", cacheAgeSeconds: 5, cacheMaxAgeSeconds: 60,
    me: { friendId: 7 }, cachedFor: { pilotId: 7, tab: "friends", page: 1, pageSize: 25, q: "", sort: "", dir: "" },
    cachedPage: { tab: "friends", page: 1, totalPages: 1, items: [{ pilotId: 777, name: "Synthetic cached friend" }] }, ...change,
  };
  return Object.assign(new Error("Service unavailable"), { status: 502, code: "friends-authority-unavailable", payload });
}
const fail = error => async () => { throw error; };
const fresh = () => ({ enabled: true, configured: true, me: { friendId: 7, name: "Synthetic" },
  page: { items: [], counts: {}, totalPages: 1 } });

test("cached errors show timestamp/outage and no friend or team mutation controls", async () => {
  const h = harness([fail(outage())]);
  await h.loadFriends();
  assert.match(h.text(), /Saved friends: view only/);
  assert.match(h.text(), /Saved at:/);
  assert.match(h.text(), /Friend ID/);
  assert.match(h.text(), /We can't reach the friends service right now\. This is a saved copy and may be out of date\. You can't change friends until it's back\./);
  assert.doesNotMatch(h.text(), /pilot ID|enroll|offline/i);
  assert.equal(h.message.textContent, "Service unavailable");
  assert.equal(h.section.hidden, false);
  assert.equal(h.isReadOnly(), true);
  assert.deepEqual(h.visibleNodes().filter(n => n.tag === "button").map(n => n.text).sort(), ["Copy", "Refresh"]);
  assert.equal(h.visibleNodes().filter(n => n.tag === "form" || n.type === "checkbox").length, 0);
  await h.act("accept", [777]);
  assert.equal(h.calls.filter(c => c.body).length, 0);
});

test("unbound or malformed metadata is not shown as a cached page", async () => {
  for (const change of [{ stale: undefined }, { readOnly: false }, { cachedAtUtc: "invalid" },
    { cacheAgeSeconds: 61 }, { cacheMaxAgeSeconds: 301 }, { cachedFor: { pilotId: 8 } }]) {
    const h = harness([fail(outage(change))]);
    await h.loadFriends();
    assert.equal(h.section.hidden, true);
    assert.doesNotMatch(h.text(), /Saved friends: view only/);
    assert.equal(h.message.textContent, "Service unavailable");
  }
});

test("plain legacy failure remains an error without a stale fallback", async () => {
  const h = harness([fail(Object.assign(new Error("Legacy failure"), { status: 502, code: "registry_down" }))]);
  await h.loadFriends();
  assert.equal(h.section.hidden, true);
  assert.equal(h.message.textContent, "Legacy failure");
});

test("a response for a card that is no longer signed in is not displayed", async () => {
  const h = harness([fail(outage())], 8);
  await h.loadFriends();
  assert.equal(h.section.hidden, true);
  assert.doesNotMatch(h.text(), /Synthetic cached friend/);
});

test("refresh returning a fresh list restores normal controls without retrying writes", async () => {
  const h = harness([fail(outage()), fresh]);
  await h.loadFriends();
  await h.loadFriends();
  assert.equal(h.isReadOnly(), false);
  assert.doesNotMatch(h.text(), /Saved friends: view only/);
  assert.match(h.text(), /Send a friend request/);
  assert.match(h.text(), /Your Friend ID/);
  assert.doesNotMatch(h.text(), /pilot ID/i);
  assert.equal(h.calls.filter(c => c.body).length, 0);
});

test("a stale outgoing page replaces the mixed requests view entirely", async () => {
  const error = outage();
  error.payload.cachedFor.tab = error.payload.cachedPage.tab = "outgoing";
  const h = harness([fresh, fail(error)]);
  h.setTab("requests");
  await h.loadFriends();
  assert.match(h.text(), /Saved list: Outgoing/);
  assert.doesNotMatch(h.text(), /Send a friend request|Accept/);
  assert.equal(h.isReadOnly(), true);
});

test("an older in-flight response cannot replace the returned fresh list", async () => {
  let release;
  const pending = new Promise((_, reject) => { release = () => reject(outage()); });
  const h = harness([() => pending, fresh]);
  const old = h.loadFriends();
  await h.loadFriends();
  release();
  await old;
  assert.equal(h.isReadOnly(), false);
  assert.match(h.text(), /Send a friend request/);
  assert.doesNotMatch(h.text(), /Saved friends: view only/);
});

test("callbacks captured before the outage cannot mutate during cache display or after recovery", async () => {
  const h = harness([fresh, fail(outage()), fresh]);
  await h.loadFriends();
  const oldForm = h.visibleNodes().find(n => n.tag === "form");
  assert.ok(oldForm);
  await h.loadFriends();
  oldForm.onsubmit({ preventDefault() {} });
  await h.act("accept", [777], undefined, 1);
  await h.loadFriends();
  oldForm.onsubmit({ preventDefault() {} });
  await h.act("accept", [777], undefined, 1);
  assert.equal(h.calls.filter(c => c.body).length, 0);
});

function homeUnreachable(message = "Your friends server didn't answer, so nothing changed. Try again in a few minutes.") {
  return Object.assign(new Error(message), {
    status: 503, code: "friends-home-unreachable",
    payload: { error: "friends-home-unreachable", message },
  });
}

test("an unreachable friends home keeps the move button and a plain recovery line", async () => {
  const h = harness([fail(homeUnreachable())]);
  await h.loadFriends();
  assert.equal(h.section.hidden, false);
  assert.match(h.text(), /Your friends server didn't answer\. You can move your friends list to this server\./);
  assert.doesNotMatch(h.text(), /friends-home-unreachable|503|nothing changed/);
  assert.equal(h.message.hidden, true);
  assert.equal(h.isReadOnly(), true);
  assert.deepEqual(h.visibleNodes().filter(n => n.tag === "button").map(n => n.text), ["Move my friends list to this server"]);
  assert.equal(h.visibleNodes().filter(n => n.tag === "form" || n.type === "checkbox").length, 0);
});

test("moving from the unreachable-home view asks once, then posts the existing home move", async () => {
  const h = harness([fail(homeUnreachable()), fresh], 7, { allowHome: true });
  await h.loadFriends();
  const btn = h.visibleNodes().find(n => n.tag === "button" && n.text === "Move my friends list to this server");
  assert.ok(btn);
  await btn.onclick({ currentTarget: btn });
  assert.deepEqual(h.calls.filter(c => c.body).map(c => c.url), ["/api/card/friends/home"]);
  assert.equal(h.isReadOnly(), false);
  assert.match(h.text(), /Send a friend request/);
});

test("cancelling the unreachable-home move leaves the list unmoved", async () => {
  const h = harness([fail(homeUnreachable())], 7, { allowHome: true, confirm: false });
  await h.loadFriends();
  const btn = h.visibleNodes().find(n => n.tag === "button" && n.text === "Move my friends list to this server");
  await btn.onclick({ currentTarget: btn });
  assert.equal(h.calls.filter(c => c.body).length, 0);
  assert.match(h.text(), /You can move your friends list to this server/);
});

test("other list failures still hide the Friends section", async () => {
  const h = harness([fail(Object.assign(new Error("Your friends list couldn't be moved right now. Try again in a few minutes."),
    { status: 409, code: "friends-home-refused" }))]);
  await h.loadFriends();
  assert.equal(h.section.hidden, true);
  assert.equal(h.message.textContent, "Your friends list couldn't be moved right now. Try again in a few minutes.");
  assert.doesNotMatch(h.text(), /Move my friends list to this server/);
});

test("a saved copy for an unreachable home offers the same move and drops the can't-change wording", async () => {
  const error = outage();
  error.status = 503;
  error.code = "friends-home-unreachable";
  error.message = "Your friends server didn't answer, so nothing changed. Try again in a few minutes.";
  const h = harness([fail(error)]);
  await h.loadFriends();
  assert.match(h.text(), /Saved friends: view only/);
  assert.match(h.text(), /Your friends server didn't answer\. This is a saved copy and may be out of date\. You can move your friends list to this server\./);
  assert.doesNotMatch(h.text(), /You can't change friends until it's back/);
  assert.equal(h.message.hidden, true);
  assert.deepEqual(h.visibleNodes().filter(n => n.tag === "button").map(n => n.text).sort(),
    ["Copy", "Move my friends list to this server", "Refresh"]);
});

test("the actual API helper preserves failure status and envelope without retrying", async () => {
  const app = fs.readFileSync(path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot", "app.js"), "utf8");
  const start = app.indexOf("async function api("), end = app.indexOf("\n//", start);
  const error = outage();
  let calls = 0;
  const api = vm.runInNewContext("(" + app.slice(start, end) + ")", {
    csrfToken: () => "", errorText: () => "Service unavailable",
    fetch: async () => { calls++; return { ok: false, status: 502, json: async () => error.payload }; },
  });
  await assert.rejects(api("/api/card/friends"), e => e.status === 502 && e.payload === error.payload);
  assert.equal(calls, 1);
});
