"use strict";
// Launcher parity pages (players, cabs, replays) and the My card hide switch. Loaded after app.js on every page.
(() => {
  // The nav is the shared one from app.js (renderNav); nothing is added here any more.
  if (!$('link[href="/parity.css"]')) document.head.append(el("link", { rel: "stylesheet", href: "/parity.css" }));
})();

const STATE = { card_in: "Card in", searching: "Searching", in_match: "Matched", online: "Online", idle: "Idle" };
const PL_MATCHED_TIP = "The server assigned a room. Players may still be connecting or in practice; this does not confirm that a battle has started.";
// [2026-11-20 quality] bars + wired/Wi-Fi from the matchmaker's probes. [2026-11-22] No relay link-quality word:
// only bars and the connection type are shown; the rating is still reported, never shown.
// [2026-11-20 region] + the server's region chip
// [2026-12-10 bars] r.barsMeasured === false: that player's server doesn't measure bars, so show a dash.
// withBarsFlag copies a list reply's barsMeasured (false only) onto each of its rows.
const withBarsFlag = (p, list) => list?.barsMeasured === false ? { ...p, barsMeasured: false } : p;
const badges = r => el("span", { class: "badges" }, r.barsMeasured === false && window.exvs2QNone ? window.exvs2QNone() : window.exvs2QIcon(r.bars, r.connection, r.rttMs), window.exvs2RegionChip?.(r.region), window.exvs2ViaChip?.(r.via));
const ver = (v, col = "") => el("td", { "data-label": col === " plgame" ? "Game" : "Client", class: "ver" + col + (!v || v === "unknown" ? " muted" : ""), text: v || "unknown", title: v && v !== "unknown" ? v : null });
// [2026-12-13 players fit] On a narrow panel the Client and Game columns are hidden (parity.css, container queries on .plfit) and
// this one "Versions" cell shows both, stacked and shortened with an ellipsis; the full text is in its tooltip.
const versCell = p => {
  const c = p.clientVersion && p.clientVersion !== "unknown" ? p.clientVersion : "", g = p.gameVersion && p.gameVersion !== "unknown" ? p.gameVersion : "";
  const td = el("td", { "data-label": "Versions", class: "plvers" + (!c && !g ? " muted" : ""), title: `Client: ${c || "unknown"}\nGame: ${g || "unknown"}` },
    el("span", { class: "plvers-c", text: c || "unknown" }), el("span", { class: "plvers-g", text: g || "unknown" }));
  return td;
};
// 2026-11-19 flair: numbers from the card, named from the operator's own labels file (no art, no shipped names)
const CLASS = { 1: "Pilot", 2: "Valiant", 3: "Ace", 4: "Extreme" };
// [2026-12-08] No Badge column. Favorite suit: the suit's picture from the player's own image folder (/api/img, never
// shipped), the name beside it; a missing picture leaves just the name. Class/Grade: a small tier chip drawn by this page
// (the game's class art isn't in any image folder) and the name, e.g. "Extreme 2".
const suitNameOf = (p, labels) => (labels?.suits || {})[String(p.favMsId)] || (window.exvs2SuitDisplay ? window.exvs2SuitDisplay(p.favMsId) : `MS #${p.favMsId}`);
const suitCell = (p, labels) => {
  if (!p.favMsId) return el("td", { class: "plsuit plsuit-none", "data-label": "Favorite suit", text: "—" });
  const name = suitNameOf(p, labels);
  const td = el("td", { class: "plsuit", "data-label": "Favorite suit" });
  const path = window.exvs2GamePicPath ? window.exvs2GamePicPath("suit", p.favMsId) : "";
  if (path) {
    const img = el("img", { class: "plsuit-pic", src: path, alt: "", loading: "lazy", decoding: "async" });
    img.addEventListener("error", () => img.remove(), { once: true });
    td.append(img);
  }
  td.append(el("span", { text: name }));
  return td;
};
// [2026-12-08] the game's own class plate when this PC's game files gave us one (/api/classplates, made locally from the
// player's files, never bundled); the grade number goes on top like in the game. Otherwise the drawn chip.
let PL_PLATES = false, plPlatesAt = 0;
const plLoadPlates = async () => {
  if (PL_PLATES || Date.now() - plPlatesAt < 30000) return;   // [2026-12-13 perf] not asked again on every refresh while the game files aren't read
  plPlatesAt = Date.now();
  try { PL_PLATES = !!(await api("/api/classplates")).ready; } catch { PL_PLATES = false; }
};
const classChip = (cls, g) => el("span", { class: "clschip t" + cls, "aria-hidden": "true" }, el("b", { text: CLASS[cls][0] }), g ? el("i", { text: String(g) }) : null);
const classCell = p => {
  if (!CLASS[p.classId]) return el("td", { class: "plclass", "data-label": "Class/Grade", text: "—" });
  const g = p.grade >= 1 && p.grade <= 10 ? p.grade : 0;
  let art = classChip(p.classId, g);
  if (PL_PLATES) {
    const img = el("img", { class: "plplate-img", src: `/api/classplate/${p.classId}`, alt: "", loading: "lazy", decoding: "async" });
    art = el("span", { class: "plplate", "aria-hidden": "true" }, img, g ? el("b", { text: String(g) }) : null);
    img.addEventListener("error", () => art.replaceWith(classChip(p.classId, g)), { once: true });
  }
  return el("td", { class: "plclass", "data-label": "Class/Grade", translate: "no" }, art, el("span", { text: CLASS[p.classId] + (g ? " " + g : "") }));
};
// [2026-12-13] Player level: the player-level picture from the Client's image source (the same /api/img folder Leaderboards and My card
// use; nothing is bundled) and "Lv. N" beside it. Without the picture just the text shows. 0 / not sent (an older matchmaker, or a
// player who hides it in the game's own card settings) shows a dash.
const levelCell = p => {
  const n = Math.floor(Number(p.level));
  if (!(n >= 1)) return el("td", { class: "pllevel muted", "data-label": "Level", text: "—" });
  const td = el("td", { class: "pllevel", "data-label": "Level", translate: "no" });
  if (n <= 1000) {
    const img = el("img", { class: "pllevel-pic", src: `/api/img/player_level/0/${n}.webp`, alt: "", loading: "lazy", decoding: "async" });
    img.addEventListener("error", () => img.remove(), { once: true });
    td.append(img);
  }
  td.append(el("span", { text: "Lv. " + n }));
  return td;
};
// [2026-12-13 perf] The three flair cells of a row, each with a signature: the table only rebuilds a cell whose signature changed,
// so the suit and class pictures are not created (and asked for) again on every refresh.
const flairParts = (p, labels) => [
  [p.favMsId ? p.favMsId + "|" + suitNameOf(p, labels) : "-", () => suitCell(p, labels)],
  [CLASS[p.classId] ? [p.classId, p.grade >= 1 && p.grade <= 10 ? p.grade : 0, PL_PLATES ? 1 : 0].join("/") : "-", () => classCell(p)],
  [p.level >= 1 ? String(p.level) : "-", () => levelCell(p)],
];
// [2026-12-13 perf] A table body that keeps one <tr> per player and one <td> per column. update(items) takes [{ key, cls, title,
// cells: [[signature, build], ...] }]: a row that is still there keeps its node, a cell whose signature is unchanged is left alone,
// a changed cell is replaced, new rows are added, rows that left are removed and the order is fixed with the fewest moves.
// Nothing is rebuilt when nothing changed (the usual refresh). A key that appears twice gets a ~2, ~3 suffix. Returns the counts.
// plKeyedTable:begin
const plKeyedTable = tbody => {
  const rows = new Map();
  return {
    size: () => rows.size,
    update(items) {
      const seen = new Set(), order = [];
      let built = 0, kept = 0;
      for (const it of items) {
        let key = it.key, n = 1;
        while (seen.has(key)) key = it.key + "~" + (++n);
        seen.add(key);
        let r = rows.get(key);
        if (!r) { r = { tr: document.createElement("tr"), cells: [], cls: "", title: null }; rows.set(key, r); }
        const cls = it.cls || "", title = it.title == null ? null : it.title;
        if (r.cls !== cls) { r.tr.className = cls; r.cls = cls; }
        if (r.title !== title) { if (title == null) r.tr.removeAttribute("title"); else r.tr.setAttribute("title", title); r.title = title; }
        // [2026-12-17 player views] optional data-* on the row (in a match, sort keys), set only when they change
        if (it.data) for (const k in it.data) { const v = it.data[k] == null ? null : String(it.data[k]); if (r.tr.getAttribute("data-" + k) !== v) { if (v == null) r.tr.removeAttribute("data-" + k); else r.tr.setAttribute("data-" + k, v); } }
        it.cells.forEach((cell, i) => {
          const c = r.cells[i];
          if (c && c.sig === cell[0]) { kept++; return; }
          const td = cell[1]();
          built++;
          if (c) c.td.replaceWith(td); else r.tr.append(td);
          r.cells[i] = { sig: cell[0], td };
        });
        while (r.cells.length > it.cells.length) r.cells.pop().td.remove();
        order.push(r.tr);
      }
      for (const k of [...rows.keys()]) if (!seen.has(k)) rows.delete(k);
      let cur = tbody.firstChild;
      for (const tr of order) { if (cur === tr) cur = cur.nextSibling; else tbody.insertBefore(tr, cur); }
      while (cur) { const next = cur.nextSibling; cur.remove(); cur = next; }
      return { built, kept, rows: order.length };
    },
  };
};
// plKeyedTable:end
// [2026-12-13 perf] fn runs once, ms after the last call (a burst of filter clicks repaints once). .now() runs it at once.
// plDebounce:begin
const plDebounce = (fn, ms) => {
  let t = 0;
  const f = () => { clearTimeout(t); t = setTimeout(() => { t = 0; fn(); }, ms); };
  f.now = () => { clearTimeout(t); t = 0; fn(); };
  return f;
};
// plDebounce:end
const emptyRow = (n, t) => el("tr", {}, el("td", { colspan: n, class: "muted", text: t }));
const emptyItem = (n, t) => ({ key: "~empty", cells: [[n + "|" + t, () => el("td", { colspan: n, class: "muted", text: t })]] });

// [2026-11-19] LM seat map (/api/lm/seats). Shared by Status (read-only) and Cabs (click a cab, then a free seat).
// Same look as the old web UI / launcher "LM Seats" map: 4 x 4 tiles, each with the seat name, a coloured state word
// (FREE green, TAKEN red, HELD amber, YOURS blue, FULL grey) and who is on it; the tile border takes the state colour
// (inset highlight for YOURS and a picked cab; border stays 1px so tiles don't jump), FULL tiles are dimmed, and a legend with the same colours sits above the map.
const SEATKIND = { free: "free", here: "yours", hub: "taken", elsewhere: "taken", held: "held" };
const SEATWORD = { free: "FREE", taken: "TAKEN", held: "HELD", yours: "YOURS", full: "FULL" };
const SEATLEGEND = {
  free: "Nobody on it: you can pick it.",
  taken: "A cab from another home is playing on it. It keeps its seat.",
  held: "That home's relay dropped; the hub keeps the seat for about a minute.",
  yours: "One of this PC's cabs.",
  full: "Free, but the LM has no room for another cab.",
};
const seatTime = t => t ? new Date(t).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) : "";
const seatKind = (s, full) => { const k = SEATKIND[s.state] || "full"; return k === "free" && full ? "full" : k; };
const seatTip = (s, k) => {
  const since = seatTime(s.sinceUtc), name = s.label;
  const who = s.cab || s.home || "another home";
  return k === "free" ? `${name} is free.` + (s.cab ? ` ${s.cab} is set to this seat but not connected.` : "") + (s.server ? ` Server: ${s.server}.` : "")
    : k === "taken" ? `${name} is in use by ${who}${since ? " since " + since : ""}. The cab already playing keeps its seat.`
    : k === "held" ? `${name} is held for ${who}, whose relay is reconnecting.`
    : k === "yours" ? `${name}: ${s.cab || "your cab"}${since ? " (since " + since + ")" : ""}.` + (s.card ? ` Card: ${s.card}.` : "") + (s.server ? ` Server: ${s.server}.` : "") + (s.serverPending && s.serverNext ? ` Next start: ${s.serverNext}.` : "")
    : `${name} is free, but the LM is full.`;
};
window.exvs2SeatLegend = box => {
  if (!box || box.parentElement?.querySelector(":scope > .seatlegend")) return;
  box.before(el("div", { class: "seatlegend", role: "list", "aria-label": "Seat colors" },
    ...Object.keys(SEATWORD).map(k => el("span", { class: "seatchip s-" + k, role: "listitem", title: SEATLEGEND[k], text: SEATWORD[k] }))));
};
// [2026-11-19] The old web UI's LM card around the map: LM name with chips (built-in / relay, shared or not, you are
// here), "N / M cabs · F free seats · shared", a fill bar (red when full), the legend sits above it like the old LmLegend, then the 4 x 4 tiles.
const lmCardHead = (box, m, takenCount) => {
  let head = box.parentElement && box.parentElement.querySelector(":scope > .lmhead");
  if (!head) { head = el("div", { class: "lmhead" }); box.before(head); box.closest(".card, section")?.classList.add("lmcard"); }
  const free = m.seats.filter(s => s.state === "free").length, max = m.maxCabs || m.seats.length;
  const chip = (t, cls) => el("span", { class: "lmchip " + (cls || ""), text: t });
  const here = m.seats.some(s => s.mine || (s.cab && s.state === "here"));
  const bar = el("div", { class: "lmbar" + (free === 0 ? " full" : ""), role: "progressbar", "aria-valuemin": 0, "aria-valuemax": max, "aria-valuenow": takenCount }, el("i"));
  bar.firstChild.style.width = Math.min(100, 100 * takenCount / Math.max(1, max)) + "%";
  head.replaceChildren(
    el("div", { class: "lmtitle" }, el("b", { text: m.lm || "LM" }), chip(m.mode === "relay" ? "Relay" : "Built-in", "info"), here ? chip("Your cab is here", "ok") : null,
      el("span", { class: "lmcount", "data-mo-count": "lmcount-" + (m.lmId || m.lm || ""), text: `${takenCount} / ${max} cabs · ${free} free seat${free === 1 ? "" : "s"} · ${m.shared ? "shared" : "isolated"}` })),
    bar);
};
const seatWho = (s, k) => s.state === "free" ? (s.cab ? s.cab + " (not connected)" : "")
  : s.cab || (s.mine ? "Your card" : "") || s.home || (k === "taken" || k === "held" ? "Another home" : "");
const seatFp = (s, opt, full) => {
  const k = seatKind(s, full);
  const extra = opt.cls ? opt.cls(s) : "";
  const dis = !!(opt.click && opt.disabled && opt.disabled(s));
  return [s.seat, s.state, k, s.taken, s.cab, s.cabId, s.card, s.mine, s.home, s.sinceUtc, s.label, extra, seatWho(s, k), dis, !!opt.click, s.server || "", s.serverPending ? 1 : 0, s.serverNext || ""].join("\x1f");
};
const seatServer = s => s.server ? (s.server + (s.serverPending && s.serverNext ? " → " + s.serverNext : "")) : "";
const paintTile = (tile, s, opt, full) => {
  const k = seatKind(s, full);
  const extra = opt.cls ? opt.cls(s) : "";
  const picked = /(?:^| )picked\b/.test(extra);
  const who = seatWho(s, k);
  tile.querySelector(".seatname").textContent = s.label;
  tile.querySelector(".seatword").textContent = SEATWORD[k];
  tile.querySelector(".seatwho").textContent = who || "\u00a0";
  let cardEl = tile.querySelector(".seatcard");
  if (s.card && s.cab) {
    if (!cardEl) { cardEl = el("small", { class: "seatcard" }); tile.append(cardEl); }
    cardEl.textContent = s.card; cardEl.dataset.pname = s.card;
  } else if (cardEl) cardEl.remove();
  let srvEl = tile.querySelector(".seatserver");
  const srv = seatServer(s);
  if (srv) {
    if (!srvEl) { srvEl = el("small", { class: "seatserver" }); tile.append(srvEl); }
    srvEl.textContent = srv;
  } else if (srvEl) srvEl.remove();
  tile.className = `seat s-${k} ${s.state}` + (s.mine ? " mine" : "") + (picked ? " picked" : "") + (extra ? " " + extra : "");
  tile.dataset.seat = s.seat ?? "";
  tile.dataset.state = k;
  tile.title = seatTip(s, k);
  if (opt.click) { tile.onclick = () => opt.click(s); tile.disabled = !!(opt.disabled && opt.disabled(s)); }
};
const makeTile = (s, opt, full) => {
  const k = seatKind(s, full);
  const extra = opt.cls ? opt.cls(s) : "";
  const picked = /(?:^| )picked\b/.test(extra);
  const who = seatWho(s, k);
  const lines = [el("b", { class: "seatname", text: s.label }),
    el("span", { class: "seatword", text: SEATWORD[k] }),
    el("span", { class: "seatwho", text: who || "\u00a0" })];
  if (s.card && s.cab) lines.push(el("small", { class: "seatcard", text: s.card, "data-pname": s.card }));
  if (seatServer(s)) lines.push(el("small", { class: "seatserver", text: seatServer(s) }));
  const cls = `seat s-${k} ${s.state}` + (s.mine ? " mine" : "") + (picked ? " picked" : "") + (extra ? " " + extra : "");
  const attrs = { class: cls, "data-seat": s.seat ?? "", "data-state": k, title: seatTip(s, k) };
  const tile = opt.click ? el("button", { type: "button", ...attrs, onclick: () => opt.click(s) }, ...lines) : el("div", attrs, ...lines);
  if (opt.click && opt.disabled && opt.disabled(s)) tile.disabled = true;
  return tile;
};
window.exvs2SeatMap = (box, m, opt = {}) => {
  window.exvs2SeatLegend(box);
  const takenCount = m.seats.filter(s => s.taken).length;
  lmCardHead(box, m, takenCount);
  const full = !!m.maxCabs && takenCount >= m.maxCabs;
  const fp = m.seats.map(s => seatFp(s, opt, full)).join(";");
  const wantBtn = !!opt.click;
  const reuse = box.dataset.fp != null && box.children.length === m.seats.length
    && [...box.children].every(n => n.classList.contains("seat") && (n.tagName === "BUTTON") === wantBtn);
  if (reuse && box.dataset.fp === fp) {
    if (opt.hub !== false) { const hub = $(opt.hubSel || "#seathub"); if (hub) { const msg = m.hub && m.hub.message; hub.hidden = !msg; hub.textContent = msg || ""; } }
    return;
  }
  if (reuse) m.seats.forEach((s, i) => paintTile(box.children[i], s, opt, full));
  else box.replaceChildren(...m.seats.map(s => makeTile(s, opt, full)));
  box.dataset.fp = fp;
  window.exvs2DecorateNames?.(box);   // [2026-11-20 quality] bars next to card names on taken seats
  if (opt.hub !== false) {
    const hub = $(opt.hubSel || "#seathub");
    if (hub) { const msg = m.hub && m.hub.message; hub.hidden = !msg; hub.textContent = msg || ""; }
  }
};
window.exvs2HubLms = (host, m, opt = {}) => {
  if (!host) return;
  const all = m.hubLms || [];
  const refused = m.mode === "relay" && all.length && !all.some(l => l.joined);
  const show = all.length > 1 || refused;
  if (!show) { host.hidden = true; host.replaceChildren(); delete host.dataset.fp; return; }
  host.hidden = false;
  const others = all.filter(l => !l.joined);
  const list = others.length ? others : all;
  const fp = JSON.stringify(list.map(l => [l.id, l.name, l.description, l.joined, l.used, l.free, l.maxCabs, l.shared, l.isDefault, l.seats]));
  if (host.dataset.fp === fp && host.children.length === list.length) {
    list.forEach((l, i) => {
      const box = host.children[i].querySelector(".seatmap");
      if (box) window.exvs2SeatMap(box, { mode: m.mode, lm: l.name, lmId: l.id, shared: l.shared, maxCabs: l.maxCabs, seats: l.seats }, { hub: false });
    });
    return;
  }
  host.dataset.fp = fp;
  host.replaceChildren(...list.map(l => {
    const box = el("div", { class: "seatmap", "data-lmid": l.id || l.name || "" });
    const intro = el("p", { class: "muted", text: (l.description || "") + (l.joined ? " (this PC is on this LM)" : "") });
    if (!l.description && !l.joined) intro.hidden = true;
    const actions = opt.switchLm && !l.joined
      ? el("div", { class: "row" }, el("button", { type: "button", text: "Switch to this LM", onclick: () => opt.switchLm(l) }))
      : null;
    const card = el("section", { class: "card lmcard" }, intro, box, actions);
    card._hubLm = l;
    return card;
  }));
  for (const card of host.children) {
    const l = card._hubLm;
    window.exvs2SeatMap(card.querySelector(".seatmap"), { mode: m.mode, lm: l.name, lmId: l.id, shared: l.shared, maxCabs: l.maxCabs, seats: l.seats }, { hub: false });
  }
};
if ((document.body?.dataset.page === "home" || document.body?.dataset.page === "index") && $("#seatmap")) {
  const drawMap = async () => { try { const m = await api("/api/lm/seats"); window.exvs2SeatMap($("#seatmap"), m); window.exvs2HubLms($("#hublms"), m); } catch { } };
  drawMap(); pollVisible(drawMap, 5000);
}

// [2026-12-08 cross-match] A player's private room on a server that isn't linked to the one in use can't be joined from here
// (the code join goes through your own server). Only a known "not-linked" counts; linked, yours and unknown (older master, no
// master, lookup failed) stay clickable. plCrossRel: saved server id -> "active" | "linked" | "not-linked" | "unknown".
// plNotLinked:begin
const plNotLinked = (rel, serverId) => !!serverId && !!rel && rel[serverId] === "not-linked";
// plNotLinked:end

// [2026-12-13 server tags] The small tag in the Server column: which servers can match with yours. It uses only what the Client already
// has: the saved server list (which one is in use) and the cross-match links from /api/op/crossmatch (the player's own master list).
// "active" -> Your server, "linked" -> Cross-server, "not-linked" -> Not linked. "unknown" (no master list, an older master, a server
// the master doesn't list, link info too old) gets no tag: nothing is guessed.
// plServerTag:begin
const PL_SERVER_TAGS = {
  yours: { text: "Your server", title: "The matchmaking server this Client plays on." },
  cross: { text: "Cross-server", title: "Linked to your server: its players can be matched with you." },
  none: { text: "Not linked", title: "Not linked to your server: its players can't be matched with you." },
};
const plServerTag = (rel, serverId, activeId) => {
  if (!serverId) return null;
  const r = rel && rel[serverId];
  if (r === "active" || (activeId && serverId === activeId)) return "yours";
  if (r === "linked") return "cross";
  if (r === "not-linked") return "none";
  return null;
};
// plServerTag:end

// [2026-12-08] Players page, one page with the old Server browser: tabs Players (default), Server, Match preferences, Master list.
// Players has two sub-tabs: "On the matchmaking server" (default) and "At this Client" (#here). Filter chips and the counter
// boxes pick which players show. A player in a public custom room gets a Join link; private rooms are never clickable.
// Players in your current room get a blue pulse while you get ready to battle and a red one when they disconnect, with the
// cab-to-cab ping the hook measured. Older matchmakers send none of the new fields: rows then look like before.
const PL_MODE = { "mix-match": "Mix Match", "free-mixed": "Mix Match", "class-solo": "Class", "class-team": "Class-Team",
  "recruit-ranked": "Class-Team", "recruit-casual": "Partner search", "fes-1on1": "1-on-1 event",
  "free-solo": "Free battle", "free-team": "Free battle", "tag-solo": "Custom room", "tag-team": "Custom room", "tag-mixed": "Custom room",
  "tag-solo-def": "Custom room", "tag-team-def": "Custom room", "tag-mixed-def": "Custom room" };
const PL_FILTERS = [["all", "All"], ["mix", "Mix Match"], ["class", "Class"], ["class-team", "Class-Team"],
  ["public", "Public custom rooms"], ["private", "Private custom rooms"], ["menu", "Main menu"]];
// a counter box can stand for more than one chip (Matchmaking in Class = Class and Class-Team)
const PL_PICK = { all: [], mix: ["mix"], classes: ["class", "class-team"], "class-team": ["class-team"], rooms: ["public", "private"], menu: ["menu"] };
const plMatches = (p, f) => {
  const m = String(p.mode || "").toLowerCase();
  switch (f) {
    case "mix": return m === "mix-match" || m === "free-mixed";
    case "class": return m === "class-solo";
    case "class-team": return m === "class-team" || m === "recruit-ranked";
    case "public": return p.room?.kind === "public";
    case "private": return p.room?.kind === "private";
    case "menu": return p.state === "idle" && p.activity === "menu";
    default: return true;
  }
};
// [2026-12-13 custom room players] When your card is in a custom room, a chip with that room's name ("Room: <name>") filters the
// list to that room's players. Your rooms come from /api/card/rooms (signed-in card only; room ids, never codes). Which one:
// the room your own presence row shows you searching or playing in, else the room picked for your cab, else your only room.
// plMyRoom:begin
const plRoomRef = p => {
  if (!p || !p.room) return null;
  if (p.room.kind === "public" && p.room.id) return { kind: "public", id: String(p.room.id) };
  if (p.privateRoom && p.privateRoom.id) return { kind: "private", id: String(p.privateRoom.id) };
  return { kind: "private", id: null };
};
// rows: [{ p, serverId }]; me: { name, profileKey } or null; mine: /api/card/rooms reply or null
const plMyRoom = (rows, me, mine) => {
  const rooms = (mine && mine.enabled !== false && Array.isArray(mine.rooms)) ? mine.rooms.filter(r => r && r.roomId != null) : [];
  if (!rooms.length) return null;
  const isMe = p => !!me && ((me.profileKey && p.profileKey) ? p.profileKey === me.profileKey : !!me.name && p.name === me.name);
  for (const x of rows || []) {
    if (!isMe(x.p)) continue;
    const ref = plRoomRef(x.p);
    const hit = ref && ref.id != null ? rooms.find(r => String(r.roomId) === ref.id) : null;
    if (hit) return { id: String(hit.roomId), kind: hit.kind === "public" ? "public" : "private", name: hit.name || "" };
  }
  const pick = rooms.find(r => r.selected) || (rooms.length === 1 ? rooms[0] : null);
  return pick ? { id: String(pick.roomId), kind: pick.kind === "public" ? "public" : "private", name: pick.name || "" } : null;
};
const plInMyRoom = (p, room) => { if (!room) return false; const ref = plRoomRef(p); return !!ref && ref.id != null && ref.id === room.id; };
// plMyRoom:end

const plModeText = p => PL_MODE[String(p.mode || "").toLowerCase()] || p.mode || "";
// [2026-12-17 player views] Large (tiles with the suit picture), Medium (bigger rows) and Compact (the list as it was), and a
// file-browser sort: click a column header (again to reverse), or pick from "Sort by". Both remembered in this browser.
// Players in a match are dimmed in every view (and slide right in the list views), from the row's data-inmatch.
// plView:begin
const PL_VIEWS = ["large", "medium", "compact"];
const PL_SORTS = { "": "Usual order", name: "Player", status: "Status", mode: "Match type", bars: "Connection", cls: "Class/Grade", level: "Level", region: "Region", server: "Server" };
const plLs = (k, v) => { try { if (v === undefined) return localStorage.getItem(k); localStorage.setItem(k, v); } catch { } return null; };
const plView = {
  get mode() { const m = plLs("exvs2.players.view"); return PL_VIEWS.includes(m) ? m : "compact"; },
  set mode(m) { if (PL_VIEWS.includes(m)) plLs("exvs2.players.view", m); },
  get sort() { const k = plLs("exvs2.players.sort") || ""; return Object.prototype.hasOwnProperty.call(PL_SORTS, k) ? k : ""; },
  set sort(k) { plLs("exvs2.players.sort", k || ""); },
  get dir() { return plLs("exvs2.players.sortDir") === "desc" ? -1 : 1; },
  set dir(d) { plLs("exvs2.players.sortDir", d < 0 ? "desc" : "asc"); },
};
const PL_STATE_ORDER = { in_match: 0, searching: 1, online: 2, card_in: 3, idle: 4 };
const plInMatch = p => p.state === "in_match";
// [2026-12-17 medium cards] the row also says its state (or activity), so the Medium cards can color the status pill
const plStateKey = p => String(((p.state === "idle" || p.state === "card_in") && PL_ACTIVITY[p.activity] ? p.activity : p.state) || "").toLowerCase().replace(/[^a-z_]/g, "") || null;
// the row's data-inmatch and the assignment tag the Large tiles show (in the chosen language)
const plRowData = p => ({ ...(plInMatch(p) ? { inmatch: "1", "inmatch-label": window.exvs2I18n ? window.exvs2I18n.tr("Matched") : "Matched" } : { inmatch: null, "inmatch-label": null }), state: plStateKey(p) });
// the value a player sorts by; numbers sort as numbers, words without case, empty values last
const plSortValue = (p, key, serverLabel) => {
  switch (key) {
    case "name": return String(p.name || "").toLowerCase();
    case "status": return PL_STATE_ORDER[p.state] ?? 9;
    case "mode": return plModeText(p).toLowerCase();
    case "bars": return p.barsMeasured === false ? null : Number(p.bars) || 0;
    case "cls": return CLASS[p.classId] ? p.classId * 100 + (p.grade >= 1 && p.grade <= 10 ? p.grade : 0) : null;
    case "level": return Number(p.level) >= 1 ? Math.floor(Number(p.level)) : null;
    case "region": return p.region ? String(p.region).toLowerCase() : null;
    case "server": return serverLabel ? String(serverLabel).toLowerCase() : null;
    default: return null;
  }
};
const plSortRows = (rows, key, dir, getP = x => x.p, getSrv = x => x.serverLabel) => {
  if (!key) return rows;
  const vals = rows.map((x, i) => ({ x, i, v: plSortValue(getP(x), key, getSrv(x)) }));
  vals.sort((a, b) => {
    const an = a.v == null || a.v === "", bn = b.v == null || b.v === "";
    if (an !== bn) return an ? 1 : -1;   // empty values stay last either way
    if (!an) {
      const c = typeof a.v === "number" && typeof b.v === "number" ? a.v - b.v : String(a.v).localeCompare(String(b.v));
      if (c) return c * dir;
    }
    return a.i - b.i;
  });
  return vals.map(v => v.x);
};
// plView:end
// [2026-12-16] One small line under a Players-page name. The words are the same short labels Current room already shows
// (closed or changed game port, no IPv6, couldn't connect, quit while loading, older hook, and the rest). "Disconnected" is left off when a
// more specific label is already there. Pair trouble has no label on one player, so it stays on Current room.
// plNameNotes:begin
const PL_IPV6 = "No IPv6", PL_IPV6_TIP = "This player's PC has no IPv6";
const PL_DROP = "Disconnected", PL_DROP_TIP = "Disconnected or failed to load, so the match ended early.";
const PL_OLDER = "Older hook", PL_OLDER_TIP = "This player's hook is older than the room needs.";
const PL_DIFF = "Different hook", PL_DIFF_TIP = "A different XINPUT9_1_0.dll is here, so online play is blocked.";
const plDisconnectParts = seat => {
  if (!seat || seat.cpu || seat.hidden || !seat.name) return [];
  const parts = [];
  const add = (text, tip) => { if (text) parts.push({ text, tip: tip || "" }); };
  if (seat.issue && seat.issue.pill) add(seat.issue.pill, seat.issue.tip);
  if (seat.portIssue && seat.portIssue.pill) add(seat.portIssue.pill, seat.portIssue.tip);
  if (seat.noIpv6) add(PL_IPV6, PL_IPV6_TIP);
  // [2026-12-16 load exit] a quit or process end while loading: the same pill words and tip as Current room
  if (seat.loadExit && seat.loadExit.pill) add(seat.loadExit.pill, seat.loadExit.tip);
  if (seat.dropped && parts.length === 0) add(PL_DROP, PL_DROP_TIP);
  return parts;
};
const plHookParts = (hookNote, already) => {
  const parts = [];
  const has = t => already.some(p => p.text === t) || parts.some(p => p.text === t);
  if ((hookNote === "older" || hookNote === "both") && !has(PL_OLDER)) parts.push({ text: PL_OLDER, tip: PL_OLDER_TIP });
  if ((hookNote === "different" || hookNote === "both") && !has(PL_DIFF)) parts.push({ text: PL_DIFF, tip: PL_DIFF_TIP });
  return parts;
};
// [2026-12-20 standing player list tags] what the player's own Client reported with its presence, shown at any time: "No IPv6",
// "Port not opened" or "Port changed". Only an explicit false / "closed" / "changed" counts, so an older Client or matchmaker (which
// sends nothing) never gets a tag. A label the room already put on this player is not repeated.
const PL_PORT_CLOSED = "Port not opened", PL_PORT_CHANGED = "Port changed";
const plStandingParts = (p, already) => {
  const parts = [];
  if (!p || !p.name) return parts;
  const has = t => already.some(x => x.text === t);
  const ps = p.portStatus;
  if (ps === "closed" && !has(PL_PORT_CLOSED)) parts.push({ text: PL_PORT_CLOSED, tip: "This player's router didn't open their game port automatically." });
  if (ps === "changed" && !has(PL_PORT_CHANGED)) parts.push({ text: PL_PORT_CHANGED, tip: "This player's router opened their game port on a different port number." });
  if (p.ipv6 === false && !has(PL_IPV6)) parts.push({ text: PL_IPV6, tip: PL_IPV6_TIP });
  return parts;
};
const plNameNote = (seat, hookNote, p) => {
  const disc = plDisconnectParts(seat);
  const standing = plStandingParts(p, disc);
  const parts = disc.concat(standing, plHookParts(hookNote, disc.concat(standing)));
  if (!parts.length) return null;
  const title = parts.map(p => p.tip).filter(Boolean).join(" ");
  return { text: parts.map(p => p.text).join(" · "), title: title || null };
};
// plNameNotes:end
// Live seats (including you) are the only disconnect line while that room is live. After it ends, the newest finished
// room that still has a line is used. A live seat with nothing to say hides an older room's line. Hidden, CPU and unnamed seats are skipped.
// plNoteSeat:begin
const plNoteSeatIndex = rooms => {
  const liveKey = new Map(), liveName = new Map(), pastKey = new Map(), pastName = new Map();
  const put = (byKey, byName, s) => {
    if (s.profileKey) { if (!byKey.has(s.profileKey)) byKey.set(s.profileKey, s); }
    else if (s.name && !byName.has(s.name)) byName.set(s.name, s);
  };
  const find = (byKey, byName, s) => (s.profileKey && byKey.get(s.profileKey)) || (!s.profileKey && byName.get(s.name)) || null;
  const usable = s => s && !s.cpu && !s.hidden && s.name;
  for (const room of rooms || []) {
    if (!room || room.state !== "live") continue;
    for (const s of room.seats || []) if (usable(s)) put(liveKey, liveName, s);
  }
  for (const room of rooms || []) {
    if (!room || room.state === "live") continue;
    for (const s of room.seats || []) {
      if (!usable(s) || find(liveKey, liveName, s) || !plDisconnectParts(s).length) continue;
      put(pastKey, pastName, s);
    }
  }
  return { liveKey, liveName, pastKey, pastName };
};
const plNoteSeat = (index, p) => {
  if (!index || !p) return null;
  const live = (p.profileKey && index.liveKey.get(p.profileKey)) || index.liveName.get(p.name);
  if (live) return plDisconnectParts(live).length ? live : null;
  return (p.profileKey && index.pastKey.get(p.profileKey)) || index.pastName.get(p.name) || null;
};
// plNoteSeat:end
// [2026-12-08] the other players in (or connecting to) your current room go to the top of both player lists. Your own row
// stays where the list put it. Stable: each group keeps the order the server sent, so rows don't jump on refresh.
// inRoom(x) says whether a row is one of those other players.
// plRoomFirst:begin
const plRoomFirst = (rows, inRoom) => {
  const top = [], rest = [];
  for (const x of rows || []) (inRoom(x) ? top : rest).push(x);
  return top.concat(rest);
};
// plRoomFirst:end
// [2026-12-16 highlight] Seats that light up a Players row: the other people in a live room that includes the viewer.
// The viewer is a seat marked you (a signed-in card). On this PC the operator view of /api/room/current never sets you
// and marks the local seat here instead, so here counts as the viewer when no seat is marked you. The viewer's own
// seat is not highlighted. CPU, hidden, and nameless seats are not. A live room with no viewer seat contributes
// nothing, so players in a room that does not include the viewer stay plain. Dropped stays on the seat: someone who
// left the room still gets the red row. connecting is copied from the room: true until everyoneIn, which is set
// only once a cab here has reached the battle or the result screen and no cab here is still earlier than that.
// plHighlightSeats:begin
const plHighlightSeats = rooms => {
  const list = Array.isArray(rooms) ? rooms : [];
  const signedIn = list.some(r => (r?.seats || []).some(s => s && !s.cpu && s.you));
  const viewer = s => !!(s && !s.cpu && (s.you || (!signedIn && s.here)));
  const out = [];
  for (const room of list) {
    if (!room || room.state !== "live") continue;
    const seats = room.seats || [];
    if (!seats.some(viewer)) continue;
    const connecting = room.everyoneIn !== true;
    for (const s of seats) {
      if (!s || viewer(s) || s.cpu || s.hidden || !s.name) continue;
      out.push({ ...s, connecting });
    }
  }
  return out;
};
// plHighlightSeats:end
// [2026-12-16] Yellow while they may still be connecting (the battle has not started here). Blue once everyoneIn is
// set: a cab here is in the battle or on the result screen, so everyone is in the room. Red stays for a player who dropped.
// plRowTone:begin
const plRowTone = seat => {
  if (!seat) return { cls: "", title: null };
  if (seat.dropped) return { cls: "pl-dropped-row", title: "Disconnected from your room" };
  if (seat.connecting) return { cls: "pl-connecting-row", title: "May be connecting to you" };
  return { cls: "pl-matched-row", title: "In your room" };
};
// plRowTone:end
const PL_ACTIVITY = { menu: "Main menu", offline: "Playing offline", practice: "Practice", training: "Training" };
// Idle on the server list, and Card in on At this Client, both use the activity word when we have one.
const plActivityWord = p => (p.state === "idle" || p.state === "card_in") && PL_ACTIVITY[p.activity] ? PL_ACTIVITY[p.activity] : null;

pages.players = async () => {
  // page tabs: only the Players tab for a non-operator (the Server tabs are the operator's)
  if (!status.operatorAccess) {
    $$('#srvtabs .tab[data-op], [data-srvtab]:not([data-srvtab="players"])').forEach(n => n.remove());
    $("#srvtabs")?.setAttribute("hidden", "");
  }
  // an old /servers link (redirected here as ?from=servers) with no #hash opens the Server tab
  if (new URLSearchParams(location.search).get("from") === "servers") {
    history.replaceState(null, "", "/players" + (location.hash && location.hash !== "#" ? location.hash : (status.operatorAccess ? "#servers" : "")));
  }
  // [2026-12-13 perf] tabOn: the Players page tab is the one showing (the other page tabs ask for nothing); kick() refreshes now.
  let tabOn = true, kick = null;
  window.exvs2PlayersTabs?.(id => { tabOn = id === "players"; if (tabOn) kick?.(); });
  // sub-tabs: #here opens At this Client
  const subApply = (id, write) => {
    if (id !== "here") id = "server";
    $$("#plsubtabs .tab").forEach(b => { const on = b.dataset.plsub === id; b.classList.toggle("on", on); b.setAttribute("aria-selected", String(on)); });
    $$("[data-plpanel]").forEach(n => { n.hidden = n.dataset.plpanel !== id; });
    if (write) history.replaceState(null, "", location.pathname + location.search + (id === "here" ? "#here" : "#players"));
    if (id === "here") kick?.();   // the Client's own cards are only read while this tab shows
  };
  const hashSub = () => ((location.hash || "").replace(/^#/, "").toLowerCase() === "here" ? "here" : "server");
  $$("#plsubtabs .tab").forEach(b => b.addEventListener("click", () => subApply(b.dataset.plsub, true)));
  window.addEventListener("hashchange", () => subApply(hashSub(), false));
  subApply(hashSub(), false);
  if (status.operatorAccess && $("#srvrows")) { try { await pages.servers(); } catch (e) { banner(e.message, "bad"); } }

  // filters (chips) and the counter boxes that turn them on
  const on = new Set();
  let lastPaint = null;
  // [2026-12-13 custom room players] your custom room, or null (chip hidden)
  let myRoom = null, myRoomSig = null, myRooms = null, myRoomsAt = 0, meCard = null;
  const paintChips = () => {
    const host = $("#plfilters"); if (!host) return;
    const sig = myRoom ? myRoom.id + "|" + myRoom.name : "";
    if (!host.children.length || sig !== myRoomSig) {
      myRoomSig = sig;
      const chips = PL_FILTERS.map(([id, text]) =>
        el("button", { type: "button", class: "chip plchip", "data-f": id, "aria-pressed": "false", text, onclick: () => toggle(id) }));
      if (myRoom) chips.push(el("button", { type: "button", class: "chip plchip plroomchip", "data-f": "myroom", "aria-pressed": "false",
        title: "Show only the players in your custom room", onclick: () => toggle("myroom") },
        el("span", { text: "Room:" }), " ", el("span", { class: "plroomname", translate: "no", text: myRoom.name || "Your room" })));
      host.replaceChildren(...chips);
    }
    for (const b of host.children) {
      const sel = b.dataset.f === "all" ? on.size === 0 : on.has(b.dataset.f);
      b.classList.toggle("on", sel); b.setAttribute("aria-pressed", String(sel));
    }
    $$("#srvsum [data-filter]").forEach(t => {
      const want = PL_PICK[t.dataset.filter] || [];
      const sel = want.length ? want.length === on.size && want.every(x => on.has(x)) : on.size === 0;
      t.classList.toggle("on", sel); t.setAttribute("aria-pressed", String(sel));
    });
  };
  // [2026-12-13 perf] the chips light up at once; the list repaints once after a burst of clicks
  const repaintSoon = plDebounce(() => lastPaint?.(), 60);
  const toggle = id => {
    if (id === "all") on.clear(); else if (on.has(id)) on.delete(id); else on.add(id);
    paintChips(); repaintSoon();
  };
  const pick = key => {
    on.clear(); for (const f of PL_PICK[key] || []) on.add(f);
    subApply("server", true); paintChips(); repaintSoon.now();
    $("#pltbl")?.scrollIntoView({ block: "nearest", behavior: "smooth" });
  };
  if (status.operatorAccess) window.exvs2MountPlayerCounts($("#srvsum"), { onPick: pick });
  paintChips();
  // [2026-12-17 player views] view buttons, Sort by, and clickable column headers
  const viewTables = () => [$("#pltbl"), $(".plheretbl")].filter(Boolean);
  const SORT_OF_HEAD = { Player: "name", Status: "status", "Match type": "mode", Mode: "mode", Connection: "bars", "Class/Grade": "cls", Level: "level", Server: "server" };
  const paintView = (animate) => {
    const mode = plView.mode, key = plView.sort, dir = plView.dir;
    for (const t of viewTables()) {
      for (const m of PL_VIEWS) t.classList.toggle("plmode-" + m, m === mode);
      if (animate) { t.classList.remove("plmode-in"); void t.offsetWidth; t.classList.add("plmode-in"); }
      const heads = t.tHead?.rows[0]?.cells || [];
      [...heads].forEach(th => {
        const k = th.dataset.sort;
        if (!k) return;
        const sorted = k === key;
        th.classList.toggle("plsorted", sorted);
        th.setAttribute("aria-sort", sorted ? (dir < 0 ? "descending" : "ascending") : "none");
      });
    }
    $$("#plview [data-plview]").forEach(b => { const onNow = b.dataset.plview === mode; b.classList.toggle("on", onNow); b.setAttribute("aria-pressed", String(onNow)); });
    const sel = $("#plsort"); if (sel && sel.value !== key) sel.value = key;
    const dirBtn = $("#plsortdir"); if (dirBtn) { dirBtn.hidden = !key; dirBtn.textContent = dir < 0 ? "▼" : "▲"; dirBtn.title = dir < 0 ? "Sorted high to low (Z to A). Click to reverse." : "Sorted low to high (A to Z). Click to reverse."; }
  };
  const resort = () => { paintView(false); repaintSoon.now(); if (lastHereR) paintHere(lastHereR); };
  const setSort = (key, toggle) => {
    if (toggle && plView.sort === key) plView.dir = -plView.dir;
    else { plView.sort = key; plView.dir = key === "level" || key === "bars" || key === "cls" ? -1 : 1; }
    resort();
  };
  for (const t of viewTables())
    [...(t.tHead?.rows[0]?.cells || [])].forEach(th => {
      const k = SORT_OF_HEAD[th.dataset.head || th.textContent.trim()];
      if (!k || th.dataset.sort) return;
      th.dataset.sort = k; th.tabIndex = 0; th.classList.add("plsortable");
      th.title = "Click to sort. Click again to reverse.";
      th.addEventListener("click", () => setSort(k, true));
      th.addEventListener("keydown", e => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); setSort(k, true); } });
    });
  $$("#plview [data-plview]").forEach(b => b.addEventListener("click", () => { plView.mode = b.dataset.plview; paintView(true); }));
  const sortSel = $("#plsort");
  if (sortSel) {
    sortSel.replaceChildren(...Object.entries(PL_SORTS).map(([k, label]) => el("option", { value: k, text: label })));
    sortSel.addEventListener("change", () => setSort(sortSel.value, false));
  }
  $("#plsortdir")?.addEventListener("click", () => { plView.dir = -plView.dir; resort(); });
  paintView(false);

  // other players who may be connecting to you (yellow), who are in the room (blue), who disconnected (red), and the hook's cab-to-cab ping
  let roomSeats = [], seatByKey = new Map(), seatByName = new Map(), noteIndex = plNoteSeatIndex([]);
  const loadRoom = async () => {
    let rooms = [];
    try {
      const r = await api("/api/room/current");
      // [2026-12-16 highlight] other players in a live room that includes the viewer, from the versus screen through
      // the battle. everyoneIn on that room marks the battle or the result screen. The viewer's own row is not
      // highlighted, and a room that does not include the viewer is skipped.
      roomSeats = plHighlightSeats(r.rooms);
      rooms = r.rooms || [];
    } catch { roomSeats = []; rooms = []; }
    // [2026-12-13 perf] looked up by key or name instead of a scan of the seats for every row (the first seat wins, as before)
    seatByKey = new Map(); seatByName = new Map();
    for (const s of roomSeats) {
      if (s.profileKey) { if (!seatByKey.has(s.profileKey)) seatByKey.set(s.profileKey, s); }
      else if (!seatByName.has(s.name)) seatByName.set(s.name, s);
    }
    noteIndex = plNoteSeatIndex(rooms);
  };
  const seatOf = p => (p.profileKey && seatByKey.get(p.profileKey)) || seatByName.get(p.name);
    const p2p = s => s && s.pingMs > 0 && s.pingSource !== "server" ? s.pingMs : null;

  const joinRoom = (room, serverId) => async e => {
    if (!status.signedInCard) { banner("Sign in with your card on My card to join a room.", "warn"); return; }
    await busy(e.currentTarget, async () => {
      const r = await api("/api/card/rooms/join-public", { roomId: room.id, server: serverId || null });
      banner(r.picked ? `Joined "${room.name || "the room"}" and picked it for your cab. Re-insert your card, then choose Custom Match.` : `Joined "${room.name || "the room"}".`);
    });
  };
  const plLock = () => { const s = document.createElementNS("http://www.w3.org/2000/svg", "svg"); s.setAttribute("viewBox", "0 0 16 16"); s.setAttribute("class", "roomlock"); s.setAttribute("aria-hidden", "true");
    s.innerHTML = '<rect x="3" y="7" width="10" height="7" rx="1.5" fill="none" stroke="currentColor" stroke-width="1.6"/><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2" fill="none" stroke="currentColor" stroke-width="1.6"/>'; return s; };
  // [2026-12-09 relay indicator] the server says this player is on the relay, or the cab-to-cab view of your own room says so
  const relayPill = (p, seat) => p.relayed || seat?.relayed
    ? el("span", { class: "pill relay", title: "Connected through the server relay", text: "Relay" }) : null;
  const statusCell = (p, serverId, serverLabel = null) => {
    const td = el("td", { class: "plstate", "data-label": "Status", title: plInMatch(p) ? PL_MATCHED_TIP : null });
    const base = ((p.state === "idle" || p.state === "card_in") && PL_ACTIVITY[p.activity] ? PL_ACTIVITY[p.activity] : null) || STATE[p.state] || p.state;
    if (p.room) {
      const word = p.state === "in_match" ? "Matched in a custom room" : p.state === "searching" ? "Searching in a custom room" : "In a custom room";
      td.append(el("span", { text: word }));
      if (p.room.kind === "public" && p.room.id) {
        const full = p.room.limit && p.room.members >= p.room.limit;
        const label = `Public: ${p.room.name || "Room"}` + (p.room.limit ? ` (${p.room.members || 0}/${p.room.limit})` : "");
        td.append(" ", full || p.room.open === false
          ? el("span", { class: "pill", text: label + (full ? " · full" : " · closed") })
          : el("button", { type: "button", class: "linkbtn pljoin", text: label + " · Join", title: "Join this public room", onclick: joinRoom(p.room, serverId) }));
      } else {
        // [2026-12-08 private rooms] newer servers send the private room redacted (p.privateRoom: a room id handle, never the code):
        // the pill becomes a link that opens the same code prompt as a locked row on the Open rooms tab. Older servers: plain pill.
        const pr = p.privateRoom && p.privateRoom.id ? p.privateRoom : null;
        if (!pr) td.append(" ", el("span", { class: "pill", text: "Private room" }));
        else {
          const full = pr.limit && pr.members >= pr.limit;
          const label = `Private: ${pr.name || "Room"}` + (pr.limit ? ` (${pr.members || 0}/${pr.limit})` : "");
          if (full || pr.open === false) td.append(" ", el("span", { class: "pill roompriv", title: full ? "This private room is full." : "This private room isn't open right now." }, plLock(), " " + label + (full ? " · full" : " · closed")));
          else if (plNotLinked(plCrossRel, serverId)) {
            // [2026-12-08 cross-match] same pill and one-line note as an unlinked private row on the Open rooms tab; not clickable
            const where = listed.find(x => x.id === serverId)?.label || serverLabel || "that server";
            td.append(" ", el("span", { class: "pill roompriv plprivunlinked" }, plLock(), " " + label), " ",
              el("span", { class: "pill warn", text: "Not linked" }),
              el("div", { class: "muted xmroomnote", text: `Not linked to your server. Switch to ${where} to join.` }));
          }
          else td.append(" ", el("button", { type: "button", class: "linkbtn pljoin plprivjoin", title: "Private room: type its code to join",
            onclick: () => window.exvs2PrivateRoomPrompt({ roomId: pr.id, name: pr.name }) }, plLock(), " " + label + " · Join"));
        }
      }
      return td;
    }
    td.append(el("span", { text: base }));
    if (p.state === "searching" && p.waiting) td.append(" ", el("small", { class: "muted", text: "(waiting in practice)" }));
    return td;
  };
  // [2026-12-13 players fit] data-label names the column, used as the label when a narrow panel stacks each row (parity.css)
  const nameNote = p => plNameNote(plNoteSeat(noteIndex, p), p.hookNote, p);
  const appendNameNote = (td, p) => {
    const note = nameNote(p);
    if (note) td.append(el("div", { class: "pldiscnote", text: note.text, title: note.title }));
  };
  const nameCell = (p, seat) => {
    const td = el("td", { "data-label": "Player" });
    const n = el("span", { class: "plname", text: p.name || "Unnamed player",
      "data-pname": p.name || null, "data-pkey": p.name ? p.profileKey || null : null,
      title: plRowTone(seat).title });
    td.append(n);
    // [2026-12-20 VPN tag] always shown when the player's Client says their game traffic goes through a VPN
    if (p.vpn) td.append(" ", el("span", { class: "pill warn plvpn", "data-pl-vpn": "1", text: "VPN", title: "This player is using a VPN" }));
    appendNameNote(td, p);
    return td;
  };
  // [2026-12-08] Connection column: the bars and wired/Wi-Fi icon (only here, not under the name), plus the hook's
  // cab-to-cab ping for players in your current match
  const connCell = (p, seat) => {
    const td = el("td", { "data-label": "Connection" }, badges(p));
    const ms = p2p(seat);
    if (ms != null) td.append(" ", el("small", { class: "plp2p " + (ms < 80 ? "ping-ok" : ms < 150 ? "ping-mid" : "ping-bad"), text: `${ms} ms cab to cab`, title: "Measured by the hook in your current match" }));
    // [2026-12-20 players list P2P ping] otherwise the P2P ping between you and this player: measured ("42 ms P2P") or
    // estimated from both pings to the server ("~42 ms P2P"). The details are in the tooltip.
    else if (Number.isFinite(p.p2pMs) && p.p2pMs >= 0) {
      const v = Math.round(p.p2pMs), meas = p.p2pMeasured === true;
      let tip;
      if (!meas) tip = "Estimated from both players' ping to the server. Play a match together to measure it.";
      else if (Number.isFinite(p.p2pAgeSeconds) && p.p2pAgeSeconds >= 90) tip = `Measured between your cab and this player's cab, ${Math.round(p.p2pAgeSeconds / 60)} min ago.`;
      else tip = "Measured between your cab and this player's cab.";
      td.append(" ", el("small", { class: "plp2p " + (meas ? "" : "plp2pest ") + (v < 80 ? "ping-ok" : v < 150 ? "ping-mid" : "ping-bad"),
        text: meas ? `${v} ms P2P` : `~${v} ms P2P`, title: tip }));
    }
    // [2026-12-15] this player has a filter on that your connection does not fit: say so, so a new player is not left wondering why they never match
    if (p.blockedByFilter) td.append(el("div", { class: "plfilternote", text: "You can't connect to this player because of a filter.",
      title: "This player has a filter on, and your connection does not meet it, so you can't be matched with them." }));
    return td;
  };

  let listed = [];
  let plCrossRel = {};
  const fillPlayerPicker = () => {
    const sel = $("#plserver"); if (!sel) return;
    const cur = sel.value;
    // Keep the current pick (including All servers) across refreshes. A fresh picker defaults to All servers.
    const keep = sel.options.length > 1 && (cur === "" || listed.some(s => s.id === cur));
    const want = keep ? cur : "";
    sel.replaceChildren(el("option", { value: "", text: "All servers" }), ...listed.map(s => el("option", { value: s.id, text: s.label + (s.active ? " (in use)" : "") })));
    if ([...sel.options].some(o => o.value === want)) sel.value = want;
    else sel.value = "";
  };
  const rowHighlight = seat => plRowTone(seat).cls;
  const rowTitle = seat => plRowTone(seat).title;
  // [2026-12-13 perf] Every row is described as { key, cls, title, cells: [[signature, build], ...] } and handed to a keyed table
  // (plKeyedTable): a refresh with nothing new changes nothing in the page, and a changed player only replaces the cells that changed.
  const remoteTable = plKeyedTable($("#remote")), hereTable = plKeyedTable($("#here"));
  // [2026-12-13 players fit] the stacked narrow layout shows each cell's data-label; copy it from the header cell, which the
  // language support has already translated, so the labels follow the chosen language.
  const plFitLabels = tbody => {
    const table = tbody?.closest("table"), heads = table?.tHead?.rows[0]?.cells;
    if (!heads) return;
    for (const tr of tbody.rows) {
      if (tr.cells.length !== heads.length) continue;
      [...tr.cells].forEach((td, i) => { const t = heads[i].textContent.trim(); if (t && td.getAttribute("data-label") !== t) td.setAttribute("data-label", t); });
    }
  };
  const sigOf = (...a) => JSON.stringify(a);
  // [2026-12-13 server tags] the server's name, then its tag (if the Client knows how it relates to your server)
  const plServerCell = (label, tag) => {
    const td = el("td", { "data-label": "Server" }, el("span", { class: "plsrvname", text: label, title: label }));
    if (tag) td.append(" ", el("span", { class: "pill pl-srvtag pl-srv-" + tag, text: PL_SERVER_TAGS[tag].text, title: PL_SERVER_TAGS[tag].title }));
    return td;
  };
  const playerItem = (p, labels, serverLabel, serverId, showSrv = serverLabel != null) => {
    const seat = seatOf(p);
    const notLinked = plNotLinked(plCrossRel, serverId);
    // [2026-12-16 highlight] the whole row is outlined and tinted. Yellow while that other player may still be
    // connecting, blue once everyone is in the room, red if they disconnected. Your own row is not in this set.
    const cells = [
      [sigOf(p.name, p.profileKey, plRowTone(seat).cls, nameNote(p)?.text || "", !!p.vpn), () => nameCell(p, seat)],
      [sigOf(p.state, p.activity, p.waiting, p.room, p.privateRoom, !!(p.relayed || seat?.relayed), serverId, notLinked, notLinked ? (listed.find(x => x.id === serverId)?.label || serverLabel) : null),
        () => { const td = statusCell(p, serverId, serverLabel); const rpill = relayPill(p, seat); if (rpill) td.append(" ", rpill); return td; }],
      [plModeText(p), () => el("td", { class: "plmode", "data-label": "Mode", text: plModeText(p) })],
      [sigOf(p.bars, p.connection, p.rttMs, p.region, p.via, p.barsMeasured, p2p(seat), p.blockedByFilter, p.p2pMs, p.p2pMeasured, p.p2pAgeSeconds), () => connCell(p, seat)],
      ...flairParts(p, labels),
      [p.clientVersion || "", () => ver(p.clientVersion, " plcli")], [p.gameVersion || "", () => ver(p.gameVersion, " plgame")],
      [sigOf(p.clientVersion, p.gameVersion), () => versCell(p)],
    ];
    if (showSrv && serverLabel != null) {
      const tag = plServerTag(plCrossRel, serverId, listed.find(x => x.active)?.id);
      cells.push([sigOf(serverLabel, tag), () => plServerCell(serverLabel, tag)]);
    }
    return { key: (serverId || "") + "|" + (p.profileKey || "n:" + (p.name || "")), cls: rowHighlight(seat), title: rowTitle(seat), cells, data: plRowData(p) };
  };
  let legendDone = false;
  const ensureLegend = () => {
    if (legendDone || !window.exvs2BarsLegend) return;
    legendDone = true;
    if ($("#qlegend-players")) return;
    const lg = window.exvs2BarsLegend(); lg.id = "qlegend-players";
    $("#srvmsg")?.before(lg);
  };
  const setText = (n, t) => { if (n && n.textContent !== t) n.textContent = t; };
  // rows: [{ p, labels, serverLabel, serverId }]; filtered here so a chip click repaints without asking the servers again
  const paintRemote = (title, msg, rows, showSrv, emptyText) => {
    const rows0 = rows;   // the server order, so "Usual order" can come back after a column sort
    lastPaint = () => paintRemote(title, msg, rows0, showSrv, emptyText);
    const th = $("#plsrvth"); if (th && th.hidden === showSrv) th.hidden = !showSrv;
    const srvLegend = $("#plsrvlegend"); if (srvLegend && srvLegend.hidden === showSrv) srvLegend.hidden = !showSrv;
    setText($("#srvtitle"), title);
    setText($("#srvmsg"), msg);
    ensureLegend();
    const cols = showSrv ? 10 : 9;
    // [2026-12-17 player views] the chosen column sort first; room players still stay on top (plRoomFirst is stable)
    rows = plSortRows(rows, plView.sort, plView.dir);
    const shown = plRoomFirst(on.size ? rows.filter(x => [...on].some(f => f === "myroom" ? plInMyRoom(x.p, myRoom) : plMatches(x.p, f))) : rows, x => !!seatOf(x.p));
    remoteTable.update(shown.length ? shown.map(x => playerItem(x.p, x.labels, x.serverLabel, x.serverId, showSrv))
      : [emptyItem(cols, rows.length ? "Nobody matches this filter right now." : emptyText)]);
    plFitLabels($("#remote"));
    // [2026-12-08] no exvs2DecorateNames here: it appends a second set of bars and the wired/Wi-Fi icon under each name,
    // and this table already has a Connection column (which stays visible, scrolling sideways, on narrow screens)
  };
  const drawListed = async (id, seq) => {
    const showSrv = !id;
    if (!listed.length) { paintRemote("On the matchmaking server", "Add a server to see its players.", [], false, "—"); return; }
    if (!showSrv) {
      const s = listed.find(x => x.id === id);
      if (!s) { paintRemote("On the matchmaking server", "Pick a server to see its players.", [], false, "—"); return; }
      const r = await api(`/api/op/servers/${s.id}/players`);
      if (seq !== drawSeq || ($("#plserver") && $("#plserver").value !== s.id)) return;
      const title = "On the matchmaking server" + (s.label ? " · " + s.label : "") + (s.version ? " · v" + s.version : "");
      updateMyRoom((r.players || []).map(p => ({ p, serverId: s.id })));
      paintRemote(title, r.message || (r.truncated ? "Showing the first players only." : ""),
        (r.players || []).map(p => ({ p: withBarsFlag(p, r), labels: r.labels, serverLabel: s.label, serverId: s.id })), false,
        r.state === "online" ? "Nobody on this server right now." : "—");
      return;
    }
    const lists = await Promise.all(listed.map(s => api(`/api/op/servers/${s.id}/players`).then(r => ({ s, r })).catch(() => ({ s, r: null }))));
    if (seq !== drawSeq || ($("#plserver") && $("#plserver").value)) return;
    const out = [];
    let labels = {}, msg = "", truncated = false, anyOnline = false;
    for (const { s, r } of lists) {
      if (!r) continue;
      if (r.labels) Object.assign(labels, r.labels);
      if (r.message) msg = r.message;
      if (r.truncated) truncated = true;
      if (r.state === "online") anyOnline = true;
      for (const p of r.players || []) out.push({ p: withBarsFlag(p, r), labels: r.labels || labels, serverLabel: s.label, serverId: s.id });
    }
    updateMyRoom(out);
    paintRemote("On the matchmaking server · all servers", msg || (truncated ? "Showing the first players only." : ""), out, true,
      anyOnline ? "Nobody on these servers right now." : "—");
  };
  const hereItem = (p, labels, seat = seatOf(p)) => {
    const relayed = !!(p.relayed || seat?.relayed);
    return {
      key: "here|" + (p.profileKey || "n:" + (p.name || "")), cls: rowHighlight(seat), title: rowTitle(seat), data: plRowData(p),
      cells: [
        [sigOf(p.name, p.profileKey, nameNote(p)?.text || ""), () => { const td = el("td", { "data-label": "Player" }, el("span", { text: p.name || "Player", "data-pname": p.name || null, "data-pkey": p.name ? p.profileKey || null : null })); appendNameNote(td, p); return td; }],
        [sigOf(p.state, p.activity, relayed), () => el("td", { "data-label": "Status", title: plInMatch(p) ? PL_MATCHED_TIP : null }, el("span", { text: plActivityWord(p) || STATE[p.state] || p.state }), relayPill(p, seat) ? " " : null, relayPill(p, seat))],
        [sigOf(p.bars, p.connection, p.rttMs, p.region, p.via, p.barsMeasured), () => el("td", { "data-label": "Connection" }, badges(p))],
        ...flairParts(p, labels), [p.clientVersion || "", () => ver(p.clientVersion, " plcli")], [p.gameVersion || "", () => ver(p.gameVersion, " plgame")],
        [sigOf(p.clientVersion, p.gameVersion), () => versCell(p)],
      ],
    };
  };
  // [2026-12-08 cross-match] which saved servers aren't linked to the one in use (light read, no probes)
  const loadCrossRel = async () => { try { plCrossRel = (await api("/api/op/crossmatch")).servers || {}; } catch { plCrossRel = {}; } };
  // [2026-12-13 perf] what a refresh asks for. The Client's own cards ("At this Client") and the on/off switch come from /api/players,
  // which also reads the active matchmaker once more: asked only while that tab shows (and about once a minute for the switch), since
  // the server list below it already has the same rows. The saved servers and the cross-match links barely change: kept 30 and 60 s.
  // The class plates are looked up once (again after 30 s while the game files aren't read yet). A page that isn't an operator's skips
  // the operator-only reads. A newer refresh (a filter, the server picker) makes an older one drop its answer instead of painting it.
  let drawSeq = 0, lastDraw = 0, lastHere = 0, lastServers = 0, lastCross = 0, firstDraw = true, listSig = "";
  const hereOpen = () => !$('[data-plpanel="here"]')?.hidden;
  let lastHereR = null;
  const paintHere = r => {
    let rows = (r.here || []).map(p => withBarsFlag(p, r.server));   // [2026-12-10 bars] dash when the server in use doesn't measure bars
    lastHereR = r;
    rows = plSortRows(rows, plView.sort, plView.dir, p => p, () => null);   // [2026-12-17 player views]
    hereTable.update(rows.length ? plRoomFirst(rows, p => !!seatOf(p)).map(p => hereItem(p, r.labels))
      : [emptyItem(8, r.enabled ? "No cards in right now." : "Off.")]);
    plFitLabels($("#here"));
  };
  // [2026-12-13 custom room players] your rooms (signed-in card), kept 15 s; not signed in = no chip
  const loadMyRooms = async force => {
    if (!status.signedInCard) { myRooms = null; meCard = null; return; }
    if (!force && myRoomsAt && Date.now() - myRoomsAt < 15000) return;
    myRoomsAt = Date.now();
    try { myRooms = await api("/api/card/rooms"); } catch { myRooms = null; }
    if (!meCard) { try { const me = await api("/api/card/me"); meCard = { name: me.name || status.cardName || "", profileKey: null }; } catch { meCard = status.cardName ? { name: status.cardName, profileKey: null } : null; } }
  };
  let lastRows = [];
  const updateMyRoom = rows => {
    if (rows) lastRows = rows;
    const next = plMyRoom(lastRows, meCard, myRooms);
    const changed = JSON.stringify(next) !== JSON.stringify(myRoom);
    myRoom = next;
    if (!myRoom && on.has("myroom")) on.delete("myroom");
    if (changed) paintChips();
  };
  const draw = async (force = false) => {
    const seq = ++drawSeq;
    await loadMyRooms(force);
    lastDraw = Date.now();
    await window.exvs2LoadSuitNames?.();
    if (status.operatorAccess && (force || firstDraw || Date.now() - lastServers > 30000)) {
      try { listed = (await api("/api/op/servers")).servers || []; } catch { listed = []; }
      lastServers = Date.now();
      const ls = sigOf(listed.map(s => [s.id, s.label, s.active]));
      if (ls !== listSig) { listSig = ls; fillPlayerPicker(); }
    }
    const viaList = status.operatorAccess && listed.length > 0;
    const wantHere = !viaList || hereOpen() || firstDraw || Date.now() - lastHere > 60000;
    const wantCross = status.operatorAccess && (force || firstDraw || Date.now() - lastCross > 60000);
    const [r] = await Promise.all([wantHere ? api("/api/players") : null, loadRoom(), plLoadPlates(), wantCross ? loadCrossRel().then(() => { lastCross = Date.now(); }) : null]);
    if (seq !== drawSeq) return;
    firstDraw = false;
    if (r) { lastHere = Date.now(); $("#listoff").hidden = r.enabled; paintHere(r); }
    if (viaList) { await drawListed($("#plserver") ? $("#plserver").value : "", seq); return; }
    const s = r.server;
    updateMyRoom((s?.players || []).map(p => ({ p, serverId: s.id })));
    paintRemote("On the matchmaking server" + (s?.label ? " · " + s.label : "") + (s?.version ? " · v" + s.version : ""),
      s ? (s.message || (s.truncated ? "Showing the first players only." : "")) : "",
      (s?.players || []).map(p => ({ p: withBarsFlag(p, s), labels: r.labels, serverLabel: s.label, serverId: s.id })), false,
      s?.state === "online" ? "Nobody on the list right now." : "—");
  };
  kick = () => draw(true).catch(err => banner(err.message, "bad"));
  const serverPicked = plDebounce(kick, 150);
  if (status.operatorAccess) {
    const st = await api("/api/op/parity"); $("#plon").checked = st.playerList;
    $("#plsave").addEventListener("click", e => busy(e.target, async () => { await api("/api/op/parity", { playerList: $("#plon").checked }); banner("Saved."); await draw(true); }));
    $("#plserver")?.addEventListener("change", serverPicked);
  }
  await draw(true);
  // [2026-12-13 perf] refreshed every 10 s while this tab shows and the Players tab is the one open; a tab in the background or another
  // page tab (Server, Match preferences, Master list) asks for nothing, and coming back refreshes at once.
  pollVisible(() => { if (tabOn && Date.now() - lastDraw > 2500) return draw(); }, 10000, 1e12);
};

// [2026-12-13] Cabs tabs across the top: Cabs (default), Cards, Seat map, Arrange windows, Advanced.
// A URL hash wins (#cards, #seatmap, #ips, old #folders…), then /cabs?cab=<folder> (the Client's per-cab Settings button,
// which opens on the Cabs tab), then the tab picked earlier in this session, then Cabs.
function mountCabTabs() {
  const bar = document.getElementById("cabtabs");
  if (!bar || bar.dataset.ready) return;
  bar.dataset.ready = "1";
  const ids = ["cabs", "cards", "seatmap", "arrange", "advanced"];
  const alias = { cabs: "cabs", cab: "cabs",
    seatmap: "seatmap", seat: "seatmap", seats: "seatmap",
    folders: "cabs", folder: "cabs", gamefolders: "cabs", games: "cabs",
    cards: "cards", card: "cards", cabcards: "cards",
    ips: "advanced", ip: "advanced", multicab: "advanced", "multi-cab": "advanced", "mc-ips": "advanced", advanced: "advanced",
    linked: "advanced", linux: "advanced", proton: "advanced", runners: "advanced", gamescope: "advanced", gamemode: "advanced",
    arrange: "arrange", tile: "arrange", tiles: "arrange", windows: "arrange" };
  const KEY = "exvs2.cabs.tab";
  const tabs = () => [...bar.querySelectorAll('[role="tab"]')];
  // Seat map and Arrange windows are multi-cab only (hidden with one cab or none).
  const shown = b => !b.hidden && !(b.classList.contains("multi-only") && ["one", "none"].includes(document.body.dataset.cabs));
  const usable = id => { const b = tabs().find(t => t.dataset.tab === id); return !!b && shown(b); };
  const hashName = () => { try { return decodeURIComponent((location.hash || "").replace(/^#/, "")).toLowerCase(); } catch { return ""; } };
  const fromHash = () => alias[hashName()] || "";
  const fromStore = () => { try { return sessionStorage.getItem(KEY) || ""; } catch { return ""; } };
  const wantCab = () => { try { return !!new URLSearchParams(location.search).get("cab"); } catch { return false; } };
  let cur = "cabs";
  const apply = (id, writeHash) => {
    if (!ids.includes(id) || !usable(id)) id = "cabs";
    cur = id;
    tabs().forEach(b => {
      const on = b.dataset.tab === id;
      b.classList.toggle("on", on);
      b.setAttribute("aria-selected", String(on));
      b.tabIndex = on ? 0 : -1;
    });
    document.querySelectorAll("[data-cabtab]").forEach(p => { p.hidden = p.dataset.cabtab !== id; });
    if (writeHash) {
      const want = id === "cabs" ? "" : "#" + id;
      if (location.hash !== want && (location.hash || want)) history.replaceState(null, "", location.pathname + location.search + want);
    }
  };
  const remember = id => { try { sessionStorage.setItem(KEY, id); } catch { } };
  const pick = id => { apply(id, true); remember(cur); };
  tabs().forEach(b => b.addEventListener("click", () => pick(b.dataset.tab)));
  // Arrow keys move between the visible tabs (Left/Right, Up/Down, Home/End) and open the one they land on.
  bar.addEventListener("keydown", e => {
    const list = tabs().filter(shown);
    const i = list.indexOf(document.activeElement);
    if (i < 0 || !list.length) return;
    let j;
    if (e.key === "ArrowRight" || e.key === "ArrowDown") j = (i + 1) % list.length;
    else if (e.key === "ArrowLeft" || e.key === "ArrowUp") j = (i - 1 + list.length) % list.length;
    else if (e.key === "Home") j = 0;
    else if (e.key === "End") j = list.length - 1;
    else return;
    e.preventDefault();
    list[j].focus();
    pick(list[j].dataset.tab);
  });
  const initial = () => fromHash() || (wantCab() ? "cabs" : "") || fromStore() || "cabs";
  window.addEventListener("hashchange", () => { const h = fromHash(); apply(h || "cabs", false); if (h) remember(cur); });
  // When the cab count is known (or changes), a tab that is no longer shown falls back to Cabs.
  if (window.MutationObserver) new MutationObserver(() => { if (!usable(cur)) apply("cabs", false); }).observe(document.body, { attributes: true, attributeFilter: ["data-cabs"] });
  apply(initial(), false);
  if (fromHash() || wantCab()) remember(cur);   // a deep link counts as the tab picked this session
  window.exvs2ShowCabTab = id => {
    pick(alias[id] ?? id);
    const p = document.querySelector('[data-cabtab="' + cur + '"]:not([hidden])');
    if (p && cur !== "cabs") p.scrollIntoView({ behavior: "smooth", block: "start" });
  };
}

// [2026-11-28] Linux launch (Cabs › Linux launch tab and each cab's Linux runner dialog): runners found on this PC,
// environment variables (global, then per cab), GameMode and Gamescope. Shared pieces below.
const lxEnvEditor = host => {
  let rows = [];
  const body = el("tbody");
  const draw = () => {
    body.replaceChildren(...rows.map((r, i) => el("tr", {},
      el("td", { class: "k" }, el("input", { value: r.k, placeholder: "NAME", "aria-label": "Variable name", spellcheck: "false", autocomplete: "off", oninput: e => { r.k = e.target.value; host.dispatchEvent(new Event("input")); } })),
      el("td", { class: "v" }, el("input", { value: r.v, placeholder: "value", "aria-label": "Value", spellcheck: "false", autocomplete: "off", oninput: e => { r.v = e.target.value; host.dispatchEvent(new Event("input")); } })),
      el("td", { class: "x" }, el("button", { type: "button", class: "ghost small", text: "Remove", onclick: () => { rows.splice(i, 1); draw(); host.dispatchEvent(new Event("input")); } })))));
    empty.hidden = rows.length > 0;
  };
  const empty = el("p", { class: "empty", text: "No variables yet." });
  host.replaceChildren(el("table", {}, body), empty,
    el("div", { class: "row" }, el("button", { type: "button", class: "ghost small", text: "Add variable", onclick: () => { rows.push({ k: "", v: "" }); draw(); body.querySelector("tr:last-child input")?.focus(); } })));
  return {
    set(obj) { rows = Object.entries(obj || {}).map(([k, v]) => ({ k, v })); draw(); },
    get() {
      const out = {};
      for (const r of rows) {
        const k = r.k.trim(); if (!k && !r.v.trim()) continue;
        if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(k)) throw new Error("Environment names are letters, digits and _ (not starting with a digit).");
        if (k in out) throw new Error(`${k} is in the list twice.`);
        out[k] = r.v;
      }
      return out;
    }
  };
};
const lxGamescopeForm = host => {
  const num = (label, key, max, ph) => { const i = el("input", { type: "number", min: "0", max: String(max), placeholder: ph || "Auto", "data-k": key }); return [el("label", {}, label, i), i]; };
  const [lOw, ow] = num("Output width", "outputWidth", 16384), [lOh, oh] = num("Output height", "outputHeight", 16384);
  const [lGw, gw] = num("Game width", "gameWidth", 16384), [lGh, gh] = num("Game height", "gameHeight", 16384);
  const [lR, rr] = num("Refresh rate (Hz)", "refresh", 1000), [lS, sh] = num("Sharpness (0 sharpest – 20)", "sharpness", 20, "Default");
  const win = el("select", {}, el("option", { value: "windowed", text: "Windowed" }), el("option", { value: "borderless", text: "Borderless window" }), el("option", { value: "fullscreen", text: "Fullscreen" }));
  const filt = el("select", {}, el("option", { value: "", text: "Gamescope default" }), el("option", { value: "fsr", text: "FSR (AMD FidelityFX Super Resolution)" }), el("option", { value: "nis", text: "NIS (NVIDIA Image Scaling)" }),
    el("option", { value: "linear", text: "Linear" }), el("option", { value: "nearest", text: "Nearest" }), el("option", { value: "pixel", text: "Pixel" }));
  const extra = el("input", { placeholder: "e.g. --adaptive-sync --force-grab-cursor", spellcheck: "false", autocomplete: "off" });
  host.classList.add("lx-gs");
  host.replaceChildren(el("div", { class: "grid2" }, lOw, lOh, lGw, lGh, lR, el("label", {}, "Window", win), el("label", {}, "Upscale filter", filt), lS),
    el("label", {}, "Extra gamescope options", extra),
    el("p", { class: "hint", text: "Output is the window or screen size; Game is the size the game renders at (FSR or NIS upscales it to the output). Empty means automatic." }));
  const n = i => i.value === "" ? null : Math.max(0, Math.round(+i.value) || 0);
  return {
    set(o) { o = o || {}; ow.value = o.outputWidth || ""; oh.value = o.outputHeight || ""; gw.value = o.gameWidth || ""; gh.value = o.gameHeight || ""; rr.value = o.refresh || ""; sh.value = o.sharpness ?? ""; win.value = o.window || "windowed"; filt.value = o.filter || ""; extra.value = o.extraArgs || ""; },
    get(enabled) { return { enabled: !!enabled, outputWidth: n(ow), outputHeight: n(oh), gameWidth: n(gw), gameHeight: n(gh), refresh: n(rr), window: win.value, filter: filt.value || null, sharpness: n(sh), extraArgs: extra.value.trim() || null }; }
  };
};
let lxScan = null;
const lxRunners = async refresh => (lxScan = await api("/api/op/linux/runners" + (refresh ? "?refresh=true" : "")));
const lxToolState = (pill, tool) => { pill.textContent = tool && tool.available ? "Installed" : "Not installed"; pill.className = "pill " + (tool && tool.available ? "ok" : "warn"); };
const lxRunnerLabel = r => r.name + (r.version && !r.name.includes(r.version) ? " · " + r.version : "") + " — " + r.source;

// [2026-12-13 cab folder] a long game folder path is shortened in the middle ("E:\Games\Mobile_Suit…\EXVS2IB_V29"); the full path is the tooltip
// cabFolderShort:begin
const cabFolderShort = (path, max = 40) => {
  const p = String(path || "");
  if (p.length <= max) return p;
  const keep = max - 1, head = Math.ceil(keep * 0.4);
  return p.slice(0, head) + "…" + p.slice(p.length - (keep - head));
};
// cabFolderShort:end

pages.cabs = async () => {
  mountCabTabs();
  if (!status.operatorAccess) return banner("Operator only.", "warn");
  let data, cur = null, ed = null;
  const draw = async () => {
    data = await api("/api/op/cabs");
    const lmOk = data.lm.ready, lmDot = lmOk ? "ok" : data.lm.mode === "off" ? "off" : "warn";
    // [2026-12-13 facelift] one status line: Card server · LM · X of Y running
    const nRun = data.cabs.filter(c => c.running).length;
    const dot = cls => el("i", { class: "dot " + cls, "aria-hidden": "true" });
    $("#order")?.replaceChildren(
      el("span", { class: "st" }, dot(data.cardServer ? "ok" : "bad"), data.cardServer ? "Card server" : "Card server is not running"),
      el("span", { class: "st" }, dot(lmDot), lmOk ? "LM ready" : data.lm.mode === "off" ? "Built-in LM off" : "LM starts with the cabs"),
      el("span", { class: "st" }, dot(nRun ? "ok" : "off"), data.cabs.length ? nRun + " of " + data.cabs.length + " running" : "No cabs yet"));
    document.body.dataset.cabs = data.cabs.length > 1 ? "multi" : data.cabs.length === 1 ? "one" : "none";
    const split = $("#matchsplit");
    if (split) { split.hidden = !data.matchSplitWarning; split.textContent = data.matchSplitWarning || ""; }
    drawRows();
    if (lastMap && $("#seatmap")) paint();
  };
  window.exvs2RefreshFolders = draw;
  // ---- rows: built once per cab (keyed by its stable id) and then only updated in place.
  // [2026-11-19] The seat options kept appearing and disappearing: each poll rebuilt the seat <select> whenever the taken
  // seats changed (the LM's live seat list comes and goes as cabs connect). Now the select and its 16 options are made
  // once; a poll only updates option labels / disabled flags in place, never the selection while it's focused, and the
  // State badge and the Play/Stop toggle are updated in place too.
  const rows = new Map();   // id -> { tr, cells..., seat: { sel, change, undo } | null }
  const seats = {};         // name -> last seat-check result
  // [2026-11-20] A cab being stopped shows its own progress (several cabs stop at the same time).
  const stopOf = c => (data && data.stops && data.stops[c.id]) || null;
  const stateOf = c => {
    const s = stopOf(c);
    if (s && s.phase === "closing") return ["warn", "Closing…"];
    if (s && s.phase === "force-closing") return ["warn", "Ending (didn't close)…"];
    if (s && s.phase === "failed" && c.running) return ["bad", "Didn't close"];
    return c.exists === false ? ["bad", "Folder missing"] : !c.exeFound ? ["bad", "Game exe not found"] : c.running ? ["ok", "Running"] : c.starting ? ["", "Starting…"] : ["", "Stopped"];
  };
  const setState = (r, c) => {
    const [cls, text] = stateOf(c);
    if (setText(r.pill, text)) r.pill.className = "pill" + (cls ? " " + cls : "");
    if (r.toggle.dataset.busy) return;
    const on = !!c.running;
    setText(r.toggle, on ? "Stop" : "Play");
    r.toggle.className = on ? "danger cabtoggle" : "cabtoggle";
    r.toggle.disabled = !c.exeFound || (!on && !!c.starting);
    r.toggle.title = on ? `Close only ${c.name} (its own process)` : (c.startWithoutLm ? `Start only ${c.name} (card server first; no LM)` : `Start only ${c.name} (card server and LM first)`);
    r.pick.disabled = !c.exeFound;
    if (document.activeElement !== r.pick && !r.pick.dataset.saving) r.pick.checked = c.launchWithPlay !== false;
    if (r.nolm) {
      r.nolm.disabled = !c.exeFound;
      if (document.activeElement !== r.nolm && !r.nolm.dataset.saving) r.nolm.checked = !!c.startWithoutLm;
    }
  };
  let padCancel = null;
  const syncPad = (r, c) => {
    if (!r.pad) return;
    const known = c.useGamePad === 0 || c.useGamePad === 1;
    r.pad.disabled = !known || !!c.running;
    r.pad.title = known
      ? "Test menu Gamepad (useGamePad). When off, pads do nothing in game."
      : "No Gamepad (useGamePad) setting in this cab's test menu.";
    if (document.activeElement !== r.pad && !r.pad.dataset.saving) r.pad.checked = known && c.useGamePad === 1;
    setText(r.padLabel, !known ? " —" : c.useGamePad === 1 ? " On" : " Off");
  };
  const previewPad = r => busy(r.pad, async () => {
    const on = r.pad.checked;
    r.pad.dataset.saving = "1";
    try {
      const p = await api("/api/op/games/preview", { name: r.id, edit: { useGamePad: on, battleModeOnline: false } });
      if (p.running) { r.pad.checked = !on; banner(`${r.name} is running. Close it, then change Gamepad play.`, "warn"); return; }
      if (!p.id) { r.pad.checked = !on; banner(p.notes.join(" ") || "Nothing to change.", "warn"); return; }
      padCancel = () => { r.pad.checked = !on; delete r.pad.dataset.saving; };
      ed.showPreview(p);
    } finally { if (!padCancel) delete r.pad.dataset.saving; }
  });

  // [2026-12-07] SHA-256 of a file that failed the check, next to every approved hash, under this cab's row (shared with Home).
  const fillIntegrityHashes = window.fillIntegrityHashes;
  // [2026-12-13 facelift] each cab is a card: name, seat, state; Card and Matchmaking chips; Play, Settings and a ⋯ menu
  // (Change card, Change seat, Gamepad play, Start without LM, Remove). "Include in Play all" ticks live in the bar above the cards.
  let openMenu = null;
  const closeMenu = () => { if (openMenu) { openMenu.menu.hidden = true; openMenu.btn.setAttribute("aria-expanded", "false"); openMenu = null; } };
  document.addEventListener("click", e => { if (openMenu && !openMenu.wrap.contains(e.target)) closeMenu(); });
  document.addEventListener("keydown", e => { if (e.key === "Escape") closeMenu(); });
  let vault = null;
  const cardLabelOf = c => {
    const k = vault?.cards?.find(x => x.inCab === c.name);
    if (k) return k.label || k.masked || "Card";
    const vc = vault?.cabs?.find(x => x.id === (c.id || c.name) || x.name === c.name);
    return vc?.masked ? "Card " + vc.masked : "No card yet";
  };
  const makeRow = c => {
    const r = { name: c.name };
    r.pick = el("input", { type: "checkbox", value: c.id || c.name, "aria-label": "Start " + c.name + " with Play all", onchange: () => {
      r.pick.dataset.saving = "1";
      busy(null, async () => { try { await api("/api/op/cabs/launch-with-play", { name: r.id, on: r.pick.checked });
        banner(r.pick.checked ? r.name + " starts with Play all." : r.name + " no longer starts with Play all (its own Play still works)."); } finally { delete r.pick.dataset.saving; } }); } });
    r.inclName = el("span");
    r.incl = el("label", { class: "check cabincl-item" }, r.pick, r.inclName);
    r.nolm = el("input", { type: "checkbox", "aria-label": "Start " + c.name + " without an LM", onchange: () => {
      r.nolm.dataset.saving = "1";
      busy(null, async () => { try { await api("/api/op/cabs/start-without-lm", { name: r.id, on: r.nolm.checked });
        banner(r.nolm.checked ? r.name + " starts without an LM." : r.name + " no longer starts without an LM."); } finally { delete r.nolm.dataset.saving; } }); } });
    r.pill = el("span", { class: "pill" });
    r.toggle = el("button", { type: "button", class: "cabtoggle", "aria-label": "Play or stop " + c.name, onclick: () => toggleCab(r) });
    r.settings = el("button", { type: "button", class: "ghost", "aria-expanded": "false", text: "Settings", onclick: ev => { ev.stopPropagation(); openSettings(r.id); } });
    r.remove = el("button", { type: "button", class: "ghost danger-text", role: "menuitem", text: "Remove folder", title: "Remove this folder from the Client. Game files are not touched.", onclick: ev => { ev.stopPropagation(); closeMenu(); if (r.c && r.c.running) { banner("Stop " + r.name + " first, then remove it.", "warn"); return; } busy(ev.target, async () => { if (await removeGameFolder(r.id, r.name)) await draw(); }); } });
    r.seatBox = el("div", { class: "seatbox" });
    r.title = el("b", { class: "cabname" }); r.tag = el("span", { class: "pill cab-seat", hidden: true }); r.path = el("div", { class: "muted cabpath" });
    r.cardLine = el("div", { class: "cabline", role: "status", hidden: true });
    r.readerActs = el("div", { class: "row cab-reader-acts", hidden: true });
    r.portText = el("span", {});
    r.portFix = el("button", { type: "button", class: "ghost", text: "Fix", title: "Point this cab at the port the Client listens on", onclick: ev => { ev.stopPropagation(); busy(ev.target, async () => { const x = await api("/api/op/cabs/fix-port", { name: r.id }); banner(x.message || "Fixed."); await draw(); }); } });
    r.portLine = el("div", { class: "cabline", role: "status", hidden: true }, r.portText, " ", r.portFix);
    r.hashBox = el("div", { class: "cab-hashes", hidden: true });
    r.runner = el("span", { class: "c-run" });
    r.pad = el("input", { type: "checkbox", "aria-label": "Gamepad play for " + c.name, onchange: () => previewPad(r) });
    r.padLabel = el("span");
    r.cardChip = el("button", { type: "button", class: "chip", title: "Change card", onclick: () => window.exvs2ShowCabTab?.("cards") });
    r.server = el("span", { class: "chip cabsrv" });
    // [2026-12-13] the cab's game folder: same pill look; the full path is the tooltip; clicking opens it in the file manager
    r.folderChip = el("button", { type: "button", class: "chip cabfolder", translate: "no", onclick: ev => { ev.stopPropagation(); openCabFolder(r, ev.currentTarget); } });
    r.menuBtn = el("button", { type: "button", class: "ghost cab-more", "aria-haspopup": "true", "aria-expanded": "false", "aria-label": "More for " + c.name, text: "⋯" });
    const item = (text, fn) => el("button", { type: "button", class: "ghost", role: "menuitem", text, onclick: ev => { ev.stopPropagation(); closeMenu(); fn(); } });
    r.openFolder = el("button", { type: "button", class: "ghost cab-openfolder", role: "menuitem", text: "Open folder", title: "Show this cab's game folder in your file manager.", onclick: ev => { ev.stopPropagation(); closeMenu(); openCabFolder(r, ev.currentTarget); } });
    r.menu = el("div", { class: "cab-menu", role: "menu", hidden: true },
      r.openFolder,
      item("Change card…", () => window.exvs2ShowCabTab?.("cards")),
      el("div", { class: "cab-menu-seat" }, el("span", { class: "muted", text: "Change seat" }), r.seatBox),
      el("label", { class: "check" }, r.pad, el("span", { text: "Gamepad play" }), r.padLabel),
      el("label", { class: "check" }, r.nolm, el("span", { text: "Start without LM" })),
      r.remove);
    r.menu.addEventListener("click", ev => ev.stopPropagation());
    r.menuWrap = el("div", { class: "cab-menuwrap" }, r.menuBtn, r.menu);
    r.menuBtn.addEventListener("click", ev => { ev.stopPropagation(); const was = openMenu && openMenu.menu === r.menu; closeMenu(); if (!was) { r.menu.hidden = false; r.menuBtn.setAttribute("aria-expanded", "true"); openMenu = { menu: r.menu, btn: r.menuBtn, wrap: r.menuWrap }; } });
    r.tr = el("article", { class: "card cabcard", "data-cab": c.id || c.name },
      el("div", { class: "cabcard-head" }, el("div", { class: "cabcard-name" }, r.title, " ", r.tag), r.pill),
      el("div", { class: "cabcard-chips" }, el("span", { class: "chip-l", text: "Card" }), r.cardChip, el("span", { class: "chip-l", text: "Matchmaking" }), r.server, el("span", { class: "chip-l", text: "Folder" }), r.folderChip, r.runner),
      r.cardLine, r.hashBox, r.readerActs, r.portLine,
      el("div", { class: "cabcard-acts" }, r.toggle, r.settings, r.menuWrap));
    return r;
  };
  // [2026-12-09] "Seat N · folder" next to the cab's name. The seat is the cab's own number; until it is known only the folder shows.
  const setCabTag = (r, c) => { const t = cabTag({ ...c, seat: c.seat ?? seats[c.name]?.currentSeat }); setText(r.tag, t); r.tag.hidden = !t; };
  const drawRows = () => {
    const tbody = $("#cabrows");
    if (!(data?.cabs || []).length) { rows.clear(); tbody.replaceChildren(el("div", { class: "card cab-empty" }, el("b", { text: "No cabs yet" }), el("p", { class: "muted", text: "Press + Add cab below and pick your game folder." }))); $("#cabincl-list")?.replaceChildren(); return; }
    const key = c => c.id || c.name;
    const want = data.cabs.map(key);
    for (const k of [...rows.keys()]) if (!want.includes(k)) rows.delete(k);
    const order = data.cabs.map(c => {
      let r = rows.get(key(c));
      if (!r) { r = makeRow(c); rows.set(key(c), r); }
      r.id = key(c); r.name = c.name; r.c = c;
      if (r.title.textContent !== c.name) { r.title.textContent = c.name; r.title.title = c.name; }
      setCabTag(r, c);
      if (r.title.title !== c.path) r.title.title = c.path || c.name;   // [2026-12-13] full path on hover
      setText(r.inclName, c.name); setText(r.cardChip, cardLabelOf(c));
      const cardLine = (data.cardLines && data.cardLines[key(c)]) || "";   // [2026-12-05] plain card line from the Client
      setText(r.cardLine, cardLine); r.cardLine.hidden = !cardLine;
      r.cardLine.classList.toggle("integrity-bad", !!(cardLine && (data.cardLinesBad || []).includes(key(c))));   // [2026-12-06] red: online play is off for this cab
      fillIntegrityHashes(r.hashBox, (data.integrityHashes && data.integrityHashes[key(c)]) || []);   // [2026-12-07] found vs approved SHA-256, failing files only
      fillCardReaderActions(r.readerActs, key(c), (data.cardReaders && data.cardReaders[key(c)]) || null, draw);
      const stalePort = (data.stalePorts || []).includes(key(c)) ? (data.portLine || "") : "";   // [2026-12-05] stale Server= port, with Fix
      setText(r.portText, stalePort); r.portLine.hidden = !stalePort;
      const runnerSig = data.windows ? "windows" : [c.runner, c.runnerLabel, c.runnerPath].join("\0");
      if (r.runnerSig !== runnerSig) {
        r.runnerSig = runnerSig;
        if (data.windows) r.runner.replaceChildren();
        else {
          const kind = c.runner === "proton" ? "Proton" : c.runner === "umu" ? "umu-run" : "Wine";
          const label = c.runnerLabel || kind;
          const tip = c.runnerPath ? label + "\n" + c.runnerPath : label + " — open Linux runner settings";
          r.runner.replaceChildren(el("button", { type: "button", class: "ghost runpick", onclick: () => openProfile(r.c), text: label, title: tip, translate: "no", "aria-label": "Linux runner for " + c.name + ": " + label }));
        }
      }
      setState(r, c);
      const mv = (data.match && data.match[key(c)]) || {};
      const def = data.matchDefault || {};
      const fallback = def.set === false ? "No default server chosen" : (def.label ? `Client default (${def.label})` : "Client default");
      const label = mv.liveLabel || mv.label || fallback;
      const srvText = label + (mv.pending ? " (next start: " + mv.label + ")" : "");
      if (setText(r.server, srvText)) r.server.title = mv.note ? srvText + "\n" + mv.note : srvText;
      const folderPath = c.path || "";
      if (setText(r.folderChip, cabFolderShort(folderPath))) { r.folderChip.title = folderPath; r.folderChip.setAttribute("aria-label", "Open folder: " + folderPath); }
      r.folderChip.disabled = !folderPath;
      syncPad(r, c);
      const open = !!(ed && ed.openId === key(c));
      setText(r.settings, open ? "Close" : "Settings");
      r.settings.setAttribute("aria-expanded", String(open));
      r.remove.hidden = false;
      r.remove.disabled = !!c.running;
      r.remove.title = c.running ? ("Stop " + c.name + " first, then remove it.") : "Remove this folder from the Client. Game files are not touched.";
      refreshSeat(c, r);
      return r.tr;
    });
    // Re-attach only if the order or membership changed, so focused controls aren't detached.
    const now = [...tbody.children];
    if (now.length !== order.length || now.some((n, i) => n !== order[i])) tbody.replaceChildren(...order);
    const incl = $("#cabincl-list"), want2 = [...rows.values()].map(r => r.incl);
    if (incl && (incl.children.length !== want2.length || [...incl.children].some((n, i) => n !== want2[i]))) incl.replaceChildren(...want2);
    bindRemoveMissing($("#rmmissing"), data.cabs, draw);
  };
  // [2026-12-13] Open this cab's registered game folder in the OS file manager (the Client opens it; only this PC). A missing folder
  // or a remote browser gets one plain line from the Client.
  const openCabFolder = (r, btn) => busy(btn, async () => { await api("/api/op/cabs/open-folder", { name: r.id }); });
  // [2026-11-20] Only this row's button is disabled while it stops; other cabs can be stopped at the same time.
  const toggleCab = r => busy(r.toggle, async () => {
    const stop = r.toggle.classList.contains("danger");   // [i18n] the label may be translated
    if (stop && !confirm(`Stop ${r.name}? Only this cab's own program is closed. A game in progress on it is lost.`)) return;
    // Re-check live running state so a stale Stop never starts this cab (and a stale Play never stops it).
    await draw();
    const now = r.toggle.classList.contains("danger");
    if (now !== stop) return;
    r.toggle.dataset.busy = "1"; setText(r.toggle, stop ? "Stopping…" : "Starting…");
    const tick = stop ? setInterval(() => draw().catch(() => { }), 700) : 0;
    try {
      if (stop) { const x = await api("/api/op/cabs/stop", { name: r.id }); banner(x.message); $("#cabout")?.replaceChildren(...x.steps.map(t => el("li", { text: `${r.name}: ${t}` }))); }
      else { if (typeof playGate === "function" && !await playGate()) return; const x = await api("/api/op/cabs/play-one", { name: r.id }); playBanner([x.result], `${x.result.name}: ${x.result.message}`, x.result.started ? "" : "warn"); }
    } finally { clearInterval(tick); delete r.toggle.dataset.busy; await draw(); }
  });
  // [2026-11-28] translated text with {0}-style placeholders (the English text is in the table too)
  const L = (key, fb, ...a) => { try { if (window.t) return window.t(key, ...a); } catch { } return fb.replace(/\{(\d+)\}/g, (m, i) => a[+i] ?? m); };
  // ---- Change seat cab: one select with 16 options, made once per row ----
  // [2026-11-28] a seat that another one of this PC's cabs is set to can be picked too: that swaps the two cabs' seats.
  const cabNameOf = id => (data?.cabs || []).find(c => cabKey(c) === id)?.name || id;
  const seatLabel = (n, k) => `Seat ${n}` + (n === k.currentSeat ? " (now)" : k.seatOwners?.[n] ? ` (swap with ${cabNameOf(k.seatOwners[n])})` : k.takenSeats.includes(n) ? " (taken)" : "");
  const makeSeat = (r) => {
    const sel = el("select", { "aria-label": "New seat for " + r.name }, ...Array.from({ length: 16 }, (_, i) => el("option", { value: i + 1, text: `Seat ${i + 1}` })));
    const change = el("button", { class: "ghost", onclick: () => openSeat(r.c, +sel.value), text: "Change seat…", title: "Change seat…" });
    const undo = el("button", { class: "ghost", onclick: () => openSeat(r.c, null), text: "Undo" });
    r.seat = { sel, change, undo, current: undefined };
    r.seatBox.replaceChildren(sel, change, undo);
  };
  const applySeat = (r, k) => {
    if (!r.seat) makeSeat(r);
    const { sel, change } = r.seat;
    [...sel.options].forEach((o, i) => {
      const n = i + 1, t = seatLabel(n, k), dis = k.takenSeats.includes(n) && n !== k.currentSeat && !k.seatOwners?.[n];
      setText(o, t);
      if (o.disabled !== dis) o.disabled = dis;
    });
    // Move the selection only when the cab's own seat changed and nobody is using the picker.
    if (r.seat.current !== k.currentSeat && document.activeElement !== sel) { if (k.currentSeat) sel.value = String(k.currentSeat); r.seat.current = k.currentSeat; }
    change.disabled = k.currentSeat == null;
  };
  const refreshSeat = (c, r) => {
    if (!r.seat && seats[c.name]) applySeat(r, seats[c.name]);   // last known seat right away, no empty cell
    api("/api/op/cabs/seat-check?name=" + encodeURIComponent(c.id || c.name)).then(k => {
      if (!k || !Array.isArray(k.takenSeats)) return;              // keep the last known seat on a partial answer
      seats[c.name] = k;
      applySeat(r, k);
      setCabTag(r, c);
    }).catch(err => { if (!r.seat) r.seatBox.replaceChildren(el("span", { class: "muted", text: err.message })); });   // a failed poll keeps the last known seat
  };
  let seatReq = null;
  const cabKey = c => c.id || c.name;
  // [2026-11-28] k = the restart check, ks = the save-only check, sw = { restart, save } for a swap. Two buttons:
  // "Change and restart" (close, write, start) and "Change and save" (write only: never closes or starts the game).
  const fillSeatDialog = (c, k, seat, ks, sw) => {
    const swap = !!(seat && k.swapWith && sw);
    seatReq = { name: c.name, seat, with: swap ? k.swapWith : null };
    const R = swap ? sw.restart : k, S = swap ? sw.save : (ks || k);
    const pcb = n => `PCB_${String(n - 1).padStart(2, "0")}`;
    if (swap) {
      const other = k.swapWithName || cabNameOf(k.swapWith);
      $("#seattitle").textContent = L("extra.seat_swap_title", "Swap seats: {0} and {1}", c.name, other);
      $("#seatwhat").textContent = L("extra.seat_swap_what", "{0}: seat {1} → {2} ({3}). {4}: seat {2} → {1} ({5}).", c.name, k.currentSeat ?? "?", seat, pcb(seat), other, pcb(k.currentSeat ?? 1));
    } else {
      $("#seattitle").textContent = seat ? `${c.name}: seat ${k.currentSeat ?? "?"} → ${seat}` : `${c.name}: undo the last seat change`;
      $("#seatwhat").textContent = seat ? `Close ${c.name}, set TERMINAL No. to ${seat} (PCB_${String(seat - 1).padStart(2, "0")}), then start it again.` : `Close ${c.name}, put back its files from before the last Game folders save (the seat change), then start it again.`;
    }
    $("#seatwarn").replaceChildren(...R.warnings.map(w => el("li", { text: w }))); $("#seatwarn").hidden = !R.warnings.length;
    const refused = S.refused || R.refused || "";
    $("#seatrefused").hidden = !refused; $("#seatrefused").textContent = refused;
    $("#seatgo").disabled = !!R.refused;
    $("#seatgo").textContent = R.warnings.length ? L("extra.seat_go_anyway", "Close it and change anyway") : seat ? L("extra.seat_btn_restart", "Change and restart") : "Undo and restart";
    const save = $("#seatsave"); save.hidden = !seat; save.disabled = !!S.refused;
    $("#seatsavehint").hidden = !seat; $("#seatswaphint").hidden = !swap;
  };
  const openSeat = async (c, seat, opt = {}) => {
    const q = "/api/op/cabs/seat-check?name=" + encodeURIComponent(c.name) + (seat ? "&seat=" + seat : "");
    const [k, ks] = await Promise.all([api(q), seat ? api(q + "&save=true") : Promise.resolve(null)]);
    let sw = null;
    if (seat && k.swapWith) {
      const sq = "/api/op/cabs/seat-swap-check?a=" + encodeURIComponent(c.name) + "&b=" + encodeURIComponent(k.swapWith);
      const [r1, r2] = await Promise.all([api(sq), api(sq + "&save=true")]);
      sw = { restart: r1, save: r2 };
    }
    fillSeatDialog(c, k, seat, ks, sw);
    if ($("#seatcabwrap")) $("#seatcabwrap").hidden = !opt.showCabPick;
    if (!$("#seatdlg").open) $("#seatdlg").showModal();
  };
  const defaultCabForSeat = seat => {
    const cabs = data?.cabs || [];
    const onSeat = id => (lastMap?.cabs || []).some(x => (x.id || x.name) === id && x.seat === seat)
      || (lastMap?.seats || []).some(s => s.seat === seat && (s.cabId === id || s.cab === id));
    const notOn = c => !onSeat(cabKey(c));
    return cabs.find(c => !c.running && notOn(c)) || cabs.find(notOn) || cabs[0];
  };
  const openSeatPick = async seat => {
    const cabs = data?.cabs || [];
    const wrap = $("#seatcabwrap"), sel = $("#seatcab");
    wrap.hidden = false;
    sel.replaceChildren(...cabs.map(c => el("option", { value: cabKey(c), text: cabOptionText({ ...c, seat: c.seat ?? seats[c.name]?.currentSeat }) + (c.running ? " (running)" : "") })));
    const preferred = defaultCabForSeat(seat);
    sel.value = cabKey(preferred);
    sel.onchange = () => { const c = cabs.find(x => cabKey(x) === sel.value); if (c) openSeat(c, seat, { showCabPick: true }); };
    await openSeat(preferred, seat, { showCabPick: true });
  };
  // ---- seat map: click a free seat (one cab = one click; several = cab dropdown), or click a cab first, then a free seat
  let picked = null, lastMap = null, mapSeq = 0;
  const pickHint = () => { const h = $("#seatpick"); h.hidden = !picked; h.textContent = picked ? L("extra.seat_pick_hint_swap", "Moving {0}: click a free seat to move there, or another cab's seat to swap with it. Click it again to cancel.", picked.name) : ""; };
  const mapOpts = () => {
    const takenCount = lastMap.seats.filter(x => x.taken).length;
    const lmFull = !!lastMap.maxCabs && takenCount >= lastMap.maxCabs;
    return {
      cls: s => (picked && s.cabId === picked.id ? "picked" : "") + (picked && (!s.taken || s.cabId) && s.cabId !== picked.id ? " target" : ""),
      disabled: s => {
        if (picked) return s.taken && !s.cabId;
        if (s.cabId) return false;
        if (!s.taken && s.seat != null && (data?.cabs || []).length && seatKind(s, lmFull) !== "full") return false;
        return true;
      },
      click: s => {
        if (!picked) {
          if (s.cabId) { picked = { id: s.cabId, name: s.cab }; pickHint(); paint(); return; }
          if (!s.taken && s.seat != null && (data?.cabs || []).length) {
            if ((data?.cabs || []).length === 1) { openSeat(data.cabs[0], s.seat); return; }
            openSeatPick(s.seat); return;
          }
          return;
        }
        if (s.cabId === picked.id) { picked = null; pickHint(); paint(); return; }
        if ((s.taken && !s.cabId) || s.seat == null) return banner(`Seat ${s.seat ?? "?"} is taken.`, "warn");
        const c = (data?.cabs || []).find(x => (x.id || x.name) === picked.id) || { name: picked.name, id: picked.id };
        picked = null; pickHint(); paint();
        openSeat(c, s.seat);
      },
    };
  };
  const paint = () => {
    if (!lastMap) return;
    $("#seatlm").textContent = lastMap.lm ? "· " + lastMap.lm + (lastMap.mode === "relay" ? (lastMap.shared ? " (hub, shared)" : " (hub)") : "") : "";
    window.exvs2SeatMap($("#seatmap"), lastMap, mapOpts());
    window.exvs2HubLms($("#hublms"), lastMap, {
      switchLm: async l => {
        if (!confirm(`Switch this relay to ${l.name || l.id}? The Client will rejoin that LM (cabs are not restarted).`)) return;
        try { await apiConfirm("/api/op/lm/switch", { lm: l.id || l.name || "" }); banner("Switching to " + (l.name || l.id) + "…"); await drawMap(); }
        catch (e) { if (e.code !== "cancelled") banner(e.message, "bad"); }
      },
    });
  };
  const drawMap = async () => {
    if (!$("#seatmap")) return;
    const seq = ++mapSeq;
    try {
      const m = await api("/api/lm/seats");
      if (seq !== mapSeq) return;
      lastMap = m; paint();
    } catch (e) {
      if (seq !== mapSeq) return;
      $("#seatmap").replaceChildren(el("p", { class: "muted", text: e.message }));
    }
  };
  pollVisible(() => { if (!$("#seatdlg").open) return drawMap(); }, 5000);
  // [2026-11-22] /cabs?cab=<folder id> (the Client window's per-cab Settings button): show that cab's row.
  const wantCab = new URLSearchParams(location.search).get("cab");
  if (wantCab) setTimeout(async () => {
    const r = rows.get(wantCab); if (r && r.tr) r.tr.classList.add("cab-focus");
    try { if (!ed.openId) await openSettings(wantCab); } catch { }
  }, 300);
  $("#seatcancel").addEventListener("click", () => $("#seatdlg").close());
  // [2026-11-28] "Change and restart" (seatgo) and "Change and save" (seatsave): the same request, save = true writes only.
  const runSeat = save => async e => {
    const btns = [$("#seatgo"), $("#seatsave")], was = btns.map(x => x.disabled);
    await busy(e.target, async () => {
      btns.forEach(x => x.disabled = true);
      try {
        const q = seatReq;
        banner(save ? L("extra.seat_saving", "Saving {0}… (the game is not started or restarted)", q.name) : `Working on ${q.name}… closing it, changing the seat, starting it again.`);
        const r = q.with ? await api("/api/op/cabs/seat-swap", { name: q.name, with: q.with, save })
          : q.seat ? await api("/api/op/cabs/seat", { name: q.name, seat: q.seat, save })
            : await api("/api/op/cabs/seat-undo", { name: q.name });
        $("#seatdlg").close();
        $("#cabout")?.replaceChildren(...r.steps.map(x => el("li", { text: `${q.name}: ${x}` })));
        banner(r.message, r.ok ? "" : "bad"); await draw();
      } finally { btns.forEach((x, i) => x.disabled = was[i]); }
    });
  };
  $("#seatgo").addEventListener("click", runSeat(false));
  $("#seatsave").addEventListener("click", runSeat(true));
  // [2026-11-28] Linux runner dialog: runner dropdown (found on this PC, or a custom path), the cab's own variables,
  // Extra DLL overrides, GameMode / Gamescope (global or this cab's own), and a preview of the command Start runs.
  const penv = lxEnvEditor($("#penv")), pgs = lxGamescopeForm($("#pgs"));
  let profSaved = null;
  const fillRunners = (keepPath, real) => {
    const sel = $("#prunner"), list = (lxScan && lxScan.runners) || [];
    const groups = [["proton", "Proton"], ["wine", "Wine"], ["umu", "umu-run"]].map(([k, label]) => {
      const opts = list.map((r, i) => [r, i]).filter(([r]) => r.kind === k).map(([r, i]) => el("option", { value: String(i), text: lxRunnerLabel(r), translate: "no" }));
      return opts.length ? el("optgroup", { label }, ...opts) : null;
    }).filter(Boolean);
    sel.replaceChildren(...groups, el("option", { value: "custom", text: "Custom path…" }));
    const path = (keepPath || "").replace(/\/+$/, "");
    const hit = list.findIndex(r => r.kind === $("#pkind").value && (r.path.replace(/\/+$/, "") === path || (real && r.real === real)));
    sel.value = hit >= 0 ? String(hit) : "custom";
    $("#prunnerhint").textContent = list.length ? `Found ${list.length} runner(s) on this PC. Pick one, or Custom path to type your own.` : "No Steam Proton or Wine was found. Install one (or Steam), press Refresh, or type a custom path.";
  };
  const wrapHint = () => {
    const gm = lxScan && lxScan.gameMode, gs = lxScan && lxScan.gamescope;
    $("#pgm").querySelector('option[value="on"]').textContent = gm && gm.available ? "On" : "On (gamemoderun isn't installed)";
    $("#pgsmode").querySelector('option[value="on"]').textContent = gs && gs.available ? "On, with this cab's options" : "On, with this cab's options (gamescope isn't installed)";
    const parts = [];
    if (!(gm && gm.available)) parts.push("GameMode isn't installed: install the gamemode package to use it.");
    if (!(gs && gs.available)) parts.push("Gamescope isn't installed: install the gamescope package to use it.");
    $("#pwraphint").textContent = parts.join(" ");
    $("#pgs").hidden = $("#pgsmode").value !== "on";
  };
  const readProfile = () => {
    const gsMode = $("#pgsmode").value, gm = $("#pgm").value;
    return { kind: $("#pkind").value, runnerPath: val("ppath") || null, prefixPath: val("pprefix") || null, steamClientPath: val("psteam") || null,
      env: penv.get(), reuseShim: profSaved ? profSaved.reuseShim !== false : true,
      extraDllOverrides: val("pdll") || null, gameMode: gm === "" ? null : gm === "on",
      gamescope: gsMode === "" ? null : pgs.get(gsMode === "on") };
  };
  let pvTimer = 0, pvSeq = 0;
  const preview = () => {
    if (!$("#ppreview").open || !cur) return;
    clearTimeout(pvTimer);
    pvTimer = setTimeout(async () => {
      const seq = ++pvSeq;
      try {
        const r = await api("/api/op/cabs/launch-preview", { name: cur.id || cur.name, linux: readProfile() });
        if (seq !== pvSeq) return;
        $("#pcmd").textContent = r.command + (r.env && r.env.length ? "\n\n" + r.env.map(x => x.name + "=" + x.value).join("\n") : "");
        $("#pnotes").replaceChildren(...(r.notes || []).map(t => el("li", { text: t })));
      } catch (e) { if (seq === pvSeq) { $("#pcmd").textContent = ""; $("#pnotes").replaceChildren(el("li", { text: e.message })); } }
    }, 250);
  };
  $("#profdlg").addEventListener("input", preview);
  $("#profdlg").addEventListener("change", preview);
  $("#ppreview").addEventListener("toggle", preview);
  $("#pgsmode").addEventListener("change", wrapHint);
  $("#prunner").addEventListener("change", () => {
    const v = $("#prunner").value; if (v === "custom") return;
    const r = lxScan.runners[+v]; if (!r) return;
    $("#pkind").value = r.kind; $("#ppath").value = r.path;
    if (r.kind === "proton" && r.steamRoot) $("#psteam").value = r.steamRoot;
  });
  $("#ppath").addEventListener("input", () => { $("#prunner").value = "custom"; });
  $("#pkind").addEventListener("change", () => fillRunners(val("ppath")));
  $("#prefresh").addEventListener("click", e => busy(e.target, async () => { await lxRunners(true); fillRunners(val("ppath")); wrapHint(); }));
  const openProfile = async c => {
    cur = c; const p = await api("/api/op/cabs/profile?name=" + encodeURIComponent(c.name)); const l = p.linux || {};
    profSaved = l;
    $("#profname").textContent = c.name; $("#pkind").value = l.kind || "wine"; $("#ppath").value = l.runnerPath || ""; $("#pprefix").value = l.prefixPath || ""; $("#psteam").value = l.steamClientPath || "";
    penv.set(l.env); $("#pdll").value = l.extraDllOverrides || "";
    $("#pgm").value = l.gameMode == null ? "" : l.gameMode ? "on" : "off";
    $("#pgsmode").value = l.gamescope == null ? "" : l.gamescope.enabled ? "on" : "off";
    pgs.set(l.gamescope || {});
    $("#pcmd").textContent = ""; $("#pnotes").replaceChildren();
    try { if (!lxScan) await lxRunners(false); } catch { lxScan = { runners: [] }; }
    fillRunners(l.runnerPath, p.runnerReal); wrapHint();
    $("#profdlg").showModal();
  };
  $("#pcancel").addEventListener("click", () => $("#profdlg").close());
  $("#psave").addEventListener("click", e => busy(e.target, async () => {
    // envEdited: the editor showed every saved variable (AMD fix WINEDLLOVERRIDES, the shim's LD_PRELOAD...), so its list is the whole list.
    await api("/api/op/cabs/profile", { name: cur.name, linux: readProfile(), envEdited: true });
    $("#profdlg").close(); banner("Saved."); draw();
  }));
  // [2026-11-28] Cabs › Linux launch tab (Linux only): what was found, global variables, GameMode, Gamescope.
  const initLinuxTab = () => {
    const lxEnv = lxEnvEditor($("#lx-env")), lxGs = lxGamescopeForm($("#lx-gs"));
    const lxDraw = () => {
      const sc = lxScan || { runners: [] };
      $("#lx-found").textContent = sc.runners.length ? `Found ${sc.runners.length} runner(s) in ${(sc.steamRoots || []).length} Steam folder(s), PATH, Lutris and Bottles.` : "No Steam Proton or Wine was found. Install one (or Steam), then press Refresh.";
      $("#lx-runners").replaceChildren(...sc.runners.map(r => el("tr", {},
        el("td", { translate: "no", text: r.name }), el("td", { text: r.kind === "proton" ? "Proton" + (r.flavor && r.flavor !== "Valve" ? " · " + r.flavor : "") : r.kind === "umu" ? "umu-run" : "Wine" }),
        el("td", { translate: "no", text: r.version || "—" }), el("td", { text: r.source }), el("td", { class: "path", translate: "no", text: r.path }))));
      const tool = (name, t, pkg) => el("div", { class: "lx-tool" }, el("b", { text: name }), el("span", { class: "pill " + (t && t.available ? "ok" : "warn"), text: t && t.available ? "Installed" : "Not installed" }),
        el("small", { translate: "no", text: t && t.available ? t.path + (t.version ? " · " + t.version : "") : "" }),
        t && t.available ? null : el("small", { text: `Install the ${pkg} package from your distribution to use it.` }));
      $("#lx-tools").replaceChildren(tool("GameMode (Feral)", sc.gameMode, "gamemode"), tool("Gamescope", sc.gamescope, "gamescope"));
      lxToolState($("#lx-gmstate"), sc.gameMode); lxToolState($("#lx-gsstate"), sc.gamescope);
      $("#lx-gm").disabled = !(sc.gameMode && sc.gameMode.available) && !$("#lx-gm").checked;
      $("#lx-gson").disabled = !(sc.gamescope && sc.gamescope.available) && !$("#lx-gson").checked;
    };
    const lxLoad = async refresh => {
      const g = await api("/api/op/linux/global");
      lxEnv.set(g.env); $("#lx-gm").checked = !!g.gameMode; $("#lx-gson").checked = !!(g.gamescope && g.gamescope.enabled); lxGs.set(g.gamescope);
      try { await lxRunners(refresh); } catch (e) { lxScan = { runners: [] }; $("#lx-msg").textContent = e.message; }
      lxDraw();
    };
    $("#lx-refresh").addEventListener("click", e => busy(e.target, async () => { await lxRunners(true); lxDraw(); }));
    $("#lx-save").addEventListener("click", e => busy(e.target, async () => {
      await api("/api/op/linux/global", { env: lxEnv.get(), gameMode: $("#lx-gm").checked, gamescope: lxGs.get($("#lx-gson").checked) });
      $("#lx-msg").textContent = "Saved. Takes effect the next time each cab starts."; banner("Saved.");
    }));
    lxLoad(false).catch(e => { if ($("#lx-msg")) $("#lx-msg").textContent = e.message; });
  };
  // Same folder settings panel as Game folders (Network, Graphics, Dev menu, Controls, Preview / save / undo).
  const openSettings = async id => {
    if (!ed.data) await ed.load();
    ed.toggle(id);
    drawRows();
    ed.render();
  };
  ed = bindFolderSettings({ modal: true, onClose: () => drawRows(), afterChange: async () => { await draw(); if (window.exvs2RefreshLinked) await window.exvs2RefreshLinked(); } });
  ed.wirePreview();
  bindAddFolder({ afterAdd: async () => { await draw(); if (window.exvs2RefreshLinked) await window.exvs2RefreshLinked(); } });
  // [2026-12-13 facelift] one "+ Add cab" menu: Add existing folder, Find game folders (added by the finder), Create extra cabs
  { const ab = $("#addcabbtn"), am = $("#addmenu");
    if (ab && am) {
      ab.addEventListener("click", ev => { ev.stopPropagation(); am.hidden = !am.hidden; ab.setAttribute("aria-expanded", String(!am.hidden)); });
      am.addEventListener("click", () => { am.hidden = true; ab.setAttribute("aria-expanded", "false"); });
      document.addEventListener("click", ev => { if (!am.hidden && !am.contains(ev.target) && ev.target !== ab) { am.hidden = true; ab.setAttribute("aria-expanded", "false"); } });
    }
    $("#addlinked")?.addEventListener("click", () => { window.exvs2ShowCabTab?.("advanced"); $("#mc-linked")?.scrollIntoView({ behavior: "smooth", block: "start" }); });
  }
  window.exvs2OnVault = v => { vault = v; if (data) drawRows(); };
  const loadVault = async () => { try { vault = await api("/api/op/vault"); if (data) drawRows(); } catch { } };
  loadVault(); setInterval(() => { if (!document.hidden) loadVault(); }, 20000);
  $("#pvok")?.addEventListener("click", () => { padCancel = null; for (const r of rows.values()) if (r.pad) delete r.pad.dataset.saving; }, true);
  $("#preview")?.addEventListener("close", () => { if (padCancel) { const fn = padCancel; padCancel = null; fn(); } });
  await draw();
  if ($("#seatmap")) await drawMap();
  // [2026-11-28] Linux launch tab: Linux only (Windows starts the exe itself).
  if (!data.windows && $("#lxcard")) { $("#lxcard").hidden = false; initLinuxTab(); }
  else if ((location.hash || "").replace(/^#/, "") in { linux: 1, proton: 1, runners: 1, gamescope: 1, gamemode: 1 } && window.exvs2ShowCabTab) window.exvs2ShowCabTab("advanced");
  if ($("#extlm")) $("#extlm").checked = data.externalLm;
  if ($("#delay")) { $("#delay").value = data.delaySeconds; $("#delay").addEventListener("change", () => busy(null, () => api("/api/op/parity", { cabDelaySeconds: +$("#delay").value || 0 }))); }
  $("#selall")?.addEventListener("click", () => busy(null, async () => { for (const r of rows.values()) if (!r.pick.disabled && !r.pick.checked) {
    r.pick.checked = true; await api("/api/op/cabs/launch-with-play", { name: r.id, on: true }); } banner("All cabs start with Play."); }));
  // [2026-12-04] Stop all cabs: every running cab at the same time (force-quit of each cab's process tree);
  // the rows show each cab's own progress while it runs.
  $("#stopall")?.addEventListener("click", e => busy(e.target, async () => {
    const on = [...rows.values()].filter(r => r.toggle.classList.contains("danger"));
    if (!on.length) return banner("No cab is running.", "warn");
    if (!confirm(`Stop all ${on.length} running cab(s) at once? Each cab is force-quit; a match in progress on them is lost. The card server and LM keep running.`)) return;
    on.forEach(r => { r.toggle.dataset.busy = "1"; r.toggle.disabled = true; setText(r.toggle, "Stopping…"); });
    const tick = setInterval(() => draw().catch(() => { }), 700);
    try {
      const r = await api("/api/op/cabs/stop-all", {});
      $("#cabout")?.replaceChildren(...(r.results || []).map(x => el("li", { class: x.ok ? "" : "bad", text: `${x.name}: ${x.message}` })));
      banner((r.results || []).length ? (r.results.every(x => x.ok) ? `Stopped ${r.results.length} cab(s).` : "Some cabs didn't close (see the list).") : "No cab was running.", (r.results || []).some(x => !x.ok) ? "warn" : "");
    } finally { clearInterval(tick); on.forEach(r => delete r.toggle.dataset.busy); await draw(); }
  }));
  $("#startcabs").addEventListener("click", e => busy(e.target, async () => {
    const names = [...rows.values()].filter(r => r.pick.checked).map(r => r.pick.value);
    if (!names.length) return banner("Tick the cabs to start (the ticks are also what the Play button starts).", "warn");
    const withoutLm = !!$("#nolm")?.checked;
    banner(withoutLm ? "Starting… card server first, then each cab (no LM)." : "Starting… card server and LM first, then each cab.");
    let r = await api("/api/op/cabs/start", { names, externalLm: !!$("#extlm")?.checked, withoutLm });
    // [2026-11-27 plan §9.4] a cab held back for an unknown hook DLL: warn, ask, and start it again only after approval
    const held = r.results.filter(x => !x.started && (x.message || "").startsWith("Not started: its XINPUT9_1_0.dll isn't a known EXVS2 hook"));
    const approved = [];
    for (const x of held) {
      const row = [...rows.values()].find(q => q.pick.value === x.name || q.name === x.name);
      if (!confirm(`${x.name}: the hook DLL (XINPUT9_1_0.dll) in this cab folder isn't a known EXVS2 hook build. The game loads it with full access to your PC. Approve it and start the cab only if you know where it came from.`)) continue;
      await api("/api/op/cabs/hook-approve", { name: row ? row.pick.value : x.name, on: true }); approved.push(row ? row.pick.value : x.name);
    }
    if (approved.length) {
      const again = await api("/api/op/cabs/start", { names: approved, externalLm: !!$("#extlm")?.checked, withoutLm });
      r = { results: r.results.map(x => again.results.find(y => y.name === x.name) || x) };
    }
    $("#cabout")?.replaceChildren(...r.results.map(x => el("li", { class: x.started ? "" : "muted", text: `${x.name}: ${x.message}` })));
    banner(r.results.some(x => x.started) ? "Done. Watch the cab windows." : "No cab was started.", r.results.some(x => x.started) ? "" : "warn");
    await draw();
  }));
  pollVisible(() => draw(), 5000);
};

// [2026-11-19] Per replay: Download (read-only) and Copy to another game folder (preview, backup, refused while that cab runs).
const replayActs = (folder, file, others) => {
  const q = `folder=${encodeURIComponent(folder)}&file=${encodeURIComponent(file)}`;
  const to = el("select", { "aria-label": "Copy to" }, ...others.map(n => el("option", { value: n, text: n })));
  const copy = el("button", { type: "button", class: "ghost", text: "Copy to…", disabled: !others.length, onclick: e => busy(e.target, async () => {
    const body = { from: folder, to: to.value, file };
    const pv = await api("/api/op/replays/copy", body);
    if (pv.plan.targetHasSame) return banner(pv.plan.note);
    if (!confirm(`Copy ${file} into ${to.value}?\n\n${pv.plan.note}`)) return;
    const r = await api("/api/op/replays/copy", Object.assign({ apply: true }, body));
    banner(r.copied ? `Copied to ${to.value}. A backup of anything replaced is in data/replay-backups.` : r.plan.note); }) });
  return el("div", { class: "row" }, el("a", { class: "button ghost", href: "/api/replays/download?" + q, download: file, text: "Download" }), others.length ? to : null, others.length ? copy : null);
};
// [2026-11-22] The Replays page itself (tabs, filters, search, uploads) is replays.js; it uses replayActs for Download / Copy to.
window.exvs2ReplayActs = replayActs;

