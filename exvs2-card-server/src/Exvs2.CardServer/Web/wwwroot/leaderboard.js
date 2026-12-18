"use strict";
pages.leaderboards = async () => {
  const msg = $("#lbmsg");
  const hide = (n) => { if (n) n.hidden = true; };
  hide(msg);
  // [2026-12-06 combined board] Two tabs: Community (the default) and This Client (local cards). The tab is kept in the URL hash.
  hashTabs("lbtabs", "lbtab", { client: "client", local: "client", "this-client": "client", thisclient: "client", mine: "client", cards: "client", community: "community", global: "community", all: "community" }, "community");
  let data;
  try { data = await api("/api/leaderboards"); }
  catch (err) {
    if (msg) { msg.hidden = false; msg.textContent = err.message || "Could not load leaderboards."; }
    return;
  }
  const empty = (tbody, cols, text) => tbody.replaceChildren(el("tr", {}, el("td", { colspan: cols, class: "muted", text })));
  const pilots = (rows, cols, cells, none) => {
    if (!rows || !rows.length) return empty(cols.tbody, cols.n, none || "No ranked pilots on this Client yet.");
    cols.tbody.replaceChildren(...rows.map(r => el("tr", { class: r.mine ? "mine" : "" }, ...cells(r))));
  };
  const local = data.local || {};
  const MF = window.exvs2MatchFilter;
  // [2026-11-28] translated text with {0}-style placeholders
  const L = (key, fb, ...a) => { try { if (window.t) return window.t(key, ...a); } catch { } return fb.replace(/\{(\d+)\}/g, (m, i) => a[+i] ?? m); };
  // [2026-11-28] The rank badge next to a name: the player-level picture from the Client's image source (the same /api/img
  // folder the suit and stage pictures use; nothing is bundled). Without the picture the text "Lv. N" shows instead.
  function rankBadge(level) {
    if (!(level >= 1 && level <= 1000) || !window.exvs2SetPicSrc) return null;
    const wrap = el("span", { class: "lb-badge", title: "Lv. " + level }), img = el("img", { alt: "Lv. " + level, loading: "lazy", decoding: "async" });
    wrap.append(img);
    window.exvs2SetPicSrc(img, wrap, "/api/img/player_level/0/" + level + ".webp", "Lv. " + level);
    return wrap;
  }
  // [2026-11-22] favorite suit (picture from the image folder when there is one), class rank and suit rank
  await window.exvs2LoadSuitNames?.();
  const favCell = id => el("td", { class: "lb-fav" }, id ? (window.exvs2SuitPics ? window.exvs2SuitPics(id, "", { compact: true }) : "MS #" + id) : "—");
  const classText = (cls, grade) => cls ? window.exvs2ClassName(cls) + (grade >= 1 && grade <= 10 ? " " + grade : "") : "—";
  const classCell = (cls, grade) => el("td", { text: classText(cls, grade), translate: cls ? "no" : null });
  pilots(local.level, { tbody: $("#levelrows"), n: 10 }, r => [
    el("td", { text: String(r.rank) }), el("td", { class: "lb-pilot" }, rankBadge(Number(r.level ?? r.playerLevelId)), el("span", { text: r.name || "Hidden pilot", "data-pname": r.name || "", "data-ppilot": r.name && /^[1-9][0-9]{0,9}$/.test(String(r.pilotId || "")) ? String(r.pilotId) : null })),
    el("td", { text: String(r.prestige ?? "") }), el("td", { text: String(r.level ?? r.playerLevelId ?? "") }),
    el("td", { text: String(r.exp ?? r.playerExp ?? "") }), el("td", { text: String(r.wins ?? r.totalWin ?? "") }),
    el("td", { text: String(r.losses ?? r.totalLose ?? "") }),
    favCell(r.favMsId), classCell(r.classId, r.grade),
    el("td", { text: r.suitRank ? "#" + r.suitRank : "—", title: r.suitRank ? "Rank among this Client's pilots by battles with this suit" : "" }),
  ]);
  // [2026-11-25 class-rank] every pilot with a class match, ordered like the community board (class, rate, win rate,
  // matches); class and grade in one cell ("Valiant 5"), like the game's plate
  const winRate = r => (r.wins || r.losses) ? (r.winRate ?? Math.round(1000 * r.wins / (r.wins + r.losses)) / 10) + "%" : "";
  const classCells = r => [el("td", { text: String(r.rank) }), el("td", { text: r.name || "Hidden pilot", "data-pname": r.name || "", "data-ppilot": r.name && /^[1-9][0-9]{0,9}$/.test(String(r.pilotId || "")) ? String(r.pilotId) : null }),
    classCell(r.classId, r.grade), el("td", { text: String(r.rate ?? "") }),
    el("td", { text: String(r.wins ?? "") }), el("td", { text: String(r.losses ?? "") }), el("td", { text: winRate(r) })];
  pilots(local.solo || local.classSolo, { tbody: $("#solorows"), n: 7 }, classCells);
  pilots(local.team || local.classTeam, { tbody: $("#teamrows"), n: 7 }, classCells);

  window.exvs2DecorateNames?.(document);   // [2026-11-20 quality] bars for pilots who are online right now
  const hint = $("#commhint");
  const box = $("#commboards");
  const comm = data.community || [];
  const available = comm.filter(b => b.available);
  // [2026-12-06 combined board] The sources of the community side: "All servers" (the master list's merged board, one
  // row per player) when the player's master list offers it, and the server this Client is set to. No address is
  // ever shown: a server with no saved name reads "This server".
  const cmb = data.combined || {};
  // [2026-12-12 server picker] After "All servers" come the player's saved servers (the master list's servers are saved by themselves),
  // by saved name only. The server this Client is set to already has its board in this answer; every other server's board is asked for
  // when it is picked (/api/leaderboards/server?id=), so the page doesn't wait on servers nobody looked at.
  const sources = [];
  if (cmb.available && (cmb.boards || []).length) sources.push({ id: "all", label: L("extra.lb_all_servers", "All servers"), boards: cmb.boards });
  const saved = Array.isArray(data.servers) ? data.servers : [];
  const activeSaved = data.activeServerId ? saved.find(x => x.id === data.activeServerId) : null;
  const thisServerLabel = activeSaved ? activeSaved.name : (data.matchmaker && !/:\/\//.test(data.matchmaker) ? String(data.matchmaker) : L("extra.lb_this_server", "This server"));
  const activeSource = available.length ? { id: "server", label: thisServerLabel, boards: available, active: true } : null;
  if (activeSource && !activeSaved) sources.push(activeSource);
  for (const sv of saved) {
    if (activeSource && activeSaved && sv.id === activeSaved.id) sources.push({ ...activeSource, id: "s:" + sv.id });
    else sources.push({ id: "s:" + sv.id, sid: sv.id, label: sv.name, boards: null });
  }
  if (!sources.length) {
    const reason = (comm[0] && comm[0].reason) || cmb.reason || "Community boards are unavailable.";
    if (hint) hint.textContent = reason;
    box.replaceChildren();
    return;
  }
  // [2026-11-24 leaderboard-fix] say when this Client's own records are not reaching the board
  const snap = data.snapshot;
  let why = "";
  if (snap && !snap.ok) {
    if (snap.error === "server-id-mismatch") why = "This matchmaker doesn't take community board records from a Client's own key yet (the matchmaker needs an update).";
    else if (snap.error === "shared-secret") why = snap.message || "";
    else if (snap.status) why = `The matchmaker refused this Client's records (${snap.error ? snap.status + " " + snap.error : "HTTP " + snap.status}).`;
    else why = "This Client's records could not be sent.";
  }
  const src = { cur: sources[0] };   // "All servers" first when there is one
  const BOARDS = ["class-solo", "class-team", "mix"];
  // [2026-12-12 server picker] A server's board is asked for once, when it is first picked. One plain line when it can't be read.
  let loadSeq = 0;
  const loadSource = x => {
    if (x.boards || x.pending) return x.pending || Promise.resolve();
    x.loading = true; x.error = "";
    x.pending = (async () => {
      try {
        const r = await api("/api/leaderboards/server?id=" + encodeURIComponent(x.sid));
        if (r.available && (r.boards || []).length) x.boards = r.boards;
        else x.error = r.reason || `${x.label} didn't return a leaderboard.`;
      } catch (err) { x.error = (err && err.message) || `${x.label} didn't return a leaderboard.`; }
      x.loading = false; x.pending = null;
    })();
    return x.pending;
  };
  await loadSource(src.cur);   // only when there is no "All servers" board and this Client's own server has none either
  const setHint = () => {
    if (!hint) return;
    const rule = data.communityRule || L("extra.lb_confirmed_only", "These boards only count confirmed online matches. Matches on this PC stay on This Client.");
    if (src.cur.id === "all") { const base = cmb.merged ? L("extra.lb_all_hint_merged", "Every server on the master list in one board. A pilot who played on more than one server appears once, with all their confirmed online matches added together.") : L("extra.lb_all_hint", "Every server on the master list in one board. A pilot who played on more than one server appears once per server. Only confirmed online matches are counted.");
      hint.textContent = base + (cmb.note ? " " + cmb.note : ""); hint.classList.toggle("warn", !!cmb.note); }
    else if (src.cur.error) { hint.textContent = src.cur.error; hint.classList.add("warn"); }
    else if (src.cur.loading) { hint.textContent = `Loading ${src.cur.label}…`; hint.classList.remove("warn"); }
    else { const own = src.cur.active ? why : ""; hint.textContent = [`From ${src.cur.label}.`, rule, own].filter(Boolean).join(" "); hint.classList.toggle("warn", !!own); }
  };
  setHint();
  const title = { "class-solo": "Class (solo)", "class-team": "Class (team)", mix: "Mix" };
  // [2026-11-28] Game-style community board. Ranks 1-3 gold / silver / bronze, 4-10 large rows, 11+ regular compact rows.
  // Search and filters (player name, suit, game mode = the board) never renumber: every row keeps its true rank.
  // This Client's own pilots fill in what the board lacks (player level for the badge, favorite suit before the first
  // snapshot with a suit reached the matchmaker).
  // [2026-12-13 show names] Every row shows its real name. "Hidden pilot" is only the fallback for a row with no name
  // (for example from an older server that never sent one); the hidden flag alone no longer hides a name.
  const named = r => !!(r.name && String(r.name).trim());
  const localBy = new Map();
  for (const r of local.level || []) if (named(r)) localBy.set(MF.norm(r.name), { level: Number(r.level ?? r.playerLevelId) || 0, fav: Number(r.favMsId) || 0 });
  const effSuit = r => !named(r) ? 0 : (Number(r.topSuitId) || localBy.get(MF.norm(r.name || ""))?.fav || 0);
  const levelOf = r => !named(r) ? 0 : (Number(r.level) || localBy.get(MF.norm(r.name || ""))?.level || 0);
  let me = null;
  try { me = await api("/api/card/me"); } catch { }
  const myName = me && me.name ? String(me.name) : "";
  const cf = { board: src.cur.boards ? src.cur.boards[0].board : BOARDS[0], name: { name: "", exact: false }, suit: { suit: "" }, shown: 50 };
  const PAGE = 50;
  const boardRows = b => [...(b.rows || []).map(r => ({ r, prov: false })), ...((b.showProvisional && b.provisional) ? b.provisional : []).map(r => ({ r, prov: true }))];
  const curBoard = () => (src.cur.boards || []).find(b => b.board === cf.board) || (src.cur.boards || [])[0] || { board: cf.board, rows: [] };
  const filtered = () => {
    const q = MF.norm(cf.name.name), want = cf.suit.suit ? Number(cf.suit.suit) : 0;
    return boardRows(curBoard()).filter(({ r }) => {
      if (q) { const n = MF.norm(named(r) ? r.name : ""); if (cf.name.exact ? n !== q : !n.includes(q)) return false; }
      if (want && effSuit(r) !== want) return false;
      return true;
    });
  };
  const rowEl = ({ r, prov }) => {
    const big = !prov && r.rank >= 1 && r.rank <= 10, medal = !prov && r.rank >= 1 && r.rank <= 3 ? " lbx-m" + r.rank : "";
    const shown = named(r) ? r.name : "Hidden pilot";
    const mine = !!myName && named(r) && MF.norm(r.name) === MF.norm(myName);
    const winRate = r.winRate != null ? r.winRate + "%" : "";
    return el("li", { class: "lbx-row" + (big ? " lbx-big" : "") + medal + (prov ? " lb-prov" : "") + (mine ? " lb-me" : ""), "data-mine": mine ? "1" : null },
      el("span", { class: "lbx-rank", text: prov || !r.rank ? "—" : String(r.rank) }),
      el("span", { class: "lbx-who" }, rankBadge(levelOf(r)), el("span", { class: "lbx-name", text: shown, "data-pname": named(r) ? r.name : "", "data-ppilot": named(r) && /^[1-9][0-9]{0,9}$/.test(String(r.pilotId || "")) ? String(r.pilotId) : null }), (src.cur.id === "all" && r.server) ? el("span", { class: "lbx-srv muted", text: r.server, translate: "no" }) : null),
      el("span", { class: "lbx-cls", text: classText(r.classId, r.grade), translate: r.classId ? "no" : null }),
      el("span", { class: "lbx-n", title: "Rate", text: String(r.rate ?? "") }),
      el("span", { class: "lbx-n", title: "Wins", text: String(r.wins ?? "") }),
      el("span", { class: "lbx-n", title: "Losses", text: String(r.losses ?? "") }),
      el("span", { class: "lbx-n", title: "Win rate", text: winRate }),
      el("span", { class: "lbx-fav" }, effSuit(r) ? (window.exvs2SuitPics ? window.exvs2SuitPics(effSuit(r), "", { compact: true }) : "MS #" + effSuit(r)) : "—"));
  };
  const list = el("ol", { class: "lbx-list" }), count = el("p", { class: "muted lbx-count" }), more = el("button", { type: "button", class: "ghost", text: "Show more" });
  const head = el("div", { class: "lbx-row lbx-head", "aria-hidden": "true" },
    ...["Rank", "Pilot", "Class", "Rate", "W", "L", "Win rate", "Favorite suit"].map(t => el("span", { text: t })));
  const note = el("p", { class: "hint", role: "status", hidden: true });
  const drawList = () => {
    const all = filtered(), cut = all.slice(0, cf.shown);
    list.replaceChildren(...cut.map(rowEl));
    if (!all.length && src.cur.loading) list.replaceChildren(el("li", { class: "muted lbx-none", text: "Loading…" }));
    else if (!all.length && src.cur.error) list.replaceChildren(el("li", { class: "muted lbx-none", text: src.cur.error }));
    else if (!all.length) list.replaceChildren(el("li", { class: "muted lbx-none", text: curBoard().rows?.length || curBoard().provisional?.length ? "No pilots match these filters." : (curBoard().minMatches ? `No ranked pilots yet (a pilot is ranked after ${curBoard().minMatches} confirmed matches).` : "No rows yet.") }));
    count.textContent = all.length ? L("extra.lb_showing", "Showing {0} of {1}", cut.length, all.length) : "";
    more.hidden = cut.length >= all.length;
    setTimeout(() => window.exvs2DecorateNames?.(list), 0);
  };
  const redraw = () => { cf.shown = PAGE; note.hidden = true; drawList(); };
  // game mode = the board
  const modeSel = el("select", { "aria-label": "Game mode" });
  const fillModes = () => { modeSel.replaceChildren(...(src.cur.boards ? src.cur.boards.map(b => b.board) : BOARDS).map(id => el("option", { value: id, text: title[id] || id }))); modeSel.value = cf.board; };
  fillModes();
  modeSel.addEventListener("change", () => { cf.board = modeSel.value; redraw(); });
  // server = which board set: "All servers" or this Client's server (only when there is a choice)
  const srvSel = el("select", { "aria-label": "Server" }, ...sources.map(x => el("option", { value: x.id, text: x.label })));
  const showSource = () => {
    if (src.cur.boards && !src.cur.boards.some(b => b.board === cf.board)) cf.board = src.cur.boards[0].board;
    fillModes(); setHint(); redraw();
    nameSlot.replaceChildren(el("span", { text: "Player" }), mkName()); suitSlot.replaceChildren(el("span", { text: "Suit" }), mkSuit());
  };
  srvSel.addEventListener("change", async () => {
    const want = sources.find(x => x.id === srvSel.value) || sources[0], seq = ++loadSeq;
    src.cur = want;
    if (!want.boards) {
      want.error = "";   // picking it again tries again
      const wait = loadSource(want);
      showSource();   // "Loading…" while the server answers
      await wait;
      if (seq !== loadSeq) return;   // picked something else meanwhile
    }
    showSource();
  });
  const srvSlot = sources.length > 1 ? el("label", { class: "lbx-field" }, el("span", { text: "Server" }), srvSel) : null;
  const namesOf = () => { const m = new Map(); for (const { r } of boardRows(curBoard())) if (named(r)) m.set(r.name, (m.get(r.name) || 0) + 1); return [...m].map(([name, count]) => ({ name, count })).sort((x, y) => x.name.localeCompare(y.name)); };
  const suitsOf = () => { const m = new Map(); for (const { r } of boardRows(curBoard())) { const id = effSuit(r); if (id) m.set(id, (m.get(id) || 0) + 1); } return [...m].map(([id, count]) => ({ id, count })); };
  const mkName = () => MF.playerPicker([], cf.name, redraw, { label: "Player", placeholder: "Any player", getPlayers: namesOf });
  const mkSuit = () => MF.suitPicker(cf.suit, suitsOf, redraw, { label: "Suit", placeholder: "Any suit" });
  const nameSlot = el("div", { class: "lbx-field" }, el("span", { text: "Player" }), mkName());
  const suitSlot = el("div", { class: "lbx-field" }, el("span", { text: "Suit" }), mkSuit());
  const modeSlot = el("label", { class: "lbx-field" }, el("span", { text: "Game mode" }), modeSel);
  const clearBtn = el("button", { type: "button", class: "ghost", text: "Clear" });
  clearBtn.addEventListener("click", () => {
    cf.name.name = ""; cf.name.exact = false; cf.suit.suit = ""; cf.board = src.cur.boards[0].board; modeSel.value = cf.board;
    nameSlot.replaceChildren(el("span", { text: "Player" }), mkName()); suitSlot.replaceChildren(el("span", { text: "Suit" }), mkSuit());
    redraw();
  });
  // My Rank: the signed-in (or picked) card's row on this board; clears the search first when it hides the row, and
  // opens as many rows as it takes to reach it.
  const myBtn = el("button", { type: "button", text: "My Rank" });
  if (!myName) { myBtn.disabled = true; myBtn.title = "Sign in with a card, or pick one on My card, to find your rank."; }
  myBtn.addEventListener("click", () => {
    const b = curBoard(), mine = x => named(x.r) && MF.norm(x.r.name) === MF.norm(myName);
    if (!boardRows(b).some(mine)) {
      note.textContent = L("extra.lb_not_ranked", "{0} isn't on the {1} board yet (a pilot is ranked after {2} confirmed matches, and only the top {3} are shown here).", myName, title[b.board] || b.board, b.minMatches || 5, (b.rows || []).length);
      note.hidden = false; return;
    }
    if (!filtered().some(mine)) {
      cf.name.name = ""; cf.name.exact = false; cf.suit.suit = "";
      nameSlot.replaceChildren(el("span", { text: "Player" }), mkName()); suitSlot.replaceChildren(el("span", { text: "Suit" }), mkSuit());
    }
    const idx = filtered().findIndex(mine);
    cf.shown = Math.max(cf.shown, Math.ceil((idx + 1) / PAGE) * PAGE);
    note.hidden = true; drawList();
    const row = list.querySelector('[data-mine="1"]');
    if (row) { row.scrollIntoView({ block: "center" }); row.classList.add("lb-found"); setTimeout(() => row.classList.remove("lb-found"), 2600); }
  });
  more.addEventListener("click", () => { cf.shown += PAGE; drawList(); });
  const bar = el("div", { class: "lbx-bar" }, ...(srvSlot ? [srvSlot] : []), modeSlot, nameSlot, suitSlot, el("div", { class: "lbx-actions" }, clearBtn, myBtn));
  box.replaceChildren(bar, note, count, head, list, el("div", { class: "row" }, more));
  drawList();
};
