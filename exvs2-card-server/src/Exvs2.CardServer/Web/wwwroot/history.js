"use strict";
// [2026-11-20] Match history page: pick a card, show the full battle list (with post-match Summary).
// [2026-11-22] Combat totals moved to Stats (Combat tab). Same date / "My matches" filters as Replays (matchfilter.js).
// [2026-11-24] Four team/opponent name boxes (Teammate 1, Teammate 2, Opponent 1, Opponent 2). The Client searches
// the full history (not only the newest 200) and returns the newest matching page; Team 1 is this card and its
// teammate, Opponents are the other seats. Each box suggests players who appear in matches that already fit the
// other boxes, the date range and My matches. A name already in another box is hidden from the list.
(() => {
  const when = (iso) => { try { return iso ? new Date(iso).toLocaleString() : ""; } catch { return iso || ""; } };
  const MF = window.exvs2MatchFilter;
  const filt = { from: "", to: "", mine: false, stage: "", mode: "", rematch: "" };
  const search = { you: { name: "", exact: false, suit: "" }, teammate: { name: "", exact: false, suit: "" }, opponent1: { name: "", exact: false, suit: "" }, opponent2: { name: "", exact: false, suit: "" } };
  let last = null, you = null, timer = 0;
  // [2026-12-17 failed matches] "Only failed matches", remembered in this browser
  const FAIL_KEY = "exvs2.history.onlyFailed";
  const onlyFailed = () => { try { return localStorage.getItem(FAIL_KEY) === "1"; } catch { return false; } };
  function failToggle() {
    const box = el("input", { type: "checkbox", id: "histonlyfailed" });
    box.checked = onlyFailed();
    box.addEventListener("change", () => { try { localStorage.setItem(FAIL_KEY, box.checked ? "1" : "0"); } catch { } if (last) { last.onlyFailed = box.checked; render(); } });
    return el("label", { class: "check hist-onlyfailed", title: "Matches that didn't start or were cancelled" }, box, " Only failed matches");
  }
  const filtering = () => !!(filt.from || filt.to || filt.mine || filt.stage || filt.mode || filt.rematch || ["you", "teammate", "opponent1", "opponent2"].some(k => search[k].name || search[k].suit));
  function render() {
    const data = last, body = $("#histbody"); if (!data) return;
    body.replaceChildren();
    window.exvs2FillMatchHistory(body, data);
    const sum = $("#history-sum"); if (!sum) return;
    const shown = (data.history || []).length;
    const total = data.historyTotal || shown;
    const matched = data.historyMatched ?? shown;
    if (!total || data.onlyFailed) return;
    if (filtering()) {
      sum.textContent = shown < matched
        ? `Showing the newest ${shown} of ${matched} matching battle(s) (${total} in all).`
        : `${matched} of ${total} battle(s) match.`;
    }
  }
  const lists = { you: [], teammate: [], opponent1: [], opponent2: [] };
  const suitLists = { you: [], teammate: [], opponent1: [], opponent2: [] };
  let bar = null;
  function applyLists(data) {
    const team = data.teamPlayers || [];
    const foes = data.opponentPlayers || [];
    lists.you = data.suggestYou || team;
    lists.teammate = data.suggestTeammate || team;
    lists.opponent1 = data.suggestOpponent1 || foes;
    lists.opponent2 = data.suggestOpponent2 || foes;
    suitLists.you = data.suitYou || []; suitLists.teammate = data.suitTeammate || [];
    suitLists.opponent1 = data.suitOpponent1 || []; suitLists.opponent2 = data.suitOpponent2 || [];
    // [2026-11-28] Stage / Game mode lists: only the values in this card's history
    bar?.setOptions((data.stages || []).map(s => s.id), (data.gameModes || []).map(m => m.mode));
    $("#histsearch")?.querySelector(".rteam-search")?.refreshLists?.();
  }
  function filterUi(data) {
    if (!MF) return;
    const box = $("#histfilter"); box.hidden = !((data.historyTotal || (data.history || []).length || (data.failed || []).length));
    applyLists(data);
    const redraw = (ev) => {
      if (ev && ev.clear) { filt.stage = ""; filt.mode = ""; filt.rematch = ""; filterUi(last || data); fetchNow(); return; }
      schedule();
    };
    $("#histdates").replaceChildren(MF.dateBar(filt, fetchNow, { mineTitle: "Battles your signed-in card was in (as this card, its teammate or an opponent)." }));
    bar = MF.stageModeBar(filt, { stage: id => (window.exvs2StageName && window.exvs2StageName(id)) || "Stage #" + id, mode: m => (window.exvs2ModeName ? window.exvs2ModeName(m) : m) }, fetchNow);
    bar.setOptions((data.stages || []).map(s => s.id), (data.gameModes || []).map(m => m.mode));
    // [2026-12-06 room data] Rematch filter
    const rsel = el("select", { "aria-label": "Rematches", title: "Rematches are matches played again in the same room." },
      el("option", { value: "", text: "All matches" }), el("option", { value: "only", text: "Rematches only" }), el("option", { value: "first", text: "First matches only" }));
    rsel.value = filt.rematch || "";
    rsel.onchange = () => { filt.rematch = rsel.value; fetchNow(); };
    const rbox = el("label", { class: "hist-rematch" }, "Rematches ", rsel);
    $("#histsearch").replaceChildren(bar, rbox, failToggle(), MF.teamSearch(search, lists.you, lists.opponent1, redraw, {
      suggest: k => lists[k] || [],
      suits: k => suitLists[k] || [],
      hint: "Type a name (or a player number shown as Pilot #…), or open a box to see players who appear in matches with the other boxes' picks. Empty boxes are ignored. Both Team 1 boxes have to be on this card's team (in either seat), and both opponent boxes have to be on the other team (in either seat). The same player can't be in two boxes.",
    }));
  }

  function params(cardId) {
    const q = new URLSearchParams();
    if (cardId) q.set("cardId", cardId);
    q.set("limit", "200");
    if (filt.from) q.set("from", filt.from);
    if (filt.to) q.set("to", filt.to);
    if (filt.mine) q.set("mine", "true");
    if (filt.stage) q.set("stage", filt.stage);
    if (filt.mode) q.set("mode", filt.mode);
    if (filt.rematch) q.set("rematch", filt.rematch);
    const put = (key, s) => { if (s.name) { q.set(key, s.name); if (s.exact) q.set(key + "Exact", "true"); } if (s.suit) q.set(key + "Suit", s.suit); };
    put("you", search.you); put("teammate", search.teammate); put("opponent1", search.opponent1); put("opponent2", search.opponent2);
    return q;
  }
  function schedule() {
    clearTimeout(timer);
    timer = setTimeout(fetchNow, 200);
  }
  function fetchNow() { clearTimeout(timer); draw($("#histcard")?.value, { keepUi: true }); }

  async function draw(cardId, opts) {
    const keep = !!(opts && opts.keepUi);
    const msg = $("#histmsg"), body = $("#histbody"), sel = $("#histcard");
    msg.hidden = true;
    if (!keep) body.replaceChildren(el("p", { class: "muted mo-loading", text: "Loading…" }));
    try {
      // [2026-12-17 failed matches] failed rooms come from the Client's room memory; the player / suit / stage / mode / rematch
      // filters don't apply to them, so they're left out while one of those is set (the date range still applies)
      const fq = new URLSearchParams(); if (cardId) fq.set("cardId", cardId); if (filt.from) fq.set("from", filt.from); if (filt.to) fq.set("to", filt.to);
      const wantFailed = onlyFailed() || !(filt.mine || filt.stage || filt.mode || filt.rematch || ["you", "teammate", "opponent1", "opponent2"].some(k => search[k].name || search[k].suit));
      const failedP = wantFailed ? api("/api/card/history/failed?" + fq.toString()).catch(() => null) : Promise.resolve(null);
      const data = await api("/api/card/combat?" + params(cardId).toString());
      const fr = await failedP;
      data.failed = fr && Array.isArray(fr.failed) ? fr.failed : [];
      data.onlyFailed = onlyFailed();
      if (sel && data.cardId && String(sel.value) !== String(data.cardId)) sel.value = String(data.cardId);
      if (!keep) body.replaceChildren();
      await Promise.all([window.exvs2LoadSuitNames?.(), window.exvs2LoadStageNames?.()]);
      last = data;
      applyLists(data);
      if (!keep) filterUi(data);
      render();
      // [2026-11-22] /history?card=N#r<resultId> (from Replays): scroll to that battle and mark it
      const m = /^#r(\d+)$/.exec(location.hash || "");
      const tr = m && document.getElementById("r" + m[1]);   // one match card
      if (tr) { tr.classList.add("hl"); tr.scrollIntoView({ block: "center" }); }
      else if (m && !keep) { msg.hidden = false; msg.textContent = "That battle isn't in the newest 200 shown here."; }
    } catch (e) {
      if (!keep) body.replaceChildren();
      msg.hidden = false;
      msg.textContent = e.status === 401 ? "Sign in with your card on My card (or open this page on the Client PC) to see match history." : (e.message || String(e));
    }
  }

  async function start() {
    const sel = $("#histcard");
    let cards = [];
    try {
      const r = await api("/api/card/history/cards");
      you = r.you; cards = r.cards || [];
    } catch (e) {
      $("#histmsg").hidden = false;
      $("#histmsg").textContent = e.status === 401 ? "Sign in with your card on My card (or open this page on the Client PC) to see match history." : (e.message || String(e));
      $("#histpick").hidden = true;
      return;
    }
    const want = new URLSearchParams(location.search).get("card") || (you ? String(you) : (cards[0] && String(cards[0].id)) || "");
    sel.replaceChildren(...cards.map(c => el("option", { value: String(c.id), text: c.name + (c.id === you ? " (you)" : "") + (c.lastPlayedAt ? " · " + when(c.lastPlayedAt) : "") })));
    if (want && [...sel.options].some(o => o.value === want)) sel.value = want;
    $("#histpick").hidden = cards.length <= 1;
    if (!sel.dataset.bound) {
      sel.dataset.bound = "1";
      sel.addEventListener("change", () => {
        const id = sel.value;
        const u = new URL(location.href);
        if (id) u.searchParams.set("card", id); else u.searchParams.delete("card");
        history.replaceState(null, "", u);
        draw(id);
      });
    }
    if (cards.length === 0) { $("#histbody").replaceChildren(el("p", { class: "muted", text: "No cards on this Client yet." })); return; }
    await draw(sel.value);
  }

  document.addEventListener("DOMContentLoaded", () => { start().catch(e => { $("#histmsg").hidden = false; $("#histmsg").textContent = e.message || String(e); }); });
})();
