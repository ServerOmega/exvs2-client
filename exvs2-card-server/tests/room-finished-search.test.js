"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { makeDocument, elFactory } = require("./fakedom.js");

test("a completed room becomes Earlier room / Finished below Searching, not a live roster", async () => {
  const document = makeDocument("room");
  for (const id of ["roomauto", "roomautohint", "roommsg", "roomlist"]) document.add(id === "roomauto" ? "input" : "div", id);
  const el = elFactory(document);
  let response = { operatorView: true, rooms: [{ key: "old", state: "live", mode: "mix-match", seats: [] }] };
  const context = {
    document, window: { exvs2LoadSuitNames: () => Promise.resolve() }, el, console,
    api: async () => response, localStorage: { getItem: () => null }, setTimeout: () => 1, clearTimeout: () => {},
    $: selector => document.querySelector(selector), $$: selector => document.querySelectorAll(selector),
  };
  vm.createContext(context);
  vm.runInContext(fs.readFileSync(path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot", "room.js"), "utf8"), context);
  const settle = async () => { for (let i = 0; i < 10; i++) await new Promise(resolve => setImmediate(resolve)); };
  document.dispatchEvent({ type: "DOMContentLoaded" });
  await settle();
  assert.ok(document.querySelector(".room.live"));
  response = { operatorView: true, you: { state: "searching" },
    rooms: [{ key: "old", state: "finished", mode: "mix-match", endReason: "played", neverStarted: false, seats: [] }] };
  document.dispatchEvent({ type: "visibilitychange" });
  await settle();
  assert.equal(document.querySelector("[data-room-searching]").textContent, "Searching");
  assert.equal(document.querySelector("[data-room-earlier]").textContent, "Earlier room");
  assert.match(document.getElementById("roomlist").textContent, /Finished/);
  assert.equal(document.querySelector(".room.live"), null);
});

async function renderFailedRoom(room) {
  const document = makeDocument("room");
  for (const id of ["roomauto", "roomautohint", "roommsg", "roomlist"]) document.add(id === "roomauto" ? "input" : "div", id);
  const context = {
    document, window: { exvs2LoadSuitNames: () => Promise.resolve(), exvs2QIcon: () => null, exvs2RegionChip: () => null },
    el: elFactory(document), console, dash: "-", api: async () => ({ operatorView: true, rooms: [room] }),
    localStorage: { getItem: () => "0" }, setTimeout: () => 1, clearTimeout: () => {},
    $: selector => document.querySelector(selector), $$: selector => document.querySelectorAll(selector),
  };
  vm.createContext(context);
  vm.runInContext(fs.readFileSync(path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot", "room.js"), "utf8"), context);
  document.dispatchEvent({ type: "DOMContentLoaded" });
  for (let i = 0; i < 10; i++) await new Promise(resolve => setImmediate(resolve));
  return document;
}

test("named failure stays visible on the scoreboard with network stats hidden and no signal-based blame", async () => {
  const document = await renderFailedRoom({
    key: "failed", state: "finished", mode: "mix-match", endReason: "failed", neverStarted: true,
    issueText: "your game couldn't connect to BRAVO.",
    seats: [
      { team: 1, name: "ALPHA", here: true },
      { team: 1, name: "MATE", bars: 1 },
      { team: 2, name: "BRAVO", issue: { code: "local", pill: "Not reached by your game", tip: "Only your game's observation." } },
      { team: 2, name: "DELTA", bars: 1 },
    ],
  });
  assert.equal(document.querySelector("[data-room-netbody]").hidden, true);
  const affected = document.querySelectorAll(".rsb-seat.connection-issue");
  assert.equal(affected.length, 1);
  assert.match(affected[0].textContent, /BRAVO.*Not reached by your game/);
  assert.equal(affected[0].querySelector("[data-room-issue='local']").getAttribute("title"), "Only your game's observation.");
  assert.match(document.querySelector("[data-room-notstarted]").textContent, /couldn't connect to BRAVO/);
});

test("unknown failure explains the missing reporting side without marking any player", async () => {
  const document = await renderFailedRoom({
    key: "unknown", state: "finished", mode: "mix-match", endReason: "failed", neverStarted: true,
    issueText: "the server did not identify which player's connection failed.",
    failureDetails: "Your hook has no player-specific connection-failure report for this room.",
    seats: [{ team: 1, name: "ALPHA" }, { team: 2, name: "Unknown opponent", bars: 1 }],
  });
  assert.match(document.querySelector("[data-room-notstarted]").textContent, /server did not identify/);
  assert.match(document.querySelector("[data-room-failure-details]").textContent, /Your hook has no player-specific/);
  assert.equal(document.querySelectorAll(".rsb-seat.connection-issue").length, 0);
});
