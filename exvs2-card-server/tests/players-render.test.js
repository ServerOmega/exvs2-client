"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { El, makeDocument, elFactory } = require("./fakedom.js");

Object.defineProperty(El.prototype, "nextSibling", { get() {
  const siblings = this.parentNode?.children || [];
  return siblings[siblings.indexOf(this) + 1] || null;
} });
Object.defineProperty(El.prototype, "options", { get() { return this.children; } });
El.prototype.insertBefore = function (node, next) {
  if (!next) { this.append(node); return node; }
  node.remove();
  const index = this.children.indexOf(next);
  assert.ok(index >= 0);
  this.children.splice(index, 0, node); node.parentNode = this;
  return node;
};

const source = fs.readFileSync(path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot", "parity.js"), "utf8");
const players = [
  { name: "Estimated", p2pMs: 123.4, p2pMeasured: false, bars: 4, level: 10, region: "JP" },
  { name: "Measured", p2pMs: 45, p2pMeasured: true, p2pAgeSeconds: 10, bars: 5, level: 20, region: "NA" },
  { name: "Older sample", p2pMs: 80.6, p2pMeasured: true, p2pAgeSeconds: 180, bars: 3, level: 30, region: "EU" },
  { name: "No measurement", bars: 2 },
  { name: "Zero estimate", p2pMs: 0, p2pMeasured: false, bars: 1 },
].map((p, index) => ({ state: index === 1 ? "in_match" : "idle", activity: "menu", mode: "mix", ...p }));

async function render(view, sort, dir, list = players) {
  const document = makeDocument("players"), el = elFactory(document);
  for (const id of ["plfilters", "srvsum", "srvtitle", "srvmsg", "plsrvlegend", "listoff", "plsubtabs", "plview"])
    document.add("div", id);
  for (const id of ["plserver", "plsort"]) document.add("select", id);
  document.add("input", "plon"); document.add("button", "plsave"); document.add("button", "plsortdir");
  const table = document.add("table", "pltbl");
  document.add("tbody", "remote", table);
  const here = document.add("table", "heretable"); here.className = "plheretbl";
  document.add("tbody", "here", here);
  const panel = document.add("div", "herepanel"); panel.setAttribute("data-plpanel", "here"); panel.hidden = true;
  const storage = { "exvs2.players.view": view, "exvs2.players.sort": sort, "exvs2.players.sortDir": dir < 0 ? "desc" : "asc" };
  const context = {
    document, el, pages: {}, status: { operatorAccess: true, signedInCard: false },
    window: { addEventListener() {}, exvs2MountPlayerCounts() {}, exvs2QIcon: () => el("span", { text: "bars" }) },
    localStorage: { getItem: key => storage[key] ?? null, setItem: (key, value) => { storage[key] = String(value); } },
    location: { search: "", hash: "", pathname: "/players" }, history: { replaceState() {} },
    URLSearchParams, console, setTimeout, clearTimeout, pollVisible() {},
    $: selector => document.querySelector(selector), $$: selector => document.querySelectorAll(selector),
    api: async url => {
      if (url === "/api/op/servers") return { servers: [{ id: "s1", label: "Server A", active: true }] };
      if (url === "/api/op/servers/s1/players") return { state: "online", players: list };
      if (url === "/api/players") return { enabled: true, here: [], server: { players: list } };
      if (url === "/api/op/parity") return { playerList: true };
      if (url === "/api/room/current") return { rooms: [] };
      if (url === "/api/classplates") return { ready: false };
      if (url === "/api/op/crossmatch") return { servers: {} };
      throw new Error("Unexpected request: " + url);
    },
  };
  vm.createContext(context);
  vm.runInContext(source, context);
  await context.pages.players();
  return { document, table, body: document.getElementById("remote") };
}

for (const view of ["compact", "medium", "large"]) {
  for (const sort of ["", "name", "status", "mode", "bars", "cls", "level", "region", "server"]) {
    for (const dir of [1, -1]) {
      test(`${view} / ${sort || "usual order"} / ${dir}: renders P2P player rows without a global L`, async () => {
        const { table, body } = await render(view, sort, dir);
        assert.ok(table.classList.contains("plmode-" + view));
        assert.equal(body.children.length, players.length);
        assert.match(body.textContent, /~123 ms P2P/);
        assert.match(body.textContent, /45 ms P2P/);
        assert.match(body.textContent, /81 ms P2P/);
        assert.match(body.textContent, /~0 ms P2P/);
        const estimates = body.querySelectorAll(".plp2pest");
        assert.equal(estimates.length, 2);
        assert.match(estimates[0].getAttribute("title"), /Estimated from both players/);
        const aged = body.querySelectorAll(".plp2p").find(node => node.textContent === "81 ms P2P");
        assert.match(aged.getAttribute("title"), /3 min ago/);
      });
    }
  }
}

test("legacy rows without P2P estimates still render", async () => {
  const { body } = await render("compact", "", 1, [{ name: "Legacy", state: "idle" }]);
  assert.equal(body.children.length, 1);
  assert.match(body.textContent, /Legacy/);
  assert.equal(body.querySelectorAll(".plp2p").length, 0);
});
