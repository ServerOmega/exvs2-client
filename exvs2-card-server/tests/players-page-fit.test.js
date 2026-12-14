"use strict";
// [2026-12-13 players fit] The Players page tables stay inside their card at every window width.
// Run: node --test exvs2-card-server/tests/players-page-fit.test.js
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const www = path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
const html = fs.readFileSync(path.join(www, "players.html"), "utf8");
const css = fs.readFileSync(path.join(www, "parity.css"), "utf8");
const js = fs.readFileSync(path.join(www, "parity.js"), "utf8");

// the body of the @container plfit block with this max width
const container = max => {
  const at = css.indexOf("@container plfit (max-width: " + max + "px)");
  assert.ok(at >= 0, "container query " + max + "px");
  let i = css.indexOf("{", at), depth = 0;
  for (let j = i; j < css.length; j++) {
    if (css[j] === "{") depth++;
    else if (css[j] === "}" && --depth === 0) return css.slice(i + 1, j);
  }
  throw new Error("unbalanced");
};

test("both Players tables sit in a .plfit wrapper and have the merged Versions column", () => {
  assert.equal((html.match(/<div class="plfit"><table/g) || []).length, 2);
  assert.match(html, /<div class="plfit"><table class="tbl" id="pltbl">/);
  assert.match(html, /<div class="plfit"><table class="tbl plheretbl">/);
  assert.equal((html.match(/<th class="plvers">Versions<\/th>/g) || []).length, 2);
  assert.equal((html.match(/<th class="plcli">Client<\/th><th class="plgame">Game<\/th>/g) || []).length, 2);
  // the wrapper closes right after its table
  assert.equal((html.match(/<\/table><\/div>/g) || []).length >= 2, true);
});

test("the wrapper is a size container that clips sideways overflow inside the card", () => {
  assert.match(css, /\.plfit \{[^}]*container: plfit \/ inline-size;[^}]*max-width: 100%;[^}]*overflow-x: auto;/);
  assert.match(css, /\.plfit > table \{ width: 100%; max-width: 100%; \}/);
});

test("long status room lines and connection badges wrap inside their cell", () => {
  assert.match(css, /\.plfit td\.plstate \.pill, \.plfit td\.plstate button, \.plfit td\.plstate \.linkbtn \{ white-space: normal;/);
  assert.match(css, /\.plfit \.badges \{ display: inline-flex; flex-wrap: wrap;/);
});

test("version strings are shortened with an ellipsis and carry the full text as a tooltip", () => {
  assert.match(css, /\.plfit td\.ver \{ max-width: [^;]+; overflow: hidden; text-overflow: ellipsis; \}/);
  assert.match(css, /\.plfit td\.plvers span \{ display: block; max-width: [^;]+; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;/);
  assert.match(js, /const ver = \(v, col = ""\) => el\("td", \{[^}]*title: v && v !== "unknown" \? v : null/);
  assert.match(js, /class: "plvers"[^}]*title: `Client: \$\{c \|\| "unknown"\}/);
  // each row of both tables gets the merged Versions cell after Client and Game
  assert.equal((js.match(/\(\) => versCell\(p\)/g) || []).length, 2);   // one per row builder
});

test("medium panels merge Client and Game into Versions; the smallest panels stack each row with labels", () => {
  const mid = container(1040);
  assert.match(mid, /\.plfit \.plcli, \.plfit \.plgame \{ display: none; \}/);
  assert.match(mid, /\.plfit \.plvers \{ display: table-cell; \}/);
  const small = container(700);
  assert.match(small, /\.plfit > table, \.plfit tbody, \.plfit tr, \.plfit td \{ display: block;/);
  assert.match(small, /\.plfit thead \{ display: none; \}/);
  assert.match(small, /content: attr\(data-label\)/);
  // stacked rows show Client and Game again and hide the merged column
  assert.match(small, /\.plfit \.plcli, \.plfit \.plgame, \.plfit \.plsuit, \.plfit \.pllevel \{ display: block; \}/);
  assert.match(small, /\.plfit \.plvers \{ display: none; \}/);
});

test("the grade plate scales down on medium panels", () => {
  assert.match(container(1240), /\.plfit \.plplate \{ height: 24px;/);
  assert.match(container(860), /\.plfit \.plplate \{ height: 22px;/);
});

test("every Players cell names its column for the stacked labels, copied from the translated header", () => {
  for (const label of ["Player", "Status", "Mode", "Connection", "Server"]) assert.ok(js.includes('"data-label": "' + label + '"'), label);
  for (const label of ["Favorite suit", "Class/Grade", "Level", "Versions"]) assert.ok(js.includes('"data-label": "' + label + '"'), label);
  assert.match(js, /"data-label": col === " plgame" \? "Game" : "Client"/);
  assert.match(js, /const plFitLabels = tbody =>/);
  assert.equal((js.match(/plFitLabels\(\$\("#(remote|here)"\)\)/g) || []).length, 2);
});

test("Server tab: the browser's rows may wrap at narrow widths and the card scrolls sideways instead of clipping", () => {
  assert.match(css, /\.srvbrowser \{ overflow-x: auto; \}/);
  assert.match(css, /@media \(max-width: 1100px\) \{\s*\.srvbrowser \.srvlist \.tbl tr\.srvrow td, \.srvbrowser \.srvtbl tr\.srvrow td \{ white-space: normal; \}/);
});
