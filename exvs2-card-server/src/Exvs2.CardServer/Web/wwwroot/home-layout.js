"use strict";
// [2026-12-13 Home facelift] Home cards: which are shown, their order and the columns, from Customize. Saved in the Client's
// settings (client.json, POST /api/op/settings { homeLayout }) so the Client's own window and a browser on this PC share it.
// The "split" entry marks where the right column starts. Uses app.js helpers (api, el, banner). Plain JS, textContent only.
window.exvs2HomeLayout = function (grid) {
  const clone = x => JSON.parse(JSON.stringify(x));
  const DEFAULT = {
    columns: "auto",
    cards: [["cabs", 1], ["quick", 1], ["log", 1], ["startup", 0], ["seats", 0], ["split", 1], ["players", 1], ["servers", 1], ["help", 1], ["versions", 0]]
      .map(([id, on]) => ({ id, on: !!on })),
  };
  const NAMES = {
    cabs: ["Cabs", "Play, stop and open each cab"],
    quick: ["Quick actions", "LM, ports and window tools"],
    log: ["Log", "The Client's live log (starts folded)"],
    startup: ["When the Client starts", "Startup options"],
    seats: ["Stand-in LM seats", "For several cabs on one PC"],
    players: ["Players", "Who is online and searching"],
    servers: ["Servers", "Your saved matchmaking servers"],
    help: ["Help and operator", "Export logs, restart the card server"],
    versions: ["Versions", "Client, game and server"],
  };
  const COLS = ["auto", "2", "1"];
  if (!grid) return { set() { } };
  const cards = {};
  grid.querySelectorAll("[data-w]").forEach(n => { cards[n.dataset.w] = n; });
  const cols = [el("div", { class: "h-col" }), el("div", { class: "h-col" })];
  grid.append(...cols);
  grid.dataset.ready = "1";
  let cur = clone(DEFAULT), key = "", saveTimer = 0, editing = false;

  const normalize = x => {
    const out = { columns: COLS.includes(String(x && x.columns)) ? String(x.columns) : "auto", cards: [] };
    const seen = new Set();
    for (const c of (x && Array.isArray(x.cards) ? x.cards : [])) {
      const id = String(c && c.id || "").toLowerCase();
      if (!(id === "split" || NAMES[id]) || seen.has(id)) continue;
      seen.add(id); out.cards.push({ id, on: id === "split" || !!c.on });
    }
    DEFAULT.cards.forEach((d, i) => {
      if (seen.has(d.id)) return;
      let at = 0;
      for (let k = i - 1; k >= 0; k--) { const p = out.cards.findIndex(c => c.id === DEFAULT.cards[k].id); if (p >= 0) { at = p + 1; break; } }
      out.cards.splice(at, 0, { id: d.id, on: d.on }); seen.add(d.id);
    });
    return out;
  };

  const apply = () => {
    const k = JSON.stringify(cur);
    if (k === key) return;
    key = k;
    const one = cur.columns === "1", lists = [[], []];
    let side = 0;
    for (const c of cur.cards) {
      if (c.id === "split") { if (!one) side = 1; continue; }
      const n = cards[c.id]; if (!n) continue;
      if (c.on) n.removeAttribute("data-off"); else n.setAttribute("data-off", "");
      lists[side].push(n);
    }
    const shows = l => l.some(n => !n.hasAttribute("data-off"));
    let eff = cur.columns;
    if (!one && (!shows(lists[0]) || !shows(lists[1]))) { lists[0] = lists[0].concat(lists[1]); lists[1] = []; eff = "1"; }
    cols.forEach((col, i) => {
      // move only what moved, so focus and scroll inside cards that stay put are kept
      const want = lists[i];
      if (col.children.length === want.length && want.every((n, j) => col.children[j] === n)) return;
      col.replaceChildren(...want);
    });
    grid.dataset.cols = eff;
  };
  const save = () => {
    clearTimeout(saveTimer);
    saveTimer = setTimeout(() => { api("/api/op/settings", { homeLayout: cur }).catch(e => banner(e.message, "bad")); }, 300);
  };
  const changed = () => { apply(); paint(); save(); };

  // ---- Customize drawer ----
  const box = document.getElementById("h-cust"), dim = document.getElementById("h-cust-dim"), list = document.getElementById("h-cust-list");
  let dragId = null;
  const move = (id, to) => {
    const from = cur.cards.findIndex(c => c.id === id);
    if (from < 0 || to < 0 || to >= cur.cards.length || to === from) return;
    const [c] = cur.cards.splice(from, 1); cur.cards.splice(to, 0, c); changed();
  };
  const paint = () => {
    if (!box || box.hidden) return;
    box.querySelectorAll("#h-cust-cols [data-cols]").forEach(b => { const on = b.dataset.cols === cur.columns; b.classList.toggle("on", on); b.setAttribute("aria-checked", on ? "true" : "false"); });
    const one = cur.columns === "1", last = cur.cards.length - 1;
    list.replaceChildren(...cur.cards.map((c, i) => {
      const up = el("button", { type: "button", class: "ghost h-arrow", "aria-label": "Move up", title: "Move up", disabled: i === 0, text: "▲", onclick: () => move(c.id, i - 1) });
      const down = el("button", { type: "button", class: "ghost h-arrow", "aria-label": "Move down", title: "Move down", disabled: i === last, text: "▼", onclick: () => move(c.id, i + 1) });
      const grip = el("span", { class: "h-grip", "aria-hidden": "true", text: "⋮⋮" });
      let li;
      if (c.id === "split") {
        li = el("li", { class: "h-cust-split" + (one ? " dim" : ""), draggable: "true", "data-id": c.id }, grip,
          el("span", { class: "h-cust-tx" }, el("b", { text: "Right column starts here" }), el("small", { text: one ? "Not used with 1 column" : "Cards below this line go on the right" })),
          el("span", { class: "h-arrows" }, up, down));
      } else {
        const [name, desc] = NAMES[c.id];
        const sw = el("input", { type: "checkbox", role: "switch", class: "h-switch", "aria-label": "Show " + name, checked: c.on });
        sw.addEventListener("change", () => { c.on = sw.checked; changed(); });
        li = el("li", { class: c.on ? "" : "off", draggable: "true", "data-id": c.id }, grip,
          el("span", { class: "h-cust-tx" }, el("b", { text: name }), el("small", { text: desc })), el("span", { class: "h-arrows" }, up, down), sw);
      }
      li.addEventListener("dragstart", e => { dragId = c.id; li.classList.add("dragging"); try { e.dataTransfer.effectAllowed = "move"; e.dataTransfer.setData("text/plain", c.id); } catch { } });
      li.addEventListener("dragend", () => { dragId = null; li.classList.remove("dragging"); });
      li.addEventListener("dragover", e => { if (dragId && dragId !== c.id) e.preventDefault(); });
      li.addEventListener("drop", e => {
        e.preventDefault(); if (!dragId || dragId === c.id) return;
        const r = li.getBoundingClientRect(), after = e.clientY > r.top + r.height / 2;
        const from = cur.cards.findIndex(x => x.id === dragId);
        let to = cur.cards.findIndex(x => x.id === c.id) + (after ? 1 : 0);
        if (from < to) to--;
        move(dragId, to);
      });
      return li;
    }));
  };
  const open = () => { if (!box) return; editing = true; box.hidden = false; dim.hidden = false; paint(); box.querySelector("#h-cust-done").focus(); };
  const close = () => { if (!box || box.hidden) return; editing = false; box.hidden = true; dim.hidden = true; const b = document.getElementById("h-customize"); if (b) b.focus(); };
  if (box) {
    document.getElementById("h-customize")?.addEventListener("click", () => box.hidden ? open() : close());
    document.getElementById("h-cust-x").addEventListener("click", close);
    document.getElementById("h-cust-done").addEventListener("click", close);
    dim.addEventListener("click", close);
    document.addEventListener("keydown", e => { if (e.key === "Escape" && !box.hidden) close(); });
    box.querySelectorAll("#h-cust-cols [data-cols]").forEach(b => b.addEventListener("click", () => { cur.columns = b.dataset.cols; changed(); }));
    document.getElementById("h-cust-reset").addEventListener("click", () => { cur = clone(DEFAULT); changed(); });
  }

  apply();
  // set(): the layout from GET /api/op/client/home. Ignored while Customize is open (the open drawer is the newest copy).
  return { set(x) { if (editing) return; cur = normalize(x); apply(); }, get: () => clone(cur), DEFAULT: clone(DEFAULT) };
};
