"use strict";
// [2026-11-19] Stats page: suit / burst usage and leaderboards. Read-only.
(() => {
  if (document.body?.dataset.page !== "stats") return;
  const BURST = { 0: "Extend", 1: "Fighting", 2: "Shooting" };
  const empty = (n, t) => el("tr", {}, el("td", { colspan: n, class: "muted", text: t }));
  const who = r => el("td", { class: r.mine ? "on" : (r.hidden ? "muted" : ""), "data-profile": r.hidden ? null : r.name, text: r.name + (r.mine ? " (you)" : "") });
  let scope = "server";
  const usage = async () => {
    let d;
    try { d = await api("/api/stats/usage?scope=" + scope); }
    catch (e) { const m = $("#statsmsg"); m.hidden = false; m.textContent = e.message || "Sign in with your card on My card to see stats."; return; }
    await window.exvs2LoadSuitNames?.();
    const name = s => (window.exvs2SuitDisplay ? window.exvs2SuitDisplay(s.id ?? s.suitId, s.name) : s.name);
    $("#scopemine").hidden = !d.signedIn;
    $("#scopeserver").className = scope === "server" ? "" : "ghost"; $("#scopemine").className = scope === "mine" ? "" : "ghost";
    // [2026-11-22] two text nodes: each matches its own translated pattern (one joined string matched neither)
    $("#usagesum").replaceChildren(" ", el("span", { "data-mo-count": "usage-battles-" + scope, text: `${d.battles} online battle(s) played here` }), scope === "server" ? el("span", { "data-mo-count": "usage-cards", text: ` · ${d.cards} card(s)` }) : "");
    $("#suitrows").replaceChildren(...(d.suits.length ? d.suits.map((s, i) => el("tr", {}, el("td", { text: i + 1 }), el("td", { text: name(s) }), el("td", { text: s.battles }), el("td", { text: s.wins }), el("td", { text: s.winRate + "%" })))
      : [empty(5, "No online battles yet.")]));
    $("#burstrows").replaceChildren(...(d.bursts.length ? d.bursts.map(b => el("tr", {}, el("td", { text: BURST[b.id] || ("Burst #" + b.id) }), el("td", { text: b.battles }), el("td", { text: b.wins }), el("td", { text: b.winRate + "%" })))
      : [empty(4, "No online battles yet.")]));
  };
  const boards = async () => {
    let d; try { d = await api("/api/stats/leaderboards"); } catch { return; }
    $("#levelrows").replaceChildren(...(d.level.length ? d.level.map(r => el("tr", {}, el("td", { text: r.rank }), who(r), el("td", { text: r.prestige }), el("td", { text: r.level }), el("td", { text: r.exp }), el("td", { text: r.wins }), el("td", { text: r.losses })))
      : [empty(7, "No cards yet.")]));
    const cls = (rows, id) => $(id).replaceChildren(...(rows.length ? rows.map(r => el("tr", {}, el("td", { text: r.rank }), who(r), el("td", { text: r.rate }))) : [empty(3, "Nobody in the top class yet.")]));
    cls(d.solo, "#solorows"); cls(d.team, "#teamrows");
  };
  $("#scopeserver").addEventListener("click", () => { scope = "server"; usage(); });
  $("#scopemine").addEventListener("click", () => { scope = "mine"; usage(); });
  usage(); boards();
})();

// [2026-11-22] Stats tabs: Combat (first and default; moved here from Match history), Suit usage (Whole server / My card
// and Burst types inside), Player level, Class rate. The choice is kept in the URL hash (#combat, #suits, #level, #class).
(() => {
  const bar = document.getElementById("stattabs"); if (!bar) return;
  const ids = ["profile", "combat", "suits", "level", "class"];   // [2026-12-13 profile tab] Profile is first and the default
  const alias = { profile: "profile", combat: "combat", "combat-stats": "combat", totals: "combat", suits: "suits", suit: "suits", usage: "suits", bursts: "suits", level: "level", "player-level": "level", class: "class", rate: "class", "class-rate": "class" };
  const apply = (id, write) => {
    if (!ids.includes(id)) id = "profile";
    bar.querySelectorAll(".tab").forEach(b => { const on = b.dataset.tab === id; b.classList.toggle("on", on); b.setAttribute("aria-selected", String(on)); });
    document.querySelectorAll("[data-stattab]").forEach(p => { p.hidden = p.dataset.stattab !== id; });
    if (write && location.hash !== "#" + id) history.replaceState(null, "", location.pathname + location.search + "#" + id);
  };
  const fromHash = () => alias[(location.hash || "").replace(/^#/, "").toLowerCase()] || "profile";
  bar.querySelectorAll(".tab").forEach(b => b.addEventListener("click", () => apply(b.dataset.tab, true)));
  window.addEventListener("hashchange", () => apply(fromHash(), false));
  apply(fromHash(), false);
})();

// [2026-11-22] Combat tab: the signed-in card, or (on this PC) any card here, same picker and API as Match history.
// ?card=N picks one, like /history?card=N.
(() => {
  if (document.body?.dataset.page !== "stats" || !document.getElementById("combatbody")) return;
  const when = iso => { try { return iso ? new Date(iso).toLocaleString() : ""; } catch { return iso || ""; } };
  const msg = t => { const m = $("#combatmsg"); m.hidden = !t; m.textContent = t || ""; };
  const SIGN_IN = "Sign in with your card on My card (or open this page on the Client PC) to see combat stats.";
  async function draw(cardId) {
    const body = $("#combatbody"), sel = $("#combatcard");
    msg(""); body.replaceChildren(el("p", { class: "muted mo-loading", text: "Loading…" }));
    try {
      const q = cardId ? `?cardId=${encodeURIComponent(cardId)}&limit=1` : "?limit=1";
      const data = await api("/api/card/combat" + q);
      if (sel && data.cardId && String(sel.value) !== String(data.cardId)) sel.value = String(data.cardId);
      body.replaceChildren();
      await window.exvs2LoadSuitNames?.();
      window.exvs2FillCombatStats?.(body, data);
    } catch (e) { body.replaceChildren(); msg(e.status === 401 ? SIGN_IN : (e.message || String(e))); }
  }
  async function start() {
    const sel = $("#combatcard");
    let you = null, cards = [];
    try { const r = await api("/api/card/history/cards"); you = r.you; cards = r.cards || []; }
    catch (e) { msg(e.status === 401 ? SIGN_IN : (e.message || String(e))); $("#combatpick").hidden = true; return; }
    const want = new URLSearchParams(location.search).get("card") || (you ? String(you) : (cards[0] && String(cards[0].id)) || "");
    sel.replaceChildren(...cards.map(c => el("option", { value: String(c.id), text: c.name + (c.id === you ? " (you)" : "") + (c.lastPlayedAt ? " · " + when(c.lastPlayedAt) : "") })));
    if (want && [...sel.options].some(o => o.value === want)) sel.value = want;
    $("#combatpick").hidden = cards.length <= 1;
    sel.addEventListener("change", () => {
      const u = new URL(location.href);
      if (sel.value) u.searchParams.set("card", sel.value); else u.searchParams.delete("card");
      history.replaceState(null, "", u);
      draw(sel.value);
    });
    if (!cards.length) { $("#combatbody").replaceChildren(el("p", { class: "muted", text: "No cards on this Client yet." })); return; }
    await draw(sel.value);
  }
  const go = () => start().catch(e => msg(e.message || String(e)));
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", go); else go();
})();

// [2026-12-13 profile tab] Stats > Profile tab: the signed-in card's own profile, drawn inline with the shared renderer
// (window.exvs2RenderProfile in app.js), the same view other players see. Without a card sign-in the tab shows one plain line.
(() => {
  if (document.body?.dataset.page !== "stats") return;
  const body = document.getElementById("statsprofilebody");
  if (!body) return;
  (async () => {
    try { await api("/api/card/profile-share"); }
    catch { body.classList.remove("pf", "pfx", "pf-inline"); body.replaceChildren(el("p", { class: "muted", text: "Sign in with your card on My card to see your profile here." })); return; }
    await window.exvs2RenderProfile?.(body, { mine: true });
  })();
})();
