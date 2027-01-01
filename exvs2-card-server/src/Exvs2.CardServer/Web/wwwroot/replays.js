"use strict";
// [2026-11-22] Replays page: tabs (Replays · Search · Uploads), date range + "My matches" filters, player search,
// suit pictures in the opened replay only (loaded at runtime from the operator's image folder via /api/img, with a
// name tile when the picture isn't there; never shipped with the Client), and best-guess links to Match history.
// Read-only: replay files and the replay list are never changed here.
// [2026-11-24] Four team/opponent name boxes (Teammate 1, Teammate 2, Opponent 1, Opponent 2) on Replays and Search.
// Team boxes match the signed-in player's own team when that player is in the replay; otherwise either team can be
// Team 1. Each box suggests players who appear in replays that already fit the other boxes, the date range and My
// matches. The filter runs on every loaded replay, then the page shows the newest 300 matches.
// [2026-11-24] The stage each replay was played on (the replay header's stage id): name + picture in the list row and
// a bigger picture in the opened replay (picture from the operator's image folder, as for suits), plus a Stage filter.
(() => {
  // [2026-11-24] a replay's save time is real UTC (as the official LM writes it); show it, and pick its day, in this PC's time
  const when = d => d ? new Date(d).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" }) : "Unknown time";
  const dayKey = d => MF.dayKey(d, false);
  const pName = p => p.name || (p.human ? "Player" : "CPU");
  const suitName = p => window.exvs2SuitDisplay ? window.exvs2SuitDisplay(p.suit, p.suitName || "") : (p.suit ? "MS #" + p.suit : "—");
  // [2026-11-22] date / "My matches" / player + suit search: shared with Match history (matchfilter.js)
  const MF = window.exvs2MatchFilter;
  const norm = MF.norm;
  let data = null, all = [];

  const state = { from: "", to: "", mine: false, folder: "all", stage: "", mode: "" };
  // [2026-11-28] A replay file doesn't record the game mode, so it comes from the Match history result the replay links to
  // (best guess, see "In match history"). Replays with no link are "Not in match history".
  const modeOf = x => { const l = x.links || []; const h = l.find(k => k.mine && k.mode) || l.find(k => k.mode); return h ? h.mode : ""; };
  const modeText = m => m === "none" ? "Not in match history" : (window.exvs2ModeName ? window.exvs2ModeName(m) : m);
  const inMode = x => !state.mode || (state.mode === "none" ? !modeOf(x) : modeOf(x) === state.mode);
  const stageChip = (id, size, mid) => window.exvs2StageChip ? window.exvs2StageChip(id, { size, mid: !!mid }) : null;
  const stageLabel = id => (window.exvs2StageName && window.exvs2StageName(id)) || (id > 0 ? "Stage #" + id : "");
  const inStage = x => !state.stage || String(x.stage) === state.stage;
  const search = { you: { name: "", exact: false, suit: "" }, teammate: { name: "", exact: false, suit: "" }, opponent1: { name: "", exact: false, suit: "" }, opponent2: { name: "", exact: false, suit: "" } };
  const searchFilled = () => ["you", "teammate", "opponent1", "opponent2"].some(k => search[k].name || search[k].suit);

  function isMine(x) {
    if (x.links?.some(l => l.mine)) return true;
    const me = norm(data?.me?.name || status?.cardName);
    return !!me && x.players.some(p => p.human && norm(p.name) === me);
  }
  const inDates = x => MF.inDates(state, x.savedAt);
  // A player's own team when their signed-in name is in the replay; otherwise either team may satisfy Team 1.
  function sidesOf(x) {
    const me = norm(data?.me?.name || status?.cardName);
    let mineTeam = null;
    if (me) {
      const hit = (x.players || []).find(p => p.human && norm(p.name) === me);
      if (hit && hit.team >= 0) mineTeam = hit.team;
    }
    const asP = p => ({ name: pName(p), suit: p.suit });
    const a = (x.players || []).filter(p => p.team === 0).map(asP);
    const b = (x.players || []).filter(p => p.team === 1).map(asP);
    if (mineTeam === 0) return { either: false, team: a, foes: b };
    if (mineTeam === 1) return { either: false, team: b, foes: a };
    return { either: true, a, b };
  }
  function matchesSearch(x) {
    const tq = [search.you, search.teammate], fq = [search.opponent1, search.opponent2];
    const s = sidesOf(x);
    if (!s.either) return MF.matchTeams(s.team, s.foes, tq, fq);
    return MF.matchTeams(s.a, s.b, tq, fq) || MF.matchTeams(s.b, s.a, tq, fq);
  }
  function replayMatches() {
    return pool().filter(i => inDates(i.x) && inStage(i.x) && inMode(i.x) && (!state.mine || isMine(i.x))).map(i => {
      const s = sidesOf(i.x);
      return s.either ? { either: true, a: s.a, b: s.b } : { team: s.team, foes: s.foes };
    });
  }
  function replaySuggest(key) { return MF.suggestBox(replayMatches(), search, key, "name"); }
  function replaySuits(key) { return MF.suggestBox(replayMatches(), search, key, "suit"); }

  function detail(x, folder) {
    const box = el("div", { class: "replay-detail" });
    // pictures only when opened, so a long list doesn't fetch every suit image
    const teams = [0, 1].map(t => el("div", { class: "team" + (!x.draw && x.winTeam === t ? " win" : "") },
      el("h3", { text: "Team " + (t + 1) + (!x.draw && x.winTeam === t ? " · Win" : "") }),
      el("ul", { class: "plain rsuits" }, ...x.players.filter(p => p.team === t).map(p => el("li", { class: p.human ? "" : "cpu" },
        window.exvs2GamePic ? window.exvs2GamePic("suit", p.suit, suitName(p)) : null,
        el("span", {}, el("b", { text: pName(p) + (p.human ? "" : " (CPU)"), "data-profile": p.human && p.name ? p.name : null }), el("br"), el("span", { class: "muted", text: suitName(p) })))))));
    // [2026-11-24] the stage sits between the two teams (bigger picture than the list row)
    const st = window.exvs2StageChip ? window.exvs2StageChip(x.stage, { size: "lg", mid: true }) : null;
    box.append(el("div", { class: "teams" + (st ? " with-stage" : "") }, teams[0], st ? el("div", { class: "rstage-mid", "aria-label": "Stage" }, st) : null, teams[1]));
    const links = x.links || [];
    box.append(links.length
      ? el("p", { class: "rlinks" }, el("span", { class: "muted", text: "Match history: " }),
        ...links.map(l => el("a", { href: `/history?card=${encodeURIComponent(l.cardId)}#r${encodeURIComponent(l.resultId)}`, text: l.card + (l.mine ? " (you)" : "") })),
        el("span", { class: "hint", text: ` Best guess: same suit and within ${Math.max(1, Math.round((links[0].secondsApart || 0) / 60))} min.` }))
      : el("p", { class: "hint", text: "No match history found for this replay. Only results saved on this Client can be linked, matched by time and suit." }));
    box.append(el("p", { class: "hint", text: `${x.file}${x.size ? " · " + Math.round(x.size / 1024) + " KB" : ""}${x.spot ? " · store " + x.spot : ""} ${x.stage > 0 ? " · stage #" + x.stage : ""}${x.gameVersion ? " · game " + x.gameVersion : ""}` }));
    if (x.onDisk && window.exvs2ReplayActs) box.append(window.exvs2ReplayActs(folder, x.file, data.folders.map(o => o.folder).filter(n => n !== folder)));
    // Watch: place this replay first in the official LM list and start vsac29_Release_LM.exe. The LM plays it.
    if (x.onDisk) {
      const on = isWatched(folder, x.file);
      box.append(el("div", { class: "row rwatch" }, el("button", { type: "button", class: on ? "ghost" : "", text: on ? "Stop watching" : "Watch",
        title: on ? "Stop watching. The previous LM setting comes back." : "Watch this replay with the official LM. Close any running cab first.",
        onclick: e => busy(e.target, async () => {
          const r = on ? await api("/api/op/replays/watch/stop", {}) : await api("/api/op/replays/watch", { folder, file: x.file });
          data.watch = r.watch; drawWatch(); banner(r.message || "");
          const d = e.target.closest(".replay-detail"); if (d) { const again = detail(x, folder); d.replaceWith(again); }
        }) })));
    }
    return box;
  }
  // [EXV-51] Watch a replay: banner above the list while one replay is offered.
  const isWatched = (folder, file) => !!(data && data.watch && data.watch.folder === folder && data.watch.file === file);
  function drawWatch() {
    let box = $("#rwatch");
    if (!box) { box = el("div", { id: "rwatch" }); const probs = $("#rprobs"); if (probs) probs.after(box); }
    const w = data && data.watch;
    if (!w) { box.replaceChildren(); return; }
    box.replaceChildren(el("p", { class: "banner" },
      el("b", { text: "Watching a replay. " }),
      el("span", { text: w.message || "Official LM is running. The replay should start automatically in the LM window. If it doesn't, open Replay → Local in the LM and pick the first entry." }), " ",
      el("button", { type: "button", class: "ghost", text: "Stop watching", onclick: e => busy(e.target, async () => {
        const r = await api("/api/op/replays/watch/stop", {}); data.watch = r.watch; drawWatch(); banner(r.message || ""); redraw();
      }) })));
  }

  function row(x, folder, showFolder) {
    const d = el("details", { class: "replay" },
      el("summary", {},
        // [2026-11-24] top line: time and tags on the left, the stage (small picture + name) centered in the row
        el("span", { class: "rrow-head" },
          el("span", { class: "rrow-tags" }, el("b", { text: when(x.savedAt) }), showFolder ? el("span", { class: "pill", text: folder }) : null,
            x.draw ? el("span", { class: "pill", text: "Draw" }) : null, isMine(x) ? el("span", { class: "pill ok", text: "You" }) : null,
            (x.links || []).length ? el("span", { class: "pill", text: "In match history" }) : null,
            !x.listed ? el("span", { class: "pill", text: "Not in the list" }) : null, !x.onDisk ? el("span", { class: "pill bad", text: "File missing" }) : null),
          el("span", { class: "rrow-stage" }, stageChip(x.stage, "sm"))),
        el("span", { class: "muted rrow-players", text: x.players.map(p => pName(p) + " · " + suitName(p)).join("  /  ") })));
    d.addEventListener("toggle", () => { if (d.open && !d.querySelector(".replay-detail")) d.append(detail(x, folder)); });
    return d;
  }
  function list(host, items, empty) {
    const many = data.folders.length > 1;
    host.replaceChildren(el("p", { class: "muted", text: `${items.length} replay(s)` }),
      ...(items.length ? items.slice(0, 300).map(i => row(i.x, i.folder, many && state.folder === "all")) : [el("p", { class: "muted", text: empty })]));
    if (items.length > 300) host.append(el("p", { class: "hint", text: "Showing the newest 300. Narrow the dates to see older ones." }));
  }
  const pool = () => all.filter(i => state.folder === "all" || i.folder === state.folder);

  function emptyMsg() {
    if (searchFilled()) return "No replay has those players on those teams.";
    if (state.stage || state.mode) return "No replays with this stage and game mode in this range.";
    if (state.mine) return "None of these replays are yours (matched by your card's name or its match history).";
    return "No replays in this range.";
  }
  function drawBrowse() {
    const items = pool().filter(i => inDates(i.x) && inStage(i.x) && inMode(i.x) && (!state.mine || isMine(i.x)) && matchesSearch(i.x));
    list($("#rlist"), items, emptyMsg());
  }
  function drawSearch() {
    const items = all.filter(i => inDates(i.x) && inStage(i.x) && inMode(i.x) && (!state.mine || isMine(i.x)) && matchesSearch(i.x));
    list($("#rsearchout"), items, emptyMsg());
  }
  const redraw = () => { drawBrowse(); drawSearch(); if (!$("#uploads").hidden) uploads($("#ruploads"), false); };

  const refreshLists = () => document.querySelectorAll(".rteam-search").forEach(n => n.refreshLists?.());
  function filters(tab) {
    for (const h of document.querySelectorAll(".rfilters")) h.replaceChildren();
    const dates = MF.dateBar(state, () => { redraw(); refreshLists(); });
    if (tab === "uploads") return dates;
    const box = el("div");
    box.append(dates);
    // Stage + Game mode: only the values that appear in the loaded replays (shared with Match history)
    const bar = MF.stageModeBar(state, { stage: stageLabel, mode: modeText }, () => { redraw(); refreshLists(); });
    const stageIds = all.map(i => Number(i.x.stage));
    const modes = all.map(i => modeOf(i.x)).filter(Boolean);
    bar.setOptions(stageIds, modes, all.some(i => !modeOf(i.x)) ? ["none", modeText("none")] : null);
    box.append(bar);
    const onSearch = ev => {
      if (ev && ev.clear) {
        state.stage = ""; state.mode = "";
        const f = document.querySelector(`[data-rtab="${tab || "replays"}"] .rfilters`);
        if (f) f.replaceChildren(filters(tab));
        redraw();
        return;
      }
      redraw();
    };
    box.append(MF.teamSearch(search, [], [], onSearch, {
      suggest: replaySuggest,
      suits: replaySuits,
      hint: "Type a name, or open a box to see players who appear in replays with the other boxes' picks. Empty boxes are ignored. Both Team 1 boxes have to be on your team (in either seat) when you are in the replay; otherwise either team can be Team 1. Both opponent boxes have to be on the other team (in either seat). The same player can't be in two boxes.",
    }));
    return box;
  }

  function folderTabs() {
    const host = $("#rfoldtabs");
    if (data.folders.length <= 1) { host.hidden = true; return; }
    const ids = ["all", ...data.folders.map(f => f.folder)];
    const draw = () => host.replaceChildren(...ids.map(id => el("button", { type: "button", class: "tab" + (state.folder === id ? " on" : ""), role: "tab", "aria-selected": String(state.folder === id),
      text: id === "all" ? "All folders" : id, onclick: () => { state.folder = id; localStorage.setItem("exvs2.replays.folder", id); draw(); drawBrowse(); refreshLists(); } })));
    const saved = localStorage.getItem("exvs2.replays.folder");
    if (saved && ids.includes(saved)) state.folder = saved;
    draw();
  }

  function searchForm() {
    // Team / opponent boxes live in the shared filter bar (Replays and Search tabs).
    $("#rsearchform").replaceChildren();
  }

  async function uploads(host, mineOnly) {
    let u; try { u = await api("/api/uploads"); } catch (e) { host.replaceChildren(el("p", { class: "muted", text: e.status === 401 ? "Sign in with your card on My card to see your uploads." : (e.message || String(e)) })); return; }
    const w = d => new Date(d).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
    const items = u.items.filter(x => (!state.from || dayKey(x.playedAt) >= state.from) && (!state.to || dayKey(x.playedAt) <= state.to));
    host.replaceChildren(
      el("p", { class: "muted", text: (u.enabled ? "Replays and result screenshots the cab uploaded after a match." : "Cab uploads are off (Settings → Card server). Earlier uploads stay listed.") + (mineOnly ? " Only your card's uploads are shown." : "") }),
      items.length ? el("div", { class: "scrollx" }, el("table", { class: "tbl" }, el("thead", {}, el("tr", {}, ...["When", "Kind", mineOnly ? null : "Card", "Players", ""].filter(Boolean).map(t => el("th", { text: t })))),
        el("tbody", {}, ...items.map(x => el("tr", {}, el("td", { text: w(x.playedAt) }), el("td", { text: x.kind === "replays" ? "Replay" : "Screenshot" }),
          mineOnly ? null : el("td", { text: x.card || (x.fromLm ? "LM auto upload" : "") }),
          el("td", { text: (x.pilots || []).join(" · ") + (x.stageId ? ` (${stageLabel(x.stageId)})` : "") }),
          el("td", {}, el("a", { href: `/api/uploads/file?kind=${encodeURIComponent(x.kind)}&file=${encodeURIComponent(x.file)}`, download: x.file, text: "Download" }),
            x.kind === "replays" && !mineOnly ? el("button", { type: "button", text: "Watch", title: "Watch this replay with the official LM. Close any running cab first.",
              onclick: e => busy(e.target, async () => {
                const r = await api("/api/op/replays/watch", { upload: x.file });
                if (data) data.watch = r.watch; drawWatch(); banner(r.message || "");
              }) }) : null))))))
        : el("p", { class: "muted", text: "Nothing uploaded yet." }));
  }

  pages.replays = async () => {
    const op = !!status.operatorAccess;
    const upTab = document.querySelector('#rtabs [data-tab="uploads"]');
    if (!op) {
      // card owners only get their own uploads here; the game folders' replays stay operator-only
      document.querySelectorAll('#rtabs [data-tab="replays"], #rtabs [data-tab="search"]').forEach(b => b.hidden = true);
      if (upTab) upTab.textContent = "My uploads";
      $("#rintro").textContent = "Replays and result screenshots your cabs uploaded for your card.";
      hashTabs("rtabs", "rtab", { mine: "uploads", "my-uploads": "uploads" }, "uploads");
      return uploads($("#ruploads"), true);
    }
    hashTabs("rtabs", "rtab", { all: "replays", browse: "replays", find: "search", "my-uploads": "uploads", mine: "uploads" }, "replays", id => {
      if (id === "uploads") uploads($("#ruploads"), false);
      const f = document.querySelector(`[data-rtab="${id}"] .rfilters`); if (f && data) f.replaceChildren(filters(id));
    });
    await Promise.all([window.exvs2LoadSuitNames?.(), window.exvs2LoadStageNames?.()]);
    data = await api("/api/op/replays");
    drawWatch();
    all = data.folders.flatMap(f => f.replays.map(x => ({ x, folder: f.folder })));
    all.sort((a, b) => String(b.x.savedAt || "").localeCompare(String(a.x.savedAt || "")));
    const probs = data.folders.filter(f => f.problem || !f.found);
    // one note for every folder with the same problem (four cabs without replays shouldn't make four banners)
    const byText = new Map();
    for (const f of probs) { const t = f.problem || "No replay_store folder yet."; byText.set(t, [...(byText.get(t) || []), f.folder]); }
    $("#rprobs").replaceChildren(...[...byText].map(([t, names]) => el("p", { class: "banner warn", text: `${names.join(", ")}: ${t}` })));
    if (!data.folders.length) { $("#rlist").replaceChildren(el("p", { class: "muted", text: "No game folders yet. Add them in Settings → Game folders." })); return; }
    folderTabs(); searchForm();
    const cur = document.querySelector("#rtabs .tab.on")?.dataset.tab || "replays";
    const f = document.querySelector(`[data-rtab="${cur}"] .rfilters`); if (f) f.replaceChildren(filters(cur));
    redraw();
  };
})();
