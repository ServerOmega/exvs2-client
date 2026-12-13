"use strict";
// [2026-12-13 custom room players] Custom rooms > Players tab grouping, and the Players page "Room: <name>" chip.
// Run: node --test exvs2-card-server/tests/custom-room-players.test.js
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const www = path.join(__dirname, "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
const roomsJs = fs.readFileSync(path.join(www, "rooms.js"), "utf8");
const parityJs = fs.readFileSync(path.join(www, "parity.js"), "utf8");
const roomsHtml = fs.readFileSync(path.join(www, "rooms.html"), "utf8");
const region = (src, name) => {
  const a = src.indexOf("// " + name + ":begin"), b = src.indexOf("// " + name + ":end");
  assert.ok(a >= 0 && b > a, name + " region");
  return src.slice(a, b);
};
const crp = new Function(region(roomsJs, "crpRooms") + "\nreturn { crpRoomOf, crpGroupRooms, crpPlayerCount };")();
const pl = new Function(region(parityJs, "plMyRoom") + "\nreturn { plMyRoom, plInMyRoom, plRoomRef };")();

const pub = (id, name, extra = {}) => ({ kind: "public", id, name, mode: "solo", members: 2, limit: 32, classMin: 1, classMax: 4, ...extra });
const priv = (id, name, extra = {}) => ({ kind: "private", id, name, mode: "team", members: 3, limit: 8, classMin: 2, classMax: 4, ...extra });
const servers = [
  { id: "s1", label: "Server A", active: true, players: [
    { name: "Alice", profileKey: "k1", state: "searching", room: pub(10, "Friday night") },
    { name: "Bob", profileKey: "k2", state: "in_match", room: pub(10, "Friday night") },
    { name: "Carol", profileKey: "k3", state: "searching", room: { kind: "private" }, privateRoom: priv(20, "アイス店長's room") },
    { name: "アイス店長", profileKey: "k4", state: "searching", room: { kind: "private" }, privateRoom: priv(20, "アイス店長's room") },
    { name: "Menu guy", state: "idle", activity: "menu" },
  ], publicRooms: [pub(10, "Friday night")], privateRooms: [priv(20, "アイス店長's room"), priv(30, "Quiet room")] },
  { id: "s2", label: "Server B", active: false, players: [
    { name: "Dave", profileKey: "k5", state: "searching", room: { kind: "private" } },   // older matchmaker: no privateRoom
    { name: "Erin", profileKey: "k6", state: "searching", room: { kind: "private" } },
    { name: "Alice", profileKey: "k1", state: "searching", room: pub(10, "Friday night", { home: "Server A" }) },
  ], publicRooms: [], privateRooms: [] },
];
const mine = { enabled: true, selectedRoomId: 30, rooms: [{ roomId: 30, name: "Quiet room", kind: "private", mode: "solo", selected: true }] };

test("Custom rooms page has a third Players tab with a count badge", () => {
  assert.match(roomsHtml, /data-tab="players"[^>]*>Players <span class="tabcount" id="roomplayercount" hidden>/);
  assert.match(roomsHtml, /data-rtab="players" id="roomplayerspane" hidden/);
  assert.match(roomsJs, /\/api\/rooms\/players/);
});

test("players are grouped by room, public and private, with room details", () => {
  const g = crp.crpGroupRooms(servers, null);
  const friday = g.find(x => x.id === "10");
  assert.equal(friday.kind, "public");
  assert.equal(friday.name, "Friday night");
  assert.deepEqual(friday.players.map(p => p.name), ["Alice", "Bob"]);   // Alice listed on both servers: once
  const jp = g.find(x => x.id === "20");
  assert.equal(jp.kind, "private");
  assert.equal(jp.name, "アイス店長's room");
  assert.equal(jp.mode, "team");
  assert.deepEqual(jp.players.map(p => p.name), ["Carol", "アイス店長"]);
  assert.equal(crp.crpPlayerCount(g), 6);
});

test("older matchmaker: private room players without a room id go in one group per server", () => {
  const g = crp.crpGroupRooms(servers, null);
  const unk = g.filter(x => x.unknown);
  assert.equal(unk.length, 1);
  assert.equal(unk[0].serverLabel, "Server B");
  assert.deepEqual(unk[0].players.map(p => p.name), ["Dave", "Erin"]);
  assert.equal(g[g.length - 1], unk[0]);   // unknown groups last
});

test("your room comes first, even when nobody from it is searching", () => {
  const g = crp.crpGroupRooms(servers, mine);
  assert.equal(g[0].id, "30");
  assert.equal(g[0].name, "Quiet room");
  assert.equal(g[0].picked, true);
  assert.equal(g[0].players.length, 0);
  const joined = crp.crpGroupRooms(servers, { rooms: [{ roomId: 20, kind: "private", name: "x" }] });
  assert.equal(joined[0].id, "20");
  assert.equal(joined[0].mine, true);
});

test("missing fields: no servers, no rooms, odd rows", () => {
  assert.deepEqual(crp.crpGroupRooms(undefined, undefined), []);
  assert.deepEqual(crp.crpGroupRooms([{ id: "s" }], null), []);
  assert.deepEqual(crp.crpGroupRooms([{ id: "s", players: [null, {}, { room: null }] }], { rooms: null }), []);
});

test("Players page: the room chip names the room you are in", () => {
  const rows = servers[0].players.map(p => ({ p, serverId: "s1" }));
  const myRooms = { enabled: true, selectedRoomId: 30, rooms: [{ roomId: 20, kind: "private", name: "アイス店長's room" }, { roomId: 30, kind: "private", name: "Quiet room", selected: true }] };
  // your own presence row says which room you are searching in
  assert.deepEqual(pl.plMyRoom(rows, { name: "Carol" }, myRooms), { id: "20", kind: "private", name: "アイス店長's room" });
  // not searching in a room: the room picked for the cab
  assert.deepEqual(pl.plMyRoom(rows, { name: "Menu guy" }, myRooms), { id: "30", kind: "private", name: "Quiet room" });
  // one room, none picked
  assert.deepEqual(pl.plMyRoom([], null, { rooms: [{ roomId: 10, kind: "public", name: "Friday night" }] }), { id: "10", kind: "public", name: "Friday night" });
});

test("Players page: no chip when not in a room, not signed in, or rooms off", () => {
  assert.equal(pl.plMyRoom([], null, null), null);
  assert.equal(pl.plMyRoom([], null, { enabled: false, rooms: [{ roomId: 1 }] }), null);
  assert.equal(pl.plMyRoom([], null, { rooms: [] }), null);
  assert.equal(pl.plMyRoom([], null, { rooms: [{ roomId: 1 }, { roomId: 2 }] }), null);   // two rooms, none picked: can't tell
});

test("Players page: the chip filters to that room's players only", () => {
  const room = { id: "20" };
  const ps = servers[0].players.concat(servers[1].players);
  assert.deepEqual(ps.filter(p => pl.plInMyRoom(p, room)).map(p => p.name), ["Carol", "アイス店長"]);
  assert.equal(pl.plInMyRoom({ room: { kind: "private" } }, room), false);   // older matchmaker private row: no id, not matched
  assert.equal(pl.plInMyRoom(ps[0], null), false);
});

test("new strings are in every locale table", () => {
  const keys = ["extra.crp_players_in_custom_rooms", "extra.crp_intro", "extra.crp_nobody", "extra.crp_room_quiet", "extra.crp_private_unknown",
    "extra.crp_private_rooms", "extra.crp_your_room", "extra.crp_joined", "extra.crp_room_prefix", "extra.crp_chip_title", "extra.crp_n_player", "extra.crp_n_players"];
  for (const loc of ["en", "ja", "ko", "zh-Hans", "zh-Hant"]) {
    const t = JSON.parse(fs.readFileSync(path.join(www, "i18n", loc + ".json"), "utf8"));
    for (const k of keys) assert.ok(t[k], loc + " " + k);
  }
});
