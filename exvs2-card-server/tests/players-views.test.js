"use strict";
// [2026-12-17 player views] Players page sort (file-browser style) and the keyed table's row data (in a match).
// Run: node --test exvs2-card-server/tests/players-views.test.js
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const www = path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
const js = fs.readFileSync(path.join(www, "parity.js"), "utf8");
const region = (src, name) => {
  const a = src.indexOf("// " + name + ":begin"), b = src.indexOf("// " + name + ":end");
  assert.ok(a >= 0 && b > a, name + " region");
  return src.slice(a, b);
};
const store = {};
global.localStorage = { getItem: k => (k in store ? store[k] : null), setItem: (k, v) => { store[k] = String(v); } };
const PL_MODE = { class: "Class", mix: "Mix Match" };
const CLASS = { 1: "Pilot", 2: "Valiant", 3: "Ace", 4: "Extreme" };
const plModeText = p => PL_MODE[String(p.mode || "").toLowerCase()] || p.mode || "";
const v = new Function("PL_MODE", "CLASS", "plModeText", region(js, "plView") + "\nreturn { PL_VIEWS, PL_SORTS, plView, plSortRows, plSortValue };")(PL_MODE, CLASS, plModeText);

const rows = [
  { p: { name: "bravo", state: "searching", mode: "mix", bars: 3, classId: 4, grade: 2, level: 50, region: "JP" }, serverLabel: "East" },
  { p: { name: "Alpha", state: "in_match", mode: "class", bars: 4, classId: 2, grade: 9, level: 300, region: "NA" }, serverLabel: "West" },
  { p: { name: "charlie", state: "idle", mode: "", bars: 1, classId: 0, level: 0 }, serverLabel: null },
];
const names = r => r.map(x => x.p.name);

test("no sort keeps the usual order", () => {
  assert.deepEqual(names(v.plSortRows(rows, "", 1)), ["bravo", "Alpha", "charlie"]);
});
test("names sort without case, and reverse", () => {
  assert.deepEqual(names(v.plSortRows(rows, "name", 1)), ["Alpha", "bravo", "charlie"]);
  assert.deepEqual(names(v.plSortRows(rows, "name", -1)), ["charlie", "bravo", "Alpha"]);
});
test("numbers sort as numbers and empty values stay last both ways", () => {
  assert.deepEqual(names(v.plSortRows(rows, "level", -1)), ["Alpha", "bravo", "charlie"]);
  assert.deepEqual(names(v.plSortRows(rows, "level", 1)), ["bravo", "Alpha", "charlie"]);
  assert.deepEqual(names(v.plSortRows(rows, "cls", -1)), ["bravo", "Alpha", "charlie"]);
  assert.deepEqual(names(v.plSortRows(rows, "region", 1)), ["bravo", "Alpha", "charlie"]);
  assert.deepEqual(names(v.plSortRows(rows, "server", -1)), ["Alpha", "bravo", "charlie"]);
});
test("status puts players in a match first; match type uses the shown words", () => {
  assert.deepEqual(names(v.plSortRows(rows, "status", 1)), ["Alpha", "bravo", "charlie"]);
  assert.deepEqual(names(v.plSortRows(rows, "mode", 1)), ["Alpha", "bravo", "charlie"]);
});
test("the sort menu has every column the user asked for", () => {
  assert.deepEqual(Object.values(v.PL_SORTS), ["Usual order", "Player", "Status", "Match type", "Connection", "Class/Grade", "Level", "Region", "Server"]);
});
test("view and sort are remembered, bad values fall back", () => {
  assert.equal(v.plView.mode, "compact");
  v.plView.mode = "large"; assert.equal(v.plView.mode, "large");
  v.plView.mode = "huge"; assert.equal(v.plView.mode, "large");
  v.plView.sort = "level"; v.plView.dir = -1;
  assert.equal(v.plView.sort, "level"); assert.equal(v.plView.dir, -1);
  store["exvs2.players.sort"] = "nonsense"; assert.equal(v.plView.sort, "");
});

test("in-match rows get data-inmatch and a translated tag; others clear it", () => {
  const src = region(js, "plKeyedTable");
  assert.match(src, /if \(it\.data\) for \(const k in it\.data\)/);
  assert.match(js, /const plRowData = p => plInMatch\(p\) \? \{ inmatch: "1", "inmatch-label": /);
  assert.equal((js.match(/data: plRowData\(p\)/g) || []).length, 2);
});

test("Large tiles have no placeholder suit art: no silhouette, and the dash cell is hidden", () => {
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.doesNotMatch(css, /plmode-large td\.plsuit:not\(:has\(img\)\) \{[^}]*svg/);
  assert.match(css, /\.plfit table\.plmode-large td\.plsuit\.plsuit-none \{ display: none; \}/);
  assert.match(js, /class: "plsuit plsuit-none"/);
});
