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
  assert.match(js, /plInMatch\(p\) \? \{ inmatch: "1", "inmatch-label": /);
  assert.equal((js.match(/data: plRowData\(p\)/g) || []).length, 2);
});

test("Large tiles have no placeholder suit art: no silhouette, and the dash cell is hidden", () => {
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.doesNotMatch(css, /plmode-large td\.plsuit:not\(:has\(img\)\) \{[^}]*svg/);
  assert.match(css, /\.plfit table\.plmode-large td\.plsuit\.plsuit-none \{ display: none; \}/);
  assert.match(js, /class: "plsuit plsuit-none"/);
});

// [2026-12-17 medium cards] Medium view: two-panel cards (dark name bar, status pill, connection and class on the left;
// favorite suit picture on the right). Large and Compact keep their own rules.
test("Medium cards: two-panel layout with the name bar and the suit panel on the right", () => {
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.match(css, /\.plfit table\.plmode-medium > tbody \{ display: grid; grid-template-columns: repeat\(auto-fill/);
  assert.match(css, /\.plfit table\.plmode-medium td\[data-label="Player"\] \{ grid-column: 1 \/ 4; grid-row: 1;[^}]*background: #01080d/);
  assert.match(css, /\.plfit table\.plmode-medium > tbody > tr > td\.plsuit \{ grid-column: 4; grid-row: 1 \/ span 4;/);
  assert.match(css, /\.plfit table\.plmode-medium td\.plmode, .*td\[data-label="Mode"\].*grid-column: 1; grid-row: 4;/);
  assert.match(css, /\.plfit table\.plmode-medium > tbody \{[^}]*grid-auto-rows: 1fr;/);
  assert.match(js, /class: "plmode", "data-label": "Mode"/);
});

test("Medium cards: no favorite suit means no right panel and no placeholder", () => {
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.match(css, /\.plfit table\.plmode-medium td\.plsuit\.plsuit-none \{ display: none; \}/);
  assert.match(css, /\.plfit table\.plmode-medium > tbody > tr:has\(> td\.plsuit-none\) \{ grid-template-columns: auto minmax\(0, 1fr\) auto; \}/);
  const block = css.slice(css.indexOf("[2026-12-17 medium cards]"));
  assert.doesNotMatch(block, /svg|silhouette|placeholder/i);
});

test("Medium cards: rows say their state so the status pill can be colored; At this Client status is a span too", () => {
  const PL_ACTIVITY = { menu: "Main menu", practice: "Practice" };
  global.window = {};
  const f = new Function("PL_ACTIVITY", js.slice(js.indexOf("const plInMatch = "), js.indexOf("// the value a player sorts by")) + "\nreturn { plStateKey, plRowData };")(PL_ACTIVITY);
  assert.equal(f.plStateKey({ state: "in_match" }), "in_match");
  assert.equal(f.plStateKey({ state: "idle", activity: "menu" }), "menu");
  assert.equal(f.plStateKey({ state: "searching", activity: "menu" }), "searching");
  assert.equal(f.plStateKey({ state: "idle", activity: "weird stuff!" }), "idle");
  assert.equal(f.plStateKey({ state: "Weird State!" }), "weirdstate");
  assert.deepEqual(f.plRowData({ state: "in_match" }), { inmatch: "1", "inmatch-label": "Matched", state: "in_match" });
  assert.deepEqual(f.plRowData({ state: "searching" }), { inmatch: null, "inmatch-label": null, state: "searching" });
  assert.match(js, /el\("td", \{ "data-label": "Status", title: plInMatch\(p\) \? PL_MATCHED_TIP : null \}, el\("span", \{ text: plActivityWord\(p\)/);
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.match(css, /tr\[data-state="in_match"\] td\[data-label="Status"\] > span:first-child/);
});

test("Medium cards: long server names ellipsize with a tooltip, and the class badge keeps a fixed width", () => {
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.match(css, /\.plfit table\.plmode-medium td\[data-label="Server"\] \.plsrvname \{[^}]*text-overflow: ellipsis;[^}]*white-space: nowrap;/);
  assert.match(css, /\.plfit table\.plmode-medium td\.plclass \.plplate, .*\.clschip \{ flex: 0 0 76px; width: 76px;/);
  assert.match(js, /class: "plsrvname", text: label, title: label/);
});

test("Medium cards: in-match cards slide as a whole, cells stay in place; narrow panels keep the card layout", () => {
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.match(css, /\.plfit table\.plmode-medium > tbody > tr\[data-inmatch="1"\] > td \{ transform: none; \}/);
  assert.match(css, /@container plfit \(max-width: 700px\) \{\s*\.plfit table\.plmode-medium > tbody \{ display: grid;/);
});

// [2026-12-17] Players in a match are dimmed but keep their colors (no gray).
test("in-match player cards keep their color and are only slightly dimmed", () => {
  const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
  assert.match(css, /\.plfit table > tbody > tr\[data-inmatch="1"\] \{ opacity: \.45; \}/);
  assert.doesNotMatch(css, /grayscale/);
});
