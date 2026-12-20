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
