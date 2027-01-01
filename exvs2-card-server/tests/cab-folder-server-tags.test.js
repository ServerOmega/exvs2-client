"use strict";
// [2026-12-13] Cabs: Folder row + Open folder menu button. Players: Server column tags (Your server / Cross-server / Not linked) and legend.
// Run: node --test exvs2-card-server/tests/cab-folder-server-tags.test.js
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const www = path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
const js = fs.readFileSync(path.join(www, "parity.js"), "utf8");
const html = fs.readFileSync(path.join(www, "players.html"), "utf8");
const css = fs.readFileSync(path.join(www, "parity.css"), "utf8") + fs.readFileSync(path.join(www, "cabs.css"), "utf8");
const region = name => {
  const a = js.indexOf("// " + name + ":begin"), b = js.indexOf("// " + name + ":end");
  assert.ok(a >= 0 && b > a, name + " region");
  return js.slice(a, b);
};
const { cabFolderShort } = new Function(region("cabFolderShort") + "\nreturn { cabFolderShort };")();
const { plServerTag, PL_SERVER_TAGS } = new Function(region("plServerTag") + "\nreturn { plServerTag, PL_SERVER_TAGS };")();

test("a short folder path is shown as is", () => {
  assert.equal(cabFolderShort("E:\\Games\\EXVS2IB_V29"), "E:\\Games\\EXVS2IB_V29");
  assert.equal(cabFolderShort(""), "");
  assert.equal(cabFolderShort(null), "");
});

test("a long folder path is shortened in the middle with an ellipsis and keeps both ends", () => {
  const full = "E:\\Games\\Mobile_Suit_Gundam_Extreme_Vs._2_Infinite_Boost\\EXVS2IB_V29";
  const s = cabFolderShort(full);
  assert.ok(s.length <= 40, s);
  assert.ok(s.includes("…"));
  assert.ok(s.startsWith("E:\\Games"), s);
  assert.ok(s.endsWith("\\EXVS2IB_V29"), s);
  const linux = "/home/someone/Downloads/Mobile_Suit_Gundam_Extreme_Vs._2_Infinite_Boost/EXVS2IB_V29";
  const l = cabFolderShort(linux);
  assert.ok(l.length <= 40 && l.startsWith("/home/") && l.endsWith("/EXVS2IB_V29"), l);
  assert.equal(cabFolderShort(full, 20).length, 20);
});

test("the cab card has a Folder row under Matchmaking with the path as tooltip, and clicking opens the folder", () => {
  assert.match(js, /el\("span", \{ class: "chip-l", text: "Matchmaking" \}\), r\.server, el\("span", \{ class: "chip-l", text: "Folder" \}\), r\.folderChip, r\.runner\)/);
  assert.match(js, /r\.folderChip = el\("button", \{ type: "button", class: "chip cabfolder", translate: "no", onclick: ev => \{[^}]*openCabFolder\(r, ev\.currentTarget\)/);
  assert.match(js, /setText\(r\.folderChip, cabFolderShort\(folderPath\)\)\) \{ r\.folderChip\.title = folderPath;/);
  assert.match(js, /api\("\/api\/op\/cabs\/open-folder", \{ name: r\.id \}\)/);
  // same pill style as the other rows (the shared .chip), no shine or tilt added
  assert.match(css, /\.cabcard-chips \.cabfolder:disabled \{/);
  assert.doesNotMatch(css.match(/\.cabcard-chips \.cabfolder[^}]*\}/g).join(""), /transform|animation|gradient|font-family/);
});

test("the ... menu has Open folder near the top and Remove folder stays last and red", () => {
  const menu = js.slice(js.indexOf("r.menu = el(\"div\", { class: \"cab-menu\""), js.indexOf("r.menu.addEventListener"));
  const order = ["r.openFolder,", "item(\"Change card…\"", "Change seat", "Gamepad play", "Start without LM", "r.remove);"].map(s => menu.indexOf(s));
  assert.ok(order.every(i => i >= 0), JSON.stringify(order));
  assert.deepEqual([...order].sort((a, b) => a - b), order);
  assert.match(js, /r\.openFolder = el\("button", \{[^}]*text: "Open folder"/);
  assert.match(js, /class: "ghost danger-text", role: "menuitem", text: "Remove folder"/);
});

test("plServerTag: yours / cross-server / not linked, and no tag when the Client doesn't know", () => {
  const rel = { a: "active", b: "linked", c: "not-linked", d: "unknown" };
  assert.equal(plServerTag(rel, "a"), "yours");
  assert.equal(plServerTag(rel, "b"), "cross");
  assert.equal(plServerTag(rel, "c"), "none");
  assert.equal(plServerTag(rel, "d"), null);
  assert.equal(plServerTag(rel, "zzz"), null);
  assert.equal(plServerTag({}, "b"), null);
  assert.equal(plServerTag(null, "b"), null);
  assert.equal(plServerTag(rel, ""), null);
  assert.equal(plServerTag(rel, undefined), null);
  // the saved list's own "in use" flag marks your server even before the cross-match read has come back
  assert.equal(plServerTag({}, "x", "x"), "yours");
  assert.equal(plServerTag({ x: "not-linked" }, "x", "x"), "yours");
  assert.equal(plServerTag(rel, "b", "a"), "cross");
  assert.deepEqual(Object.keys(PL_SERVER_TAGS), ["yours", "cross", "none"]);
  assert.deepEqual(Object.values(PL_SERVER_TAGS).map(t => t.text), ["Your server", "Cross-server", "Not linked"]);
  for (const t of Object.values(PL_SERVER_TAGS)) assert.ok(t.title.length > 10 && !t.title.includes("\n"));
});

test("the Server cell shows the name then the tag; the tag is part of the cell signature; Connection badges are untouched", () => {
  assert.match(js, /const tag = plServerTag\(plCrossRel, serverId, listed\.find\(x => x\.active\)\?\.id\);\s*cells\.push\(\[sigOf\(serverLabel, tag\), \(\) => plServerCell\(serverLabel, tag\)\]\);/);
  assert.match(js, /el\("td", \{ "data-label": "Server" \}, el\("span", \{ class: "plsrvname", text: label, title: label \}\)\)/);
  assert.match(js, /class: "pill pl-srvtag pl-srv-" \+ tag/);
  // the via / NA / EU badges still come from the shared badges() in the Connection cell
  assert.match(js, /const td = el\("td", \{ "data-label": "Connection" \}, badges\(p\)\);/);
  assert.match(css, /\.pill\.pl-srv-yours/);
  assert.match(css, /\.pill\.pl-srv-cross/);
  assert.match(css, /\.pill\.pl-srv-none/);
});

test("the footer has a one-line legend, shown only while the Server column is", () => {
  const m = html.match(/<p class="hint" id="plsrvlegend" hidden>([^<]+)<\/p>/);
  assert.ok(m, "legend");
  for (const w of ["Your server", "Cross-server", "Not linked"]) assert.ok(m[1].includes(w), w);
  assert.ok(!m[1].includes("\n"));
  assert.match(js, /const srvLegend = \$\("#plsrvlegend"\); if \(srvLegend && srvLegend\.hidden === showSrv\) srvLegend\.hidden = !showSrv;/);
  // the existing footer text is still there
  assert.match(html, /Other players who may be connecting to you are listed first/);
  assert.match(html, /Your own name is not highlighted/);
});

test("nothing new names a server or an address", () => {
  const added = [region("plServerTag"), region("cabFolderShort"), html.match(/id="plsrvlegend"[^\n]*/)[0]].join("\n");
  assert.doesNotMatch(added, /\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b/);
  assert.doesNotMatch(added, /virginia|los angeles|taipei|paris|\bNA\b|\bEU\b/i);
});
