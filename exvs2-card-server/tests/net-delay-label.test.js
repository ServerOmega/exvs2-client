"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const web = path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
const app = fs.readFileSync(path.join(web, "app.js"), "utf8");
const room = fs.readFileSync(path.join(web, "room.js"), "utf8");
const context = { window: {} };
vm.createContext(context);
vm.runInContext(app.slice(app.indexOf("function netDelayLabel("), app.indexOf("function netSummaryView(")), context);
vm.runInContext(room.match(/const delayLabel = n =>[^\n]+/)[0] + "\nwindow.roomDelayLabel = delayLabel;", context);

for (const name of ["exvs2DelayLabel", "roomDelayLabel"]) {
  const label = context.window[name];
  test(name + " shows changing/adaptive delays for every row, including a stale fixed label", () => {
    assert.equal(label({ delayMin: 7, delayMax: 9, delayAvg: 7.24, delaySource: "adaptive", inputDelay: 7, delayLabel: "7f" }),
      "Adaptive (7\u20139f, avg 7.2)");
    assert.equal(label({ delayMin: 5, delayMax: 8, delayAvg: 6.1, delaySource: "fixed", inputDelay: 8, delayLabel: "8f" }),
      "Adaptive (5\u20138f, avg 6.1)");
    assert.equal(label({ delayMin: 7, delayMax: 7, delayAvg: 7, delaySource: "adaptive", inputDelay: 7 }),
      "Adaptive (7\u20137f, avg 7)");
  });
  test(name + " never invents historical ranges/averages or calls an unknown reading fixed", () => {
    assert.equal(label({ inputDelay: 7, startDelay: 9, delayLabel: "7f" }),
      "Adaptive (observed 7\u20139f, avg not recorded)");
    assert.equal(label({ inputDelay: 8, startDelay: 5, delayLabel: "8f" }),
      "Adaptive (observed 5\u20138f, avg not recorded)");
    assert.equal(label({ inputDelay: 7, startDelay: 7, delaySource: "reported", delayLabel: "7f" }), "7f (reported)");
    assert.equal(label({ inputDelay: 7, delaySource: "adaptive", delayLabel: "7f" }),
      "Adaptive (7f reported, range and avg not recorded)");
    assert.equal(label({ inputDelay: 8, startDelay: 8, delaySource: "fixed", delayLabel: "8f" }), "8f");
    assert.equal(label({ delayMin: 8, delayMax: 8, delayAvg: 8, delaySource: "fixed" }), "8f");
    assert.equal(label({ delayMin: 8, delayMax: 8, delayAvg: 8 }), "8f (reported)");
    assert.equal(label(null), "\u2014");
  });
}
