"use strict";
// [2026-12-13 Home facelift] Home cards: which are shown, their order and the columns, from Customize. Saved in the Client's
// settings (client.json, POST /api/op/settings { homeLayout }) so the Client's own window and a browser on this PC share it.
// The "split" entry marks where the right column starts. Uses app.js helpers (api, el, banner). Plain JS, textContent only.
// [2026-12-13 Home layout] In Customize every card shows a handle bar (grip, name, Hide): drag the grip (mouse, pen or touch)
// or focus it and use the arrow keys to move the card, also between the two columns. Outside Customize the bars are hidden and
// nothing can be dragged. The Customize bar also has Columns, "Show or hide cards" and Reset layout.
(function () {
const SPLIT = "split";
// Where a card goes: out of the list, then in before beforeId, else at the end of column col (0 = left, ends at the split;
// 1 = right, ends at the list's end; one column = the list's end). Pure, so it can be tested without a page.
function place(list, id, col, beforeId, one) {
  const from = list.findIndex(c => c.id === id);
  if (from < 0 || id === SPLIT) return list.slice();
  const out = list.slice(); const [c] = out.splice(from, 1);
  let at = beforeId ? out.findIndex(x => x.id === beforeId) : -1;
  if (at < 0) { const s = out.findIndex(x => x.id === SPLIT); at = (one || col === 1 || s < 0) ? out.length : s; }
  out.splice(at, 0, c);
  return out;
}

const factory = function (grid) {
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
  let cur = clone(DEFAULT), key = "", saveTimer = 0, editing = false, focusId = "";
  const box = document.getElementById("h-cust"), list = document.getElementById("h-cust-list"), more = document.getElementById("h-cust-more"), live = document.getElementById("h-cust-live");
  const say = t => { if (live) live.textContent = t; };

  const normalize = x => {
    const out = { columns: COLS.includes(String(x && x.columns)) ? String(x.columns) : "auto", cards: [] };
    const seen = new Set();
    for (const c of (x && Array.isArray(x.cards) ? x.cards : [])) {
      const id = String(c && c.id || "").toLowerCase();
      if (!(id === SPLIT || NAMES[id]) || seen.has(id)) continue;
      seen.add(id); out.cards.push({ id, on: id === SPLIT || !!c.on });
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
    const k = JSON.stringify([cur, editing]);
    if (k === key) return;
    key = k;
    const one = cur.columns === "1", lists = [[], []];
    let side = 0;
    for (const c of cur.cards) {
      if (c.id === SPLIT) { if (!one) side = 1; continue; }
      const n = cards[c.id]; if (!n) continue;
      if (c.on) n.removeAttribute("data-off"); else n.setAttribute("data-off", "");
      lists[side].push(n);
    }
    const shows = l => l.some(n => !n.hasAttribute("data-off"));
    let eff = cur.columns;
    // a side with nothing to show folds into one column, except while arranging (then both sides stay as drop places)
    if (!one && !editing && (!shows(lists[0]) || !shows(lists[1]))) { lists[0] = lists[0].concat(lists[1]); lists[1] = []; eff = "1"; }
    cols.forEach((col, i) => {
      // move only what moved, so focus and scroll inside cards that stay put are kept
      const want = lists[i];
      if (col.children.length === want.length && want.every((n, j) => col.children[j] === n)) return;
      col.replaceChildren(...want);
    });
    grid.dataset.cols = eff;
    grid.classList.toggle("h-editing", editing);
    if (focusId && handles[focusId]) { const g = handles[focusId].grab; focusId = ""; if (g.focus) g.focus(); }
  };
  const save = () => {
    clearTimeout(saveTimer);
    saveTimer = setTimeout(() => { api("/api/op/settings", { homeLayout: cur }).catch(e => banner(e.message, "bad")); }, 300);
  };
  const changed = () => { apply(); paint(); save(); };
  const one = () => cur.columns === "1";
  const shown = n => !n.hasAttribute("data-off") && !n.hidden;
  const visible = () => cols.map(col => Array.from(col.children).filter(n => n.dataset && n.dataset.w && shown(n)).map(n => n.dataset.w));

  // Put a card in a column (before another card, or at the end). The one place a card's spot changes.
  const moveTo = (id, col, beforeId) => {
    const next = place(cur.cards, id, col, beforeId, one());
    if (next.every((c, i) => c.id === cur.cards[i].id)) return false;
    cur.cards = next; changed(); return true;
  };
  const reset = () => { cur = clone(DEFAULT); changed(); say("Layout reset."); };
  // keyboard: Up / Down inside a column, Left / Right to the other column (at the same height)
  const nudge = (id, dir) => {
    const v = visible(), col = v[0].includes(id) ? 0 : v[1].includes(id) ? 1 : -1;
    if (col < 0) return;
    const l = v[col], i = l.indexOf(id), name = NAMES[id][0];
    let ok = false;
    focusId = id;   // a moved card is re-parented, which drops focus: apply() gives it back to the handle
    if (dir === "up") ok = i > 0 && moveTo(id, col, l[i - 1]);
    else if (dir === "down") ok = i < l.length - 1 && moveTo(id, col, l[i + 2] || null);
    else if (!one()) { const t = 1 - col; if ((dir === "left" && col === 1) || (dir === "right" && col === 0)) ok = moveTo(id, t, v[t][Math.min(i, v[t].length)] || null); }
    focusId = "";
    if (!ok) { say(name + " can't move that way."); return; }
    const nv = visible(), c2 = nv[0].includes(id) ? 0 : 1, at = nv[c2].indexOf(id) + 1;
    say(name + " moved to " + (one() ? "" : (c2 ? "the right column, " : "the left column, ")) + "position " + at + " of " + nv[c2].length + ".");
  };

  // ---- a handle bar on every card (shown only while customizing) ----
  const handles = {};
  Object.keys(cards).forEach(id => {
    const name = NAMES[id] ? NAMES[id][0] : id;
    const grab = el("button", { type: "button", class: "h-grab", title: "Drag to move, or use the arrow keys", "aria-label": "Move " + name + ". Drag it, or use the arrow keys.", text: "⋮⋮" });
    const hide = el("button", { type: "button", class: "ghost h-hide", title: "Hide this card (bring it back under Show or hide cards)", "aria-label": "Hide " + name, text: "Hide", onclick: () => {
      const c = cur.cards.find(x => x.id === id); if (!c) return; c.on = false; changed();
      if (more) more.open = true;
      say(name + " is hidden. Show it again under Show or hide cards.");
    } });
    const bar = el("div", { class: "h-handle", "data-h": id }, grab, el("span", { class: "h-hname", text: name }), hide);
    grab.addEventListener("keydown", e => {
      const d = { ArrowUp: "up", ArrowDown: "down", ArrowLeft: "left", ArrowRight: "right" }[e.key];
      if (!d || !editing) return;
      e.preventDefault(); nudge(id, d);
    });
    cards[id].prepend(bar);
    handles[id] = { bar, grab };
  });

  // ---- dragging with the pointer (mouse, pen and touch) ----
  let marker = null;
  const drop = (x, y, skip) => {
    const live = cols.filter(c => c.getClientRects().length);
    if (!live.length) return null;
    let best = live[0], bd = Infinity;
    for (const c of live) {
      const r = c.getBoundingClientRect();
      const dx = x < r.left ? r.left - x : x > r.right ? x - r.right : 0, dy = y < r.top ? r.top - y : y > r.bottom ? y - r.bottom : 0;
      if (dx * dx + dy * dy < bd) { bd = dx * dx + dy * dy; best = c; }
    }
    const items = Array.from(best.children).filter(n => n !== skip && n.dataset && n.dataset.w && shown(n) && n.getClientRects().length);
    let before = null;
    for (const n of items) { const r = n.getBoundingClientRect(); if (y < r.top + r.height / 2) { before = n; break; } }
    const cr = best.getBoundingClientRect();
    let rect;
    if (before) { const r = before.getBoundingClientRect(); rect = { left: r.left, top: r.top - 8, width: r.width, height: 4 }; }
    else if (items.length) { const r = items[items.length - 1].getBoundingClientRect(); rect = { left: r.left, top: r.bottom + 5, width: r.width, height: 4 }; }
    else rect = { left: cr.left, top: cr.top, width: cr.width, height: Math.max(cr.height, 60), zone: true };
    return { col: cols.indexOf(best), beforeId: before ? before.dataset.w : null, rect };
  };
  const showMarker = t => {
    if (!t) { if (marker) marker.hidden = true; return; }
    if (!marker) { marker = el("div", { class: "h-drop", "aria-hidden": "true" }); document.body.append(marker); }
    marker.hidden = false; marker.classList.toggle("zone", !!t.rect.zone);
    marker.style.left = t.rect.left + "px"; marker.style.top = t.rect.top + "px"; marker.style.width = t.rect.width + "px"; marker.style.height = t.rect.height + "px";
  };
  grid.addEventListener("pointerdown", e => {
    const g = editing && e.button === 0 && e.target.closest ? e.target.closest(".h-grab") : null;
    if (!g) return;
    const id = g.closest("[data-w]").dataset.w, node = cards[id];
    const x0 = e.clientX, y0 = e.clientY, s0 = window.scrollY;
    let moved = false, target = null, last = e, timer = 0;
    const follow = () => {
      node.style.transform = "translate(" + (last.clientX - x0) + "px," + (last.clientY - y0 + (window.scrollY - s0)) + "px)";
      target = drop(last.clientX, last.clientY, node); showMarker(target);
    };
    const onMove = ev => {
      last = ev;
      if (!moved) { if (Math.abs(ev.clientX - x0) + Math.abs(ev.clientY - y0) < 5) return; moved = true; node.classList.add("h-dragging"); grid.classList.add("h-dragging-any"); timer = setInterval(() => {
        const y = last.clientY, h = window.innerHeight; if (y < 60) window.scrollBy(0, -14); else if (y > h - 60) window.scrollBy(0, 14); else return; follow(); }, 16); }
      follow(); ev.preventDefault();
    };
    const end = commit => {
      window.removeEventListener("pointermove", onMove); window.removeEventListener("pointerup", onUp); window.removeEventListener("pointercancel", onCancel); window.removeEventListener("keydown", onKey, true);
      clearInterval(timer); showMarker(null);
      node.classList.remove("h-dragging"); grid.classList.remove("h-dragging-any"); node.style.transform = "";
      if (moved && commit && target) { focusId = id; if (moveTo(id, target.col, target.beforeId)) say(NAMES[id][0] + " moved."); else apply(); }
    };
    const onUp = () => end(true), onCancel = () => end(false);
    const onKey = ev => { if (ev.key === "Escape") { ev.stopPropagation(); end(false); } };
    window.addEventListener("pointermove", onMove); window.addEventListener("pointerup", onUp); window.addEventListener("pointercancel", onCancel); window.addEventListener("keydown", onKey, true);
    e.preventDefault();
  });

  // ---- Customize bar ----
  let dragId = null;
  const move = (id, to) => {
    const from = cur.cards.findIndex(c => c.id === id);
    if (from < 0 || to < 0 || to >= cur.cards.length || to === from) return;
    const [c] = cur.cards.splice(from, 1); cur.cards.splice(to, 0, c); changed();
  };
  const paint = () => {
    if (!box || box.hidden) return;
    box.querySelectorAll("#h-cust-cols [data-cols]").forEach(b => { const on = b.dataset.cols === cur.columns; b.classList.toggle("on", on); b.setAttribute("aria-checked", on ? "true" : "false"); });
    const isOne = one(), last = cur.cards.length - 1;
    list.replaceChildren(...cur.cards.map((c, i) => {
      const up = el("button", { type: "button", class: "ghost h-arrow", "aria-label": "Move up", title: "Move up", disabled: i === 0, text: "▲", onclick: () => move(c.id, i - 1) });
      const down = el("button", { type: "button", class: "ghost h-arrow", "aria-label": "Move down", title: "Move down", disabled: i === last, text: "▼", onclick: () => move(c.id, i + 1) });
      const grip = el("span", { class: "h-grip", "aria-hidden": "true", text: "⋮⋮" });
      let li;
      if (c.id === SPLIT) {
        li = el("li", { class: "h-cust-split" + (isOne ? " dim" : ""), draggable: "true", "data-id": c.id }, grip,
          el("span", { class: "h-cust-tx" }, el("b", { text: "Right column starts here" }), el("small", { text: isOne ? "Not used with 1 column" : "Cards below this line go on the right" })),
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
  const open = () => { if (!box) return; editing = true; box.hidden = false; apply(); paint(); const b = box.querySelector("#h-cust-done"); if (b) b.focus(); if (box.scrollIntoView) box.scrollIntoView({ block: "nearest" }); };
  const close = () => { if (!box || box.hidden) return; editing = false; box.hidden = true; apply(); const b = document.getElementById("h-customize"); if (b) b.focus(); };
  if (box) {
    document.getElementById("h-customize")?.addEventListener("click", () => box.hidden ? open() : close());
    document.getElementById("h-cust-done").addEventListener("click", close);
    document.addEventListener("keydown", e => { if (e.key === "Escape" && !box.hidden) close(); });
    box.querySelectorAll("#h-cust-cols [data-cols]").forEach(b => b.addEventListener("click", () => { cur.columns = b.dataset.cols; changed(); }));
    document.getElementById("h-cust-reset").addEventListener("click", reset);
  }

  apply();
  // set(): the layout from GET /api/op/client/home. Ignored while Customize is open (the open bar is the newest copy).
  return { set(x) { if (editing) return; cur = normalize(x); apply(); }, get: () => clone(cur), DEFAULT: clone(DEFAULT), moveTo, nudge, reset, open, close };
};
factory.place = place;
window.exvs2HomeLayout = factory;
})();
