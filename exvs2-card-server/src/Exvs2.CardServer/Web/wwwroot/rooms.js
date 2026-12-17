"use strict";
// [2026-11-19] Custom rooms page: today's rooms, join by code, and make a room with named fes / comment options.
// Owner only. Loaded after app.js on rooms.html. Registers pages.rooms so app.js runs it after sign-in status loads.
(() => {
  if (document.body?.dataset.page !== "rooms") return;

  const CLS = { 1: "Pilot", 2: "Valiant", 3: "Ace", 4: "Extreme" };
  const FES = [[0, "None"], [1, "Dual"], [2, "Score"], [3, "Burst"], [4, "A-Score"], [5, "A-Boost"], [6, "Unlimited"], [7, "Mugen"],
    [10, "One (0)"], [11, "One (1)"], [12, "One (2)"], [13, "One (3)"], [14, "One (4)"],
    [20, "One XU (0)"], [21, "One XU (1)"], [22, "One XU (2)"], [23, "One XU (3)"], [24, "One XU (4)"]];
  const fesName = n => (FES.find(([id]) => id === +n) || [n, "Fes rule " + n])[1];
  const commentName = n => +n ? "Preset message " + n : "None";
  const modeName = m => m === "team" ? "Team" : m === "mix" ? "Mix" : "Solo";
  const hhmm = t => t ? new Date(t).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) : "";
  const copy = async (text, what) => { try { await navigator.clipboard.writeText(text); banner(what + " copied."); } catch { banner("Couldn't copy here; select it and copy by hand.", "warn"); } };
  const humanName = n => { const s = (n || "").trim(); return s && !/^[0-9a-f]{8,}$/i.test(s); };

  const fillSelect = (id, items, value) => {
    const s = $("#" + id); if (!s) return;
    s.replaceChildren(...items.map(([v, t]) => el("option", { value: v, text: t, selected: String(v) === String(value) })));
  };

  const roomCard = r => {
    const code = el("code", { class: "roomcode", text: "••••••" });
    let shown = false;
    const show = el("button", { type: "button", class: "ghost", text: "Show code", onclick: () => { shown = !shown; code.textContent = shown ? r.code : "••••••"; show.textContent = shown ? "Hide code" : "Show code"; } });
    const acts = [show, el("button", { type: "button", class: "ghost", text: "Copy code", onclick: () => copy(r.code, "Room code") })];
    if (!r.selected) acts.push(el("button", { type: "button", text: "Use this room", onclick: e => busy(e.target, async () => { await api("/api/card/rooms/select", { roomId: r.roomId }); banner(`"${r.name || "This room"}" is picked for your next game. Re-insert your card on the cab, then choose Custom Match.`); await loadRooms(); }) }));
    if (r.owner) acts.push(el("button", { type: "button", class: "danger", text: "Close room", onclick: e => { if (confirm(`Close "${r.name || "this room"}" for everyone?`)) busy(e.target, async () => { await api("/api/card/rooms/close", { roomId: r.roomId }); banner("Room closed."); await loadRooms(); }); } }));
    else acts.push(el("button", { type: "button", class: "ghost", text: "Leave", onclick: e => { if (confirm(`Leave "${r.name || "this room"}"?`)) busy(e.target, async () => { await api("/api/card/rooms/leave", { roomId: r.roomId }); banner("You left the room."); await loadRooms(); }); } }));
    const bits = [`${hhmm(r.opensAt)}–${hhmm(r.closesAt)}`, `${r.members ?? "?"}${r.memberLimit ? "/" + r.memberLimit : ""} players`];
    // Class names are the game's own (Pilot / Valiant / Ace / Extreme) and stay in Latin letters in every language.
    const classBit = el("span", {}, el("span", { text: "Class", "data-i18n": "common.class" }), " ", el("span", { translate: "no", text: `${CLS[r.classMin] || r.classMin}–${CLS[r.classMax] || r.classMax}` }));
    if (r.ownerName) bits.push("by " + r.ownerName);
    // [2026-11-23 room federation] cabs on any server can play in it; its matches are made on this one
    if (r.home) bits.push("home server: " + r.home);
    if (r.fesRule) bits.push("fes: " + fesName(r.fesRule));
    if (r.comment) bits.push("comment: " + commentName(r.comment));
    if (r.ruleType) bits.push("unit setting rule on");
    if (r.timer) bits.push("timer " + r.timer + "s");
    if (r.revengeFlag) bits.push("rematch");
    if (r.randomStageOnly) bits.push("random stage only");
    if (r.winRateMin != null || r.winRateMax != null) bits.push("win rate " + (r.winRateMin ?? 0) + "–" + (r.winRateMax ?? 100) + "%");   // low–high, like the form
    return el("div", { class: "roomrow" + (r.selected ? " picked" : "") },
      el("div", {}, el("b", { text: r.name || "(no name)" }), " ",
        el("span", { class: "pill", text: r.kind === "public" ? "Public" : "Private" }), " ",
        el("span", { class: "pill", text: modeName(r.mode) }), " ",
        el("span", { class: "pill " + (r.open ? "ok" : ""), text: r.open ? "Open" : "Not open yet", "data-i18n": r.open ? "extra.room_open" : null }),
        r.owner ? el("span", { class: "pill", text: "Yours" }) : null,
        r.selected ? el("span", { class: "pill ok", text: "Picked for the cab" }) : null),
      el("div", { class: "muted" }, bits.slice(0, 2).join(" · "), " · ", classBit, ...bits.slice(2).map(b => [" · ", b])),
      r.memberNames?.length ? el("div", { class: "muted", text: "In the room: " + r.memberNames.join(", ") }) : null,
      el("div", { class: "row" }, "Code: ", code, ...acts));
  };

  const loadRooms = async () => {
    const ui = $("#roomsui"), msg = $("#roomsmsg"), list = $("#roomlist");
    let d;
    try { d = await api("/api/card/rooms"); } catch (err) {
      if (err.code === "signed_out" || err.status === 401) { $("#login").hidden = false; ui.hidden = true; return; }
      throw err;
    }
    $("#login").hidden = true; ui.hidden = false;
    if (d.enabled === false) { msg.hidden = false; msg.textContent = "Custom rooms are turned off on this Client (Settings)."; list.replaceChildren(); return; }
    const note = !d.configured ? (d.message || "No Client default server: open Servers and press Use this server") : d.down ? (d.rejected ? (d.rejectedMessage || "This matchmaker rejected your key. Pick the server again on the Servers page or re-save its key.") : "The matchmaker's room registry didn't answer. Try again in a moment.") : "";
    msg.hidden = !note; msg.textContent = note;
    list.replaceChildren(...(d.rooms && d.rooms.length ? d.rooms.map(roomCard) : [el("p", { class: "muted", text: "You are not in any room yet. Make one or join with a code." })]));
  };

  const applyOldDefaults = async () => {
    try {
      const d = (await api("/api/card/oldserver")).roomDefaults;
      if (!d) return;
      if (humanName(d.name) && !$("#rname").value) $("#rname").value = d.name;
      if (d.kind) $("#rkind").value = d.kind;
      if (d.mode) $("#rmode").value = d.mode;
    } catch { }
  };

  const showLogin = async () => {
    const zero = $("#zerocards");
    if (zero) { zero.hidden = !(status.cardServer && status.cardServer.cards === 0);
      if (!zero.hidden) zero.replaceChildren("This Client has no cards yet. ", el("a", { href: "/settings#import", text: "Import your old card server" }), " in Settings, or insert a card on a cab once, then sign in here."); }
    const folders = await api("/api/card/folders");
    const folderLogin = (btn, f) => busy(btn, async () => { await api("/api/card/login", { folder: f }); await afterLogin(); });
    $("#localcards").replaceChildren(...folders.map(f => el("button", { type: "button", class: "big", onclick: e => folderLogin(e.target, f.id), text: `Use the card in ${f.name}` })));
    const hint = $("#nocards");
    if (hint) {
      hint.hidden = folders.length > 0;
      if (!folders.length) hint.replaceChildren(status.local
        ? el("span", {}, "No game folder with a card.ini yet. Add your game folder on ", el("a", { href: "/cabs", text: "Game folders" }), " and its card shows here as a one-click sign-in.")
        : el("span", { text: "One-click card sign-in only works on the PC running this Client. Type your access code below." }));
    }
    $("#cardform").addEventListener("submit", e => { e.preventDefault();
      const ac = val("ac");
      if (!ac) { banner("Enter your card's access code.", "warn"); $("#ac").focus(); return; }
      busy(e.submitter, async () => { await api("/api/card/login", { accessCode: ac, pin: $("#acpin")?.value || "" }); $("#ac").value = ""; if ($("#acpin")) $("#acpin").value = ""; await afterLogin(); }); });
  };

  // [2026-12-08] Open rooms tab: today's public rooms from every saved server's player list (no codes travel). Join goes through
  // this Client's server, which forwards it to the room's home when the two servers are linked (same path as the Players page).
  // [2026-12-08 private rooms] Newer servers also list today's private rooms, redacted (a room id handle, never the code): they
  // show as locked rows with Join, which opens the shared code prompt. Older servers list none.
  const PUB_MODE = { solo: "Solo", team: "Team", mix: "Mix" };
  const OPEN_REFRESH_MS = 15000;
  const joinable = x => !(x.limit && x.members >= x.limit) && x.open !== false;
  // joinable rooms first, then rooms opening later, then full ones; within each group the order the servers sent
  const openRank = x => joinable(x) ? 0 : x.open === false && !(x.limit && x.members >= x.limit) ? 1 : 2;
  // within each group public rooms come before private ones (a private room still needs its code)
  const openRoomOrder = rooms => rooms.map((x, i) => ({ x, i })).sort((p, q) => openRank(p.x) - openRank(q.x)
    || (p.x.kind === "private") - (q.x.kind === "private") || p.i - q.i).map(o => o.x);
  const lock = () => { const s = document.createElementNS("http://www.w3.org/2000/svg", "svg"); s.setAttribute("viewBox", "0 0 16 16"); s.setAttribute("class", "roomlock"); s.setAttribute("aria-hidden", "true");
    s.innerHTML = '<rect x="3" y="7" width="10" height="7" rx="1.5" fill="none" stroke="currentColor" stroke-width="1.6"/><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2" fill="none" stroke="currentColor" stroke-width="1.6"/>'; return s; };
  // [2026-12-08 cross-match] A room on a server that isn't linked to the one in use can't be joined from here (the server would refuse):
  // say so in one line instead of offering a Join that fails. Unknown (older master, no master) leaves the row as it was.
  const xmLoad = async () => { try { return (await api("/api/op/crossmatch")).servers || {}; } catch { return {}; } };
  const xmMark = (body, rooms, rel) => {
    if (body.children.length !== rooms.length) return;
    rooms.forEach((x, i) => {
      if (rel[x.server] !== "not-linked") return;
      const tr = body.children[i], act = tr.querySelector(".openroom-act"), srv = tr.querySelector('[data-label="Server"]');
      if (!act || !joinable(x)) return;   // already Full / Opens later: nothing to replace
      // an open row that offers Join, or an open private row that asks for its code: replace it
      if (!act.querySelector("button") && x.kind !== "private") return;
      act.replaceChildren(el("span", { class: "pill warn", text: "Not linked" }));
      if (srv) srv.append(el("div", { class: "muted xmroomnote", text: `Not linked to your server. Switch to ${x.serverLabel} to join.` }));
      tr.classList.add("openroom-off");
    });
  };
  // same condition xmMark uses to show "Not linked": a room on a server that isn't linked can't be joined, private or public
  const xmCounts = (x, rel) => rel[x.server] !== "not-linked";
  let openTimer = null;
  const loadPublic = async () => {
    const body = $("#pubrows"); if (!body) return;
    let r;
    try { r = await api("/api/rooms/public"); }
    catch (e) { body.replaceChildren(el("tr", {}, el("td", { colspan: 6, class: "muted", text: e.message }))); return; }
    const rooms = openRoomOrder(r.rooms || []);
    const xmRel = await xmLoad();   // [2026-12-08] which rooms' servers aren't linked to yours
    // [2026-12-08 cross-match] the tab count is rooms the player can join: leave out rooms marked "Not linked"; unknown link info still counts
    const cnt = $("#openroomcount"); if (cnt) { const n = rooms.filter(x => joinable(x) && xmCounts(x, xmRel)).length; cnt.hidden = !n; cnt.textContent = String(n); }
    const stamp = $("#openstamp"); if (stamp) stamp.textContent = "Updated " + new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
    if (r.enabled === false) { body.replaceChildren(el("tr", {}, el("td", { colspan: 6, class: "muted", text: "Custom rooms are off on this Client." }))); return; }
    if (!rooms.length) { body.replaceChildren(el("tr", {}, el("td", { colspan: 6, class: "muted openempty", text: "No open rooms right now" }))); return; }
    body.replaceChildren(...rooms.map(x => {
      const full = x.limit && x.members >= x.limit;
      const cls = x.classMin && x.classMax ? (x.classMin === x.classMax ? CLS[x.classMin] : `${CLS[x.classMin] || x.classMin}–${CLS[x.classMax] || x.classMax}`) : "Any class";
      const priv = x.kind === "private";
      const act = priv && (full || x.open === false) ? el("span", { class: "pill", text: full ? "Full" : "Opens later" })
        : priv ? el("button", { type: "button", class: "privjoin", text: "Join", title: "Private room: type its code to join",
          onclick: () => window.exvs2PrivateRoomPrompt(x, { after: async () => { await loadRooms(); await loadPublic(); } }) })
        : full || x.open === false ? el("span", { class: "pill", text: full ? "Full" : "Opens later" })
        : el("button", { type: "button", text: "Join", onclick: e => busy(e.target, async () => {
          const j = await api("/api/card/rooms/join-public", { roomId: x.roomId, server: x.server });
          banner(j.picked ? `Joined "${x.name || "the room"}" and picked it for your cab. Re-insert your card, then choose Custom Match.` : `Joined "${x.name || "the room"}".`);
          await loadRooms(); await loadPublic(); }) });
      const type = priv ? el("span", { class: "pill roompriv" }, lock(), " Private") : el("span", { class: "pill roompub", text: "Public" });
      return el("tr", { class: joinable(x) ? "" : "openroom-off", "data-roomid": x.roomId || null, "data-kind": priv ? "private" : "public" },
        el("td", { class: "openroom-name", "data-label": "Room", text: x.name || "Room", translate: "no" }),
        el("td", { "data-label": "Type" }, type),
        el("td", { "data-label": "Players", text: x.limit ? `${x.members || 0}/${x.limit}` : String(x.members || 0) }),
        el("td", { "data-label": "Mode and class", text: `${PUB_MODE[x.mode] || x.mode || "Solo"} · ${cls}`, translate: "no" }),
        el("td", { "data-label": "Server", text: (x.serverLabel || "") + (x.active ? " (yours)" : "") }),
        el("td", { class: "openroom-act" }, act));
    }));
    xmMark(body, rooms, xmRel);
  };
  // [2026-12-13 custom room players] Players tab: who is searching or playing in a custom room right now, grouped by room.
  // Data: /api/rooms/players (each saved server's player list, the same presence rows the Players page shows). A player in a public
  // room carries it in p.room (id, name, mode, class range); a player in a private room carries p.room = {kind:"private"} and, on
  // newer matchmakers, p.privateRoom (a room id handle, name if set). An older matchmaker sends no privateRoom: those players can't be
  // told apart by room, so they go in one "Private rooms" group per server. /api/card/rooms says which rooms are yours.
  // crpRooms:begin
  const crpRoomOf = p => {
    if (!p || !p.room) return null;
    if (p.room.kind === "public" && p.room.id) return { kind: "public", id: String(p.room.id), info: p.room };
    if (p.privateRoom && p.privateRoom.id) return { kind: "private", id: String(p.privateRoom.id), info: p.privateRoom };
    return { kind: "private", id: null, info: null };
  };
  // same room listed by two linked servers (a federated room shows on both): one group, keyed by its home and id
  const crpKey = (serverId, r) => r.id == null ? `${serverId}|private|?` : `${(r.info && r.info.home) || serverId}|${r.kind}|${r.id}`;
  const crpMineIds = mine => new Set(((mine && mine.rooms) || []).map(r => String(r.roomId)));
  const crpGroupRooms = (servers, mine) => {
    const mineIds = crpMineIds(mine);
    const selected = mine && mine.selectedRoomId != null ? String(mine.selectedRoomId) : null;
    const groups = new Map(), seen = new Set();
    const listed = new Map();   // room details from the servers' room lists, for rooms nobody is searching in right now
    for (const s of servers || []) {
      const sid = String(s.id ?? "");
      for (const x of [...(s.publicRooms || []), ...(s.privateRooms || [])]) {
        if (!x || !x.id) continue;
        const k = crpKey(sid, { kind: x.kind === "private" ? "private" : "public", id: String(x.id), info: x });
        if (!listed.has(k)) listed.set(k, { x, s });
      }
    }
    for (const s of servers || []) {
      const sid = String(s.id ?? "");
      for (const p of s.players || []) {
        const r = crpRoomOf(p);
        if (!r) continue;
        const key = crpKey(sid, r);
        const who = p.profileKey || "n:" + (p.name || "");   // a federated room lists the same player on each linked server
        if (seen.has(who + "|" + key)) continue;   // the same player listed twice for one room
        seen.add(who + "|" + key);
        let g = groups.get(key);
        if (!g) {
          const l = listed.get(key);
          const info = r.info || (l && l.x) || {};
          g = { key, kind: r.kind, id: r.id, unknown: r.id == null, name: info.name || "", mode: info.mode || null,
            classMin: info.classMin || null, classMax: info.classMax || null, members: info.members ?? null, limit: info.limit ?? null, home: info.home || null,
            serverLabel: (l && l.s.label) || s.label || "", serverId: sid, active: !!(l ? l.s.active : s.active), players: [] };
          groups.set(key, g);
        }
        g.players.push(p);
      }
    }
    // your rooms with nobody searching right now still show (first), so you can see your room is quiet
    for (const m of (mine && mine.rooms) || []) {
      const id = String(m.roomId);
      if ([...groups.values()].some(g => g.id === id)) continue;
      const hit = [...listed.entries()].find(([, v]) => String(v.x.id) === id);
      const info = hit ? hit[1].x : m;
      groups.set("mine|" + id, { key: "mine|" + id, kind: m.kind === "public" ? "public" : "private", id, unknown: false, name: info.name || m.name || "",
        mode: info.mode || m.mode || null, classMin: info.classMin || m.classMin || null, classMax: info.classMax || m.classMax || null,
        members: info.members ?? m.members ?? null, limit: info.limit ?? m.memberLimit ?? null,
        serverLabel: hit ? hit[1].s.label : ((servers || []).find(s => s.active)?.label || ""), serverId: hit ? String(hit[1].s.id) : "", active: true, players: [] });
    }
    // a federated room can be listed with its home on one server and without it on another: same kind and id, and a home
    // somewhere, means one room (federated ids carry the home's block, so they don't clash with another server's ids)
    for (const g of [...groups.values()]) {
      if (g.id == null || !(g.home)) continue;
      for (const [k, o] of [...groups.entries()]) {
        if (o === g || o.id !== g.id || o.kind !== g.kind || o.home) continue;
        for (const p of o.players) if (!g.players.some(q => (q.profileKey || "n:" + (q.name || "")) === (p.profileKey || "n:" + (p.name || "")))) g.players.push(p);
        groups.delete(k);
      }
    }
    const out = [...groups.values()];
    for (const g of out) {
      g.mine = g.id != null && mineIds.has(g.id);
      g.picked = g.mine && selected != null && g.id === selected;
    }
    const rank = g => g.picked ? 0 : g.mine ? 1 : g.unknown ? 3 : 2;
    return out.map((g, i) => ({ g, i })).sort((a, b) => rank(a.g) - rank(b.g) || a.i - b.i).map(o => o.g);
  };
  const crpPlayerCount = groups => groups.reduce((n, g) => n + g.players.length, 0);
  // crpRooms:end
  const CRP_MODE = { solo: "Solo", team: "Team", mix: "Mix" };
  const crpClass = g => g.classMin && g.classMax ? (g.classMin === g.classMax ? CLS[g.classMin] : `${CLS[g.classMin] || g.classMin}–${CLS[g.classMax] || g.classMax}`) : "Any class";
  let crpTimer = null;
  const loadRoomPlayers = async () => {
    const host = $("#roomplayergroups"); if (!host) return;
    let d, mine = null;
    try { d = await api("/api/rooms/players"); }
    catch (e) { host.replaceChildren(el("p", { class: "muted", text: e.message })); return; }
    try { mine = await api("/api/card/rooms"); } catch { mine = null; }
    const cnt = $("#roomplayercount");
    if (d.enabled === false) { host.replaceChildren(el("p", { class: "muted", text: "Custom rooms are off on this Client." })); if (cnt) cnt.hidden = true; return; }
    const groups = crpGroupRooms(d.servers || [], mine && mine.enabled !== false ? mine : null);
    const n = crpPlayerCount(groups);
    if (cnt) { cnt.hidden = !n; cnt.textContent = String(n); }
    const stamp = $("#roomplayersstamp"); if (stamp) stamp.textContent = "Updated " + new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
    if (!groups.length) { host.replaceChildren(el("p", { class: "muted openempty", text: "Nobody is in a custom room right now." })); return; }
    host.replaceChildren(...groups.map(g => {
      const type = g.kind === "private" ? el("span", { class: "pill roompriv" }, lock(), " Private") : el("span", { class: "pill roompub", text: "Public" });
      const title = g.unknown ? "Private rooms" : (g.name || "Room");
      const meta = [`${PUB_MODE[g.mode] || g.mode || "Solo"} · ${crpClass(g)}`, (g.serverLabel || "") + (g.active && !g.mine ? " (yours)" : "")].filter(Boolean);
      const names = g.players.length ? el("ul", { class: "crplayers" }, ...g.players.map(p =>
        el("li", {}, el("span", { class: "plname", text: p.name || "Unnamed player", translate: "no",
          "data-pname": p.name || null, "data-pkey": p.name ? p.profileKey || null : null, "data-ppilot": p.name && /^[1-9][0-9]{0,9}$/.test(String(p.pilotId || "")) ? String(p.pilotId) : null }))))
        : el("p", { class: "muted", text: "Nobody from this room is searching or playing right now." });
      return el("div", { class: "roomrow crgroup" + (g.mine ? " picked" : ""), "data-roomid": g.id || null },
        el("div", { class: "crgroup-head" }, el("b", { text: title, translate: g.unknown ? null : "no" }), " ", g.unknown ? null : type, " ",
          el("span", { class: "muted", text: `${g.players.length} ${g.players.length === 1 ? "player" : "players"}` }), " ",
          g.picked ? el("span", { class: "pill ok", text: "Your room" }) : g.mine ? el("span", { class: "pill ok", text: "Joined" }) : null),
        g.unknown ? el("div", { class: "muted", text: "This server doesn't say which private room each player is in." }) : null,
        g.unknown ? el("div", { class: "muted", text: meta[1] || "" }) : el("div", { class: "muted" }, el("span", { translate: "no", text: meta[0] }), meta[1] ? " · " : null, meta[1] || null),
        names);
    }));
  };
  const crpShowing = () => $("#roomplayerspane") && !$("#roomplayerspane").hidden && !$("#roomsui").hidden && document.visibilityState !== "hidden";
  const startCrpRefresh = () => { clearInterval(crpTimer); crpTimer = setInterval(() => { if (crpShowing()) loadRoomPlayers(); }, OPEN_REFRESH_MS); };

  // auto-refresh only while the Open rooms tab is showing and the page is visible
  const openShowing = () => $("#openpane") && !$("#openpane").hidden && !$("#roomsui").hidden && document.visibilityState !== "hidden";
  const startOpenRefresh = () => { clearInterval(openTimer); openTimer = setInterval(() => { if (openShowing()) loadPublic(); }, OPEN_REFRESH_MS); };
  const ROOMS_TAB_ALIAS = { open: "open", "open-rooms": "open", public: "open", list: "open", my: "my", create: "my", join: "my", rooms: "my", players: "players", "room-players": "players" };
  let roomsTab = () => "my";
  const setupRoomsTabs = () => {
    // ?tab=open opens the list directly too (links); the hash wins when both are given
    const q = (new URLSearchParams(location.search).get("tab") || "").toLowerCase();
    if (q && !location.hash) history.replaceState(null, "", location.pathname + location.search + "#" + (ROOMS_TAB_ALIAS[q] || "my"));
    roomsTab = window.exvs2HashTabs ? window.exvs2HashTabs("roomstabs", "rtab", ROOMS_TAB_ALIAS, "my", id => { if ($("#roomsui").hidden) return; if (id === "open") loadPublic(); if (id === "players") loadRoomPlayers(); }) : () => "my";
  };
  const afterLogin = async () => { $("#login").hidden = true; $("#roomsui").hidden = false; await loadRooms(); await applyOldDefaults(); await loadPublic(); await loadRoomPlayers(); };

  pages.rooms = async () => {
    fillSelect("rfes", FES, 0);
    fillSelect("rcomment", [[0, "None"]].concat(Array.from({ length: 11 }, (_, i) => [i + 1, "Preset message " + (i + 1)])), 0);
    $("#roomsclock").textContent = "Now " + new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) + " on this PC. Rooms close at the daily reset.";
    $("#roomsrefresh").addEventListener("click", () => busy($("#roomsrefresh"), loadRooms));
    $("#pubrefresh")?.addEventListener("click", () => busy($("#pubrefresh"), loadPublic));
    setupRoomsTabs(); startOpenRefresh(); startCrpRefresh();
    $("#roomplayersrefresh")?.addEventListener("click", () => busy($("#roomplayersrefresh"), loadRoomPlayers));
    document.addEventListener("visibilitychange", () => { if (openShowing()) loadPublic(); if (crpShowing()) loadRoomPlayers(); });
    $("#roomjoin").addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => {
      const r = await api("/api/card/rooms/join", { code: $("#roomcode").value });
      $("#roomcode").value = "";
      banner(r.picked ? "Joined and picked for your cab. Re-insert your card, then choose Custom Match." : "Joined."); await loadRooms(); }); });
    $("#roomform").addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => {
      // an emptied win-rate box means the default (0 / 100), not 0
      const v = id => $("#" + id).value.trim();
      const r = await api("/api/card/rooms/create", {
        name: v("rname"), kind: v("rkind"), mode: v("rmode"), memberLimit: +v("rlimit") || 32,
        opens: v("ropens"), closes: v("rcloses"), classMin: +v("rcmin"), classMax: +v("rcmax"),
        winRateLower: v("rwlow") === "" ? 0 : +v("rwlow"), winRateUpper: v("rwhigh") === "" ? 100 : +v("rwhigh"), fesRule: +v("rfes") || 0, comment: +v("rcomment") || 0,
        ruleType: $("#rrule").checked ? 1 : 0, timer: +v("rtimer") || 0, revengeFlag: $("#rrevenge").checked, randomStageOnly: $("#rrandom").checked
      });
      if (!r || !r.room) { banner("The room was not returned. Refresh Today's rooms; it may already be there.", "bad"); await loadRooms(); return; }
      banner(r.picked ? "Room made and picked for your cab. Use Copy code to send it to your friends." : "Room made. Use Copy code to send it to your friends.");
      await loadRooms(); }); });
    if (status.signedInCard) { try { await afterLogin(); return; } catch { } }
    $("#login").hidden = false; $("#roomsui").hidden = true;
    await showLogin();
  };
})();
