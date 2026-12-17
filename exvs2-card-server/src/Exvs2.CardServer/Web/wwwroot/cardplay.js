"use strict";
// [2026-11-20] Shared by Match history (/history), the Stats page's Combat tab and, for CPU triad only, My card.
// [2026-11-22] burst_type 0 Extend, 1 Fighting, 2 Shooting: the one mapping in app.js (exvs2BurstName).
const playBurst = (b) => window.exvs2BurstName ? window.exvs2BurstName(b) : (b == null ? "—" : ({ 0: "Extend", 1: "Fighting", 2: "Shooting" }[b] || "Burst " + b));
const modeName = (m) => ({ "class-solo": "Class solo", "class-team": "Class team", free: "Free", fes: "Fes", shuffle: "Shuffle", offline: "Offline", cpu: "CPU", practice: "Practice", stage: "Stage", tournament: "Tournament", training: "Training", private: "Private", online: "Online" }[m] || m);
const whenPlayed = (iso) => { try { return new Date(iso).toLocaleString(); } catch { return iso || ""; } };
const msName = (id, name) => window.exvs2SuitDisplay ? window.exvs2SuitDisplay(id, name) : (name || (id ? "MS #" + id : "—"));
function ensureCardplayCss() {
  if (document.querySelector("link[href*='cardplay.css']")) return;
  const l = document.createElement("link");
  l.rel = "stylesheet";
  const src = document.querySelector("script[src*='app.js']")?.src || "/app.js";
  l.href = src.replace("app.js", "cardplay.css");
  document.head.appendChild(l);
}

// [2026-11-22] One VS-style section (caption tab + panel) inside host, created once.
function cardplaySection(host, id, title, cap, html) {
  const vsPanel = (title, inner) =>
    `<h3 class="oe-vstitle">${title}</h3>
    <div class="oe-vscontent">${inner}</div>`;
  let n = host.querySelector("#" + id);
  if (!n) {
    n = document.createElement("section");
    n.id = id;
    n.className = "oe oe-play cardplay-section";
    n.innerHTML = `<div class="oe-vspage"><div class="oe-vscap">${cap}</div><div class="oe-vspanel">${vsPanel(title, html)}</div></div>`;
    host.appendChild(n);
  }
  return n;
}

/// [2026-11-22] Combat stats (totals, by mode, by suit). Lives on the Stats page's Combat tab (moved off Match history).
window.exvs2FillCombatStats = (host, data) => {
  if (!host) return;
  ensureCardplayCss();
  const section = (id, title, cap, html) => cardplaySection(host, id, title, cap, html);
  const $in = (sel) => host.querySelector(sel) || document.querySelector(sel);
  // [2026-11-22] " for NAME" was spliced into "{0} battles recorded{1}", so the English "for" stayed in every translation.
  const who = data.cardName || "";
  section("combat-stats", "Combat stats", "Combat", `
    <p class="muted" id="combat-sum"></p>
    <div class="scrollx"><table class="tbl" id="combat-totals"><tbody></tbody></table></div>
    <h4>By mode</h4>
    <div class="scrollx"><table class="tbl"><thead><tr><th>Mode</th><th>Wins</th><th>Losses</th><th>Battles</th><th>Win rate</th></tr></thead><tbody id="combat-modes"></tbody></table></div>
    <h4>By suit</h4>
    <div class="scrollx"><table class="tbl"><thead><tr><th>Suit</th><th>Cost</th><th>Battles</th><th>W</th><th>L</th><th>Avg dmg</th><th>Avg taken</th><th>Last played</th></tr></thead><tbody id="combat-suits"></tbody></table></div>`);
  const t = (data && data.totals) || {};
  $in("#combat-sum").textContent = who
    ? `${t.battles || 0} battles recorded for ${who} (live results going forward, plus imported lifetime totals when present).`
    : `${t.battles || 0} battles recorded (live results going forward, plus imported lifetime totals when present).`;
  const rows = [
    ["Given damage", t.givenDamage], ["Taken damage", t.takenDamage], ["Enemies defeated", t.enemyDefeated],
    ["No-damage battles", t.noDamageBattles], ["EX burst damage", t.exBurstDamage], ["Class 10-win streaks", t.classTenWinStreaks],
  ];
  $in("#combat-totals tbody").replaceChildren(...rows.map(([n, v]) => el("tr", {}, el("th", { text: n }), el("td", { "data-mo-count": "total-" + n, text: String(v ?? 0) }))));
  const modes = (data && data.modes) || [];
  $in("#combat-modes").replaceChildren(...(modes.length ? modes.map(m => el("tr", {}, el("td", { text: modeName(m.mode) }), el("td", { "data-mo-count": "mode-w-" + m.mode, text: String(m.wins) }), el("td", { "data-mo-count": "mode-l-" + m.mode, text: String(m.losses) }), el("td", { "data-mo-count": "mode-b-" + m.mode, text: String(m.battles) }), el("td", { text: m.winRate + "%" }))) : [el("tr", {}, el("td", { colspan: 5, class: "muted", text: "No mode stats yet." }))]));
  const suits = (data && data.suits) || [];
  $in("#combat-suits").replaceChildren(...(suits.length ? suits.map(s => el("tr", {},
    el("td", { text: msName(s.suitId ?? s.id, s.name || s.suitName) }),
    el("td", { text: s.cost == null ? "—" : String(s.cost) }),
    el("td", { text: String(s.battles) }), el("td", { text: String(s.wins) }), el("td", { text: String(s.losses) }),
    el("td", { text: String(s.averageDamage) }), el("td", { text: String(s.averageTaken) }),
    el("td", { text: s.lastPlayedAt ? whenPlayed(s.lastPlayedAt * 1000) : "—" }))) : [el("tr", {}, el("td", { colspan: 8, class: "muted", text: "No suit stats yet." }))]));
};

/// The battle list (with Summary) into host: Match history.
/// [2026-11-23] One card per match instead of a wide table: result strip (Win / Lose), mode, stage, when and length on
/// top; your team against theirs with every player's name, suit and downs; score, burst and damage underneath. Names
/// come from the server (this Client's cards, the imported record, or the room view remembered for online matches);
/// CPU seats say CPU, and a seat nobody named falls back to its pilot number.
const histClock = (sec) => { const n = Number(sec) || 0; return n > 0 ? `${Math.floor(n / 60)}:${String(n % 60).padStart(2, "0")}` : ""; };
const histWhen = (iso) => { try { return new Date(iso).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" }); } catch { return iso || ""; } };
const VS_CPU_MODES = new Set(["cpu", "practice", "stage", "training"]);
function histStage(r) {
  return r.mapStageId && window.exvs2StageChip ? el("div", { class: "hm-stagebar" }, window.exvs2StageChip(r.mapStageId, { banner: true })) : null;
}
function histRoute(r) {
  return !r.mapStageId && r.stageId && VS_CPU_MODES.has(r.mode) ? el("span", { class: "hm-route muted", text: `Stage ${r.stageId}` }) : null;
}
function histPlayer(f, opts) {
  opts = opts || {};
  const cpu = !!(f && f.cpu);
  const named = f && f.name;
  const name = named ? f.name : (f && f.pilotId ? `Pilot #${f.pilotId}` : (opts.fallback || "Player"));
  const suit = msName(f && f.suitId, f && f.suitName);
  const human = !cpu && !(f && f.hidden) && named;
  // suit + pilot pictures from the image API (name tile when the picture isn't there); CPU / unknown suit: a plain tile
  const pic = window.exvs2SuitPics && f && f.suitId ? window.exvs2SuitPics(f.suitId, f.suitName, { compact: true, showName: false }) : el("span", { class: "hm-nopic", "aria-hidden": "true", text: cpu ? "CPU" : "?" });
  const first = !!(f && f.firstDrop);
  const dropped = !!(f && f.dropped);
  return el("li", { class: "hm-p" + (cpu ? " cpu" : "") + (opts.self ? " self" : "") + (named ? "" : " unnamed") + (dropped ? " dropped" : "") + (first ? " first-drop" : ""), title: first ? "Disconnected first" : (named ? null : "No name stored for this seat; showing its pilot number.") },
    pic,
    el("span", { class: "hm-pwho" },
      el("b", { class: "hm-pname", "data-no-i18n": named && !cpu ? "" : null, "data-profile": human ? f.name : null,
        "data-ppilot": human && f && /^[1-9][0-9]{0,9}$/.test(String(f.pilotId || "")) ? String(f.pilotId) : null, text: name }),
      opts.self ? el("span", { class: "pill hm-you", text: "This card" }) : null,
      dropped ? el("span", { class: "pill bad", title: "Disconnected or failed to load, so the match ended early.", text: "Dropped out" }) : null,
      el("span", { class: "hm-psuit muted", text: suit + (f && f.downed ? ` · −${f.downed}` : "") })));
}
window.exvs2FillMatchHistory = (host, data) => {
  if (!host) return;
  ensureCardplayCss();
  const section = (id, title, cap, html) => cardplaySection(host, id, title, cap, html);
  const $in = (sel) => host.querySelector(sel) || document.querySelector(sel);
  section("battle-history", "Battle history", "History", `
    <p class="muted" id="history-sum"></p>
    <div class="hm-list" id="history-rows"></div>`);
  const hist = (data && data.history) || [];
  // [2026-12-17 failed matches] rooms that never became a match (data.failed, from /api/card/history/failed) are listed in
  // time order with the played ones; data.onlyFailed shows only those
  const failed = (data && data.failed) || [];
  const onlyFailed = !!(data && data.onlyFailed);
  $in("#history-sum").textContent = onlyFailed
    ? (failed.length ? `${failed.length} failed match(es).` : "No failed matches.")
    : (data && data.historyTotal ? `Showing ${hist.length} of ${data.historyTotal}.` : "No battles recorded yet.") + (failed.length && !onlyFailed ? ` Plus ${failed.length} failed match(es).` : "");
  const card = (r) => {
    const res = r.win == null ? "none" : (r.win ? "win" : "lose");
    const self = { ...(r.self || {}), name: (data && data.cardName) || (r.self && r.self.name) || "", suitId: r.suitId, suitName: r.suitName };
    const mine = [histPlayer(self, { self: true }), r.teammate ? histPlayer(r.teammate, { fallback: "Teammate" }) : null];
    const foes = (r.opponents || []).map(o => histPlayer(o, { fallback: "Opponent" }));
    if (!foes.length && VS_CPU_MODES.has(r.mode)) foes.push(histPlayer({ cpu: true, name: "CPU" }));
    const len = histClock(r.elapsedSeconds);
    const facts = [
      ["Score", String(r.score ?? 0)],
      ["Burst", playBurst(r.burstType)],
      r.givenDamage || r.takenDamage ? ["Damage", `${r.givenDamage || 0} given · ${r.takenDamage || 0} taken`] : null,
    ].filter(Boolean);
    const firstFighter = [self, r.teammate, ...(r.opponents || [])].find(x => x && x.firstDrop && !x.cpu);
    const cancelled = !!(r.ended === "drop" || firstFighter || [self, r.teammate, ...(r.opponents || [])].some(x => x && x.dropped));
    const cancelName = firstFighter ? (firstFighter.hidden ? "Hidden player" : (firstFighter.name || "Player")) : null;
    return el("article", { class: "hm " + res + (cancelled ? " cancelled" : ""), id: r.resultId ? "r" + r.resultId : null },
      el("header", { class: "hm-head" },
        el("span", { class: "hm-res", text: res === "win" ? "WIN" : res === "lose" ? "LOSE" : "—" }),
        el("span", { class: "hm-mode", text: modeName(r.mode) }),
        // [2026-12-06 room data] a rematch / return match in the same room
        r.rematch ? el("span", { class: "pill", title: r.revenge > 1 ? `Rematch ${r.revenge} in the same room` : "Rematch in the same room", text: "Rematch" }) : null,
        // [2026-11-24] CPU / practice / stage-mode rows keep their route stage number here (their stageId isn't a map);
        // a versus row's battle stage sits in the middle, between the two teams
        histRoute(r),
        len ? el("span", { class: "hm-len muted", title: "Battle length", text: len }) : null,
        el("time", { class: "hm-when", datetime: r.playedAt || null, text: histWhen(r.playedAt) })),
      cancelled ? el("p", { class: "banner bad", text: cancelName ? `Match cancelled: ${cancelName} disconnected.` : "Match cancelled: a player dropped out." }) : null,
      el("div", { class: "hm-vs" },
        el("div", { class: "hm-team mine", "aria-label": "Team" }, el("h4", { text: "Team" }), el("ul", { class: "plain" }, ...mine)),
        el("div", { class: "hm-vsmark", "aria-hidden": "true", text: "VS" }),
        el("div", { class: "hm-team theirs", "aria-label": "Opponents" }, el("h4", { text: "Opponents" }),
          foes.length ? el("ul", { class: "plain" }, ...foes) : el("p", { class: "muted hm-nofoes", text: "Not recorded" }))),
      // [2026-11-24] the battle stage under the VS, like the game's VS loading screen
      histStage(r),
      el("footer", { class: "hm-foot" },
        ...facts.map(([k, v]) => el("span", { class: "hm-fact" }, el("span", { class: "muted", text: k }), el("b", { text: v }))),
        !r.online ? null : el("span", { class: "hm-net" },
          el("button", { type: "button", class: "small", text: "Summary", title: r.hasNet ? "Post-match summary: battle stats and network" : "Post-match summary: battle stats (this match has no network data)", onclick: () => window.exvs2OpenNetSummary(r.resultId, `Post-match summary · ${whenPlayed(r.playedAt)}`) }),
          r.hasNet ? null : el("span", { class: "muted hist-nonet", text: "no network data" })),
        // [2026-12-06 room data] the replay a cab saved for this match (best guess by time and suit)
        r.replay ? el("a", { class: "small hm-replay", href: `/api/replays/download?folder=${encodeURIComponent(r.replay.folder)}&file=${encodeURIComponent(r.replay.file)}`, title: "Download the replay a cab saved for this match", text: "Replay" }) : null));
  };
  const failCard = (f) => {
    const notStarted = f.kind === "notstarted";
    const names = (list, fallback) => list && list.length ? el("ul", { class: "plain" }, ...list.map((n, i) => el("li", { class: "hm-p" + (i === 0 && fallback === "Team" ? " self" : "") }, el("span", { class: "hm-nopic", "aria-hidden": "true" }), el("span", { class: "hm-pwho" }, el("b", { class: "hm-pname", "data-no-i18n": "", text: n }))))) : el("p", { class: "muted hm-nofoes", text: "Not recorded" });
    return el("article", { class: "hm fail " + (notStarted ? "notstarted" : "cancelled") },
      el("header", { class: "hm-head" },
        el("span", { class: "hm-res", text: notStarted ? "DIDN'T START" : "CANCELLED" }),
        el("span", { class: "hm-mode", text: f.mode || "Online" }),
        f.server ? el("span", { class: "muted", translate: "no", text: f.server }) : null,
        el("time", { class: "hm-when", datetime: f.playedAt || null, text: histWhen(f.playedAt) })),
      el("p", { class: "banner " + (notStarted ? "warn" : "bad") + " hm-failwhy", text: f.reason || (notStarted ? "Match didn't start." : "Match cancelled.") }),
      el("div", { class: "hm-vs" },
        el("div", { class: "hm-team mine", "aria-label": "Team" }, el("h4", { text: "Team" }), names(f.team, "Team")),
        el("div", { class: "hm-vsmark", "aria-hidden": "true", text: "VS" }),
        el("div", { class: "hm-team theirs", "aria-label": "Opponents" }, el("h4", { text: "Opponents" }), names(f.opponents, "Opponents"))));
  };
  const when = x => { const t = Date.parse(x || ""); return Number.isFinite(t) ? t : 0; };
  const items = [...(onlyFailed ? [] : hist.map(r => ({ at: when(r.playedAt), make: () => card(r) }))), ...failed.map(f => ({ at: when(f.playedAt), make: () => failCard(f) }))];
  if (failed.length) items.sort((a, b) => b.at - a.at);
  $in("#history-rows").replaceChildren(...(items.length ? items.map(x => x.make()) : [el("p", { class: "muted", text: onlyFailed ? "No failed matches." : "No battle history yet." })]));
};

window.exvs2CardPlay = async () => {
  // My card: CPU triad stays here. Combat stats live on /stats (Combat tab); the full battle list on /history.
  const host = $("#triad-host") || $("#mine") || $("main");
  if (!host) return;
  ensureCardplayCss();
  const vsPanel = (title, inner) => `
    <h3 class="oe-vstitle">${title}</h3>
    <div class="oe-vscontent">${inner}</div>`;
  const field = (label, id, attrs) =>
    `<div class="oe-field"><span class="oe-legend">${label}</span><input id="${id}" ${attrs}></div>`;
  if (!document.getElementById("triad-play")) {
    const n = document.createElement("section");
    n.id = "triad-play";
    n.className = "oe oe-play cardplay-section";
    n.innerHTML = `<div class="oe-vspage"><div class="oe-vscap">Triad</div><div class="oe-vspanel">${vsPanel("CPU triad", `
    <form id="triad-form">
      <div class="oe-fields">
        ${field("Partner name", "triad-name", "maxlength=\"12\" autocomplete=\"off\"")}
        ${field("Suit id", "triad-suit", "type=\"number\" min=\"0\" max=\"9999\"")}
        <div class="oe-field"><span class="oe-legend">Burst</span><select id="triad-burst"><option value="0">Extend</option><option value="1">Fighting</option><option value="2">Shooting</option></select></div>
        ${field("CPU level", "triad-cpu", "type=\"number\" min=\"0\" max=\"10\"")}
        ${field("Armor", "triad-armor", "type=\"number\" min=\"0\" max=\"100\"")}
        ${field("Skill 1", "triad-sk1", "type=\"number\" min=\"0\"")}
        ${field("Skill 2", "triad-sk2", "type=\"number\" min=\"0\"")}
      </div>
      <button type="submit" class="oe-decide">Save partner</button>
    </form>
    <h4>Course scores</h4>
    <div class="scrollx"><table class="tbl"><thead><tr><th>Course</th><th>Clear time</th><th>High score</th><th>Wanted defeated</th><th>Target defeated</th></tr></thead><tbody id="triad-courses"></tbody></table></div>
    <p class="muted">Course scores are updated from CPU / triad results and imported old-server data. They cannot be edited here.</p>`)}</div></div>`;
    if (host.id === "triad-host") host.appendChild(n);
    else {
      const recent = document.getElementById("recent");
      if (recent && recent.parentNode) recent.parentNode.insertBefore(n, recent.nextSibling);
      else host.appendChild(n);
    }
  }
  const fillTriad = (t) => {
    const p = (t && t.partner) || {};
    $("#triad-name").value = p.name || "";
    $("#triad-suit").value = p.suitId || 0;
    // [2026-11-22] a burst number the game data has but this list doesn't (older imports) stays selectable as it is
    const bs = $("#triad-burst"), bv = String(p.burstType || 0);
    if (![...bs.options].some(o => o.value === bv)) bs.append(el("option", { value: bv, text: playBurst(+bv) }));
    bs.value = bv;
    $("#triad-cpu").value = p.cpuLevel || 0;
    $("#triad-armor").value = p.armor || 0;
    $("#triad-sk1").value = p.skill1 || 0;
    $("#triad-sk2").value = p.skill2 || 0;
    const courses = (t && t.courses) || [];
    $("#triad-courses").replaceChildren(...(courses.length ? courses.map(c => el("tr", {},
      el("td", { text: String(c.courseId) }),
      el("td", { text: c.clearTime ? String(c.clearTime) : "—" }),
      el("td", { text: String(c.highScore || 0) }),
      el("td", { text: String(c.wantedDefeated || 0) }),
      el("td", { text: String(c.targetDefeated || 0) }))) : [el("tr", {}, el("td", { colspan: 5, class: "muted", text: "No course scores yet." }))]));
  };
  try { fillTriad(await api("/api/card/triad")); } catch { }

  const form = $("#triad-form");
  if (form && !form.dataset.bound) {
    form.dataset.bound = "1";
    form.addEventListener("submit", ev => {
      ev.preventDefault();
      busy(ev.submitter, async () => {
        const body = {
          name: $("#triad-name").value,
          suitId: +$("#triad-suit").value || 0,
          burstType: +$("#triad-burst").value || 0,
          cpuLevel: +$("#triad-cpu").value || 0,
          armor: +$("#triad-armor").value || 0,
          skill1: +$("#triad-sk1").value || 0,
          skill2: +$("#triad-sk2").value || 0,
        };
        fillTriad(await api("/api/card/triad/partner", body));
        banner("Triad partner saved.");
      });
    });
  }
};
