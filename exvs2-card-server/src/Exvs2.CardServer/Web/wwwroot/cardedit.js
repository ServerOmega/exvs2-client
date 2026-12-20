"use strict";
// [2026-11-19] Card editor in the VS. Mobile layout: Customize vs Player settings, VS Mobile panels,
// list + tabs + filter pickers, a full-width Confirm and paired Revert / Reset. Pictures still come only from
// the operator's image folder through /api/catalog and /api/img (text tile when missing). Owner only: the server
// checks every value again, refuses while the card is in a cab and keeps a backup. No official art or fonts.
(() => {
  // Helpers are shared with Friends / Teams (social.js). Always set window.exvs2Oe, even when this isn't My card;
  // a page-only return used to leave Friends with an empty panel after a successful sign-in.
  const host = $("#editor");

  // ---------------------------------------------------------------- data from the image folder
  const catCache = new Map();
  const cat = name => {
    if (!catCache.has(name)) catCache.set(name, fetch("/api/catalog/" + name, { credentials: "same-origin" })
      .then(r => r.ok ? r.json() : []).catch(() => []));
    return catCache.get(name);
  };
  const idOf = r => r.Id ?? r.ID ?? 0;
  let C = {};   // loaded catalogs
  const loadCatalogs = async () => {
    const names = { suits: "MobileSuits.json", navis: "Navigators.json", gauges: "Gauges.json", bgms: "Bgms.json", markers: "lock_on_markers/lock_on_markers.json",
      pad: "GamepadOptions.json", trackers: "sticker/TrackerTypes.json", stBg: "sticker/Backgrounds.json", stFx: "sticker/Effects.json", titles: "titles/Titles.json",
      templates: "messages/MessageTemplates.json", stamps: "messages/Stamps.json", mastery: "mastery/MobileSuitFamiliarity.json" };
    const out = {};
    await Promise.all(Object.entries(names).map(async ([k, n]) => { out[k] = await cat(n); }));
    out.byId = {};
    for (const [k, v] of Object.entries(out)) if (Array.isArray(v)) out.byId[k] = new Map(v.map(r => [idOf(r), r]));
    return out;
  };
  const nm = (kind, id, fallback) => {
    const r = C.byId?.[kind]?.get(+id);
    if (r && r.Value != null && r.Value !== "") return r.Value;
    const L = ed?.labels?.[{ suits: "suits", bgms: "bgm", titles: "titles", gauges: "gauges", navis: "navis", stBg: "stickers", stFx: "stickers" }[kind]];
    if (L && L[id]) return L[id];
    return fallback ?? `#${id}`;
  };
  // [2026-12-08] Imported badge, cost, mastery and player-level pictures (card-pics.js). Every one falls back to text
  // when the picture isn't in the player's imported files, and to the plain text when the helper didn't load.
  const CP = () => window.exvs2CardPics || null;
  const cpPic = (kind, id, text, opts) => {
    const cp = CP();
    if (cp) return cp.pic(kind, id, text, opts);
    return el("span", { class: "oe-tile cardpic-tile", text: text || "" });
  };
  const suitCost = id => { const r = C.byId?.suits?.get(+id); const c = Number(r?.Cost); return Number.isFinite(c) && c > 0 ? c : 0; };
  const costIcon = (cost, px, text) => { const n = cpPic("cost", cost, text ?? "", { width: px || 56 }); n.classList.add("cardpic-cost"); return n; };
  const usedOf = suitId => {
    const c = (ed.costumes || []).find(x => +x.suitId === +suitId);
    if (c && c.usedNum != null) return Number(c.usedNum);
    const f = (ed.favorites || []).find(x => +x.suitId === +suitId);
    return f && f.usedNum != null ? Number(f.usedNum) : null;
  };
  /** Suit mastery picture + "★N" text for a suit, from how many times it was used. Null when the usage isn't known. */
  const masteryChip = suitId => {
    const used = usedOf(suitId);
    if (used == null) return null;
    const cp = CP();
    const row = cp ? cp.masteryRowForUses(used, C.mastery) : null;
    const label = row ? (row.Description || ("Mastery " + (row.Id ?? ""))) : "Used " + used;
    const pic = row ? cpPic("mastery", Number(row.Id ?? row.ID ?? 0), "", { width: 40 }) : null;   // the text beside it carries the words
    return el("span", { class: "cardpic-mastery", title: `${label} · used ${used} time${used === 1 ? "" : "s"}` }, pic, el("span", { class: "cardpic-mastery-t", text: label }));
  };
  const suitText = id => { const r = C.byId?.suits?.get(+id); return r ? `${r.Value} / ${r.Pilot}` : nm("suits", id, "MS #" + id); };

  // ---------------------------------------------------------------- small building blocks
  const put = (node, ...kids) => node.replaceChildren(...kids.flat().filter(k => k != null));
  const ICON = {
    save: "M17 3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V7l-4-4zm-5 16a3 3 0 1 1 0-6 3 3 0 0 1 0 6zm3-10H5V5h10v4z",
    edit: "M3 17.25V21h3.75L17.81 9.94l-3.75-3.75L3 17.25zM20.71 7.04a1 1 0 0 0 0-1.41l-2.34-2.34a1 1 0 0 0-1.41 0l-1.83 1.83 3.75 3.75 1.83-1.83z",
    search: "M15.5 14h-.79l-.28-.27A6.47 6.47 0 0 0 16 9.5 6.5 6.5 0 1 0 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z",
    copy: "M16 1H4a2 2 0 0 0-2 2v14h2V3h12V1zm3 4H8a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h11a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2zm0 16H8V7h11v14z",
    del: "M6 19a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z",
  };
  const svg = d => { const s = document.createElementNS("http://www.w3.org/2000/svg", "svg"); s.setAttribute("viewBox", "0 0 24 24"); const p = document.createElementNS("http://www.w3.org/2000/svg", "path"); p.setAttribute("d", d); s.append(p); return s; };
  const iconBtn = (icon, title, onclick, small) => el("button", { type: "button", class: "oe-icon" + (small ? " small" : ""), title, "aria-label": title, onclick }, svg(ICON[icon]));
  /** A picture from the image folder; when it can't be shown, a text tile with the same words. */
  const pic = (path, alt, cls) => {
    const tile = () => el("div", { class: "oe-tile " + (cls || ""), text: alt || "" });
    if (path == null) return tile();
    // [2026-12-13 picture packs] the older layout first, then the same picture in the 1.13.5 pack layout
    const list = CP() && CP().paths.forPath ? CP().paths.forPath(path) : ["/api/img/" + path];
    const i = el("img", { class: "oe-pic " + (cls || ""), src: list[0], alt: alt || "", loading: "lazy", decoding: "async" });
    let k = 0;
    i.addEventListener("error", () => { k++; if (k < list.length) i.src = list[k]; else i.replaceWith(tile()); });
    return i;
  };
  const width = (node, px) => { node.style.maxWidth = px + "px"; if (node.tagName === "IMG") node.style.width = "100%"; return node; };
  const field = (label, control, help) => [el("label", { class: "oe-field" }, el("span", { class: "oe-legend", text: label }), control), help ? el("div", { class: "oe-help", text: help }) : null];
  const text = (label, value, attrs) => { const i = el("input", Object.assign({ value: value ?? "" }, attrs || {})); return { node: field(label, i), get: () => i.value, input: i }; };
  const select = (label, options, value, help) => {
    const s = el("select", { class: "oe-dd-input" }, ...options.map(([v, t]) => el("option", { value: v, text: t, selected: String(v) === String(value) })));
    if (!options.some(([v]) => String(v) === String(value))) s.prepend(el("option", { value, text: `#${value}`, selected: true }));
    const wrap = el("div", { class: "oe-dd-row" }, s, el("span", { class: "oe-dd-chev", "aria-hidden": "true" }));
    return { node: field(label, wrap, help), get: () => +s.value, input: s };
  };
  const sw = (label, checked) => { const i = el("input", { type: "checkbox", role: "switch", checked: !!checked }); return { node: el("label", { class: "oe-sw" }, el("span", { text: label }), i), get: () => i.checked }; };
  const commitRow = (onSave, onRevert, onReset) => el("div", { class: "oe-commit" + (onReset ? " has-reset" : "") },
    el("button", { type: "button", class: "oe-decide", text: "Confirm", onclick: e => onSave(e.currentTarget) }),
    el("button", { type: "button", class: "oe-pairbtn", text: "Revert", onclick: () => (onRevert || redraw)() }),
    onReset ? el("button", { type: "button", class: "oe-pairbtn oe-pairbtn-reset", text: "Reset", onclick: onReset }) : null);
  const panel = (title, onSave, ...kids) => {
    const cfg = onSave && typeof onSave === "object" ? onSave : { save: onSave };
    return el("section", { class: "oe-panel" },
      el("div", { class: "oe-ptitle" }, el("h3", { text: title }), cfg.save ? el("span", { class: "oe-save" }, iconBtn("save", "Save " + title, e => cfg.save(e.currentTarget))) : null),
      ...kids,
      cfg.save ? commitRow(cfg.save, cfg.revert, cfg.reset) : null);
  };
  const exp = (title, open, ...kids) => el("details", { class: "oe-exp", open: !!open }, el("summary", { text: title }), el("div", { class: "oe-expb" }, ...kids));
  /** Outlined box with a legend, a picture and its name, and a pencil (the old editor's gauge / title / sticker boxes). */
  const picBox = (label, path, name, onEdit, picWidth) => el("div", { class: "oe-box" },
    el("div", { class: "oe-field" }, el("span", { class: "oe-legend", text: label }), width(pic(path, name), picWidth || 300), el("div", { class: "oe-name", text: name })),
    onEdit ? iconBtn("edit", "Change " + label, onEdit, true) : null);
  /** Image chips; the selected one is filled. */
  const chips = (items, selected, onPick, picWidth) => {
    const wrap = el("div", { class: "oe-chips" });
    const draw = cur => put(wrap, ...items.map(it => el("button", { type: "button", class: "oe-chip" + (String(it.id) === String(cur) ? " on" : ""), "aria-pressed": String(String(it.id) === String(cur)),
      onclick: () => { onPick(it.id); draw(it.id); } }, it.img != null ? width(pic(it.img, it.label), picWidth || 140) : null, el("span", { text: it.label }))));
    draw(selected);
    return wrap;
  };

  /** Paged, searchable table (the old editor's data grids and picker tables). */
  const grid = ({ columns, rows, search, pageSize = 5, sizes = [5, 10, 25, 50], selected, onRow, rowClass }) => {
    let q = "", page = 0, size = pageSize;
    const tb = el("tbody");
    const info = el("span"); const sizeSel = el("select", { "aria-label": "Rows per page", onchange: () => { size = +sizeSel.value; page = 0; draw(); } }, ...sizes.map(n => el("option", { value: n, text: n, selected: n === size })));
    const nav = (t, f) => el("button", { type: "button", title: t, "aria-label": t, text: { First: "|‹", Previous: "‹", Next: "›", Last: "›|" }[t], onclick: () => { page = f(); draw(); } });
    const bFirst = nav("First", () => 0), bPrev = nav("Previous", () => Math.max(0, page - 1)), bNext = nav("Next", () => page + 1), bLast = nav("Last", () => Math.max(0, Math.ceil(list().length / size) - 1));
    const list = () => !q ? rows : rows.filter(r => (search ? search(r) : JSON.stringify(r)).toLowerCase().includes(q));
    const draw = () => {
      const l = list(), pages = Math.max(1, Math.ceil(l.length / size)); page = Math.min(page, pages - 1);
      const from = page * size, part = l.slice(from, from + size);
      put(tb, ...(part.length ? part.map(r => { const tr = el("tr", { class: (selected && selected(r) ? "sel " : "") + (rowClass ? rowClass(r) : "") }, ...columns.map(c => el("td", {}, c.cell(r))));
        if (onRow) tr.addEventListener("click", () => { onRow(r); draw(); }); return tr; }) : [el("tr", {}, el("td", { colspan: columns.length, class: "muted", text: "No matching records" }))]));
      info.textContent = l.length ? `${from + 1}-${from + part.length} of ${l.length}` : "0-0 of 0";
      bFirst.disabled = bPrev.disabled = page === 0; bNext.disabled = bLast.disabled = page >= pages - 1;
    };
    const s = el("input", { type: "search", placeholder: "Search", "aria-label": "Search", oninput: () => { q = s.value.trim().toLowerCase(); page = 0; draw(); } });
    const node = el("div", { class: "oe-grid" }, search !== false ? el("div", { class: "oe-search" }, svg(ICON.search), s) : null,
      el("table", { class: "oe-tbl" }, el("thead", {}, el("tr", {}, ...columns.map(c => el("th", { text: c.h })))), tb),
      el("div", { class: "oe-pager" }, "Rows per page:", sizeSel, info, bFirst, bPrev, bNext, bLast));
    // open on the page with the selected row
    if (selected) { const i = rows.findIndex(selected); if (i >= 0) page = Math.floor(i / size); }
    draw();
    return { node, redraw: draw, focus: () => s.focus() };
  };

  /** Modal picker with Cancel / OK, like the old editor's Change ... dialogs. */
  const dialog = (title, body, onOk, footNote, opts) => new Promise(resolve => {
    const prev = document.activeElement;
    const close = ok => { back.remove(); document.removeEventListener("keydown", key); prev?.focus?.(); resolve(ok); };
    const key = e => { if (e.key === "Escape") close(false); };
    const back = el("div", { class: "oe-back oe", onclick: e => { if (e.target === back) close(false); } },
      el("div", { class: "oe-dlg" + (opts?.wide ? " oe-dlg-wide" : ""), role: "dialog", "aria-modal": "true", "aria-label": title }, el("h3", { text: title }),
        opts?.live || null, el("div", { class: "oe-dlgb" }, body),
        el("div", { class: "oe-dlgf" }, footNote || null, el("button", { type: "button", class: "oe-text", text: "Cancel", onclick: () => close(false) }),
          el("button", { type: "button", class: "oe-decide", text: "Confirm", onclick: () => { if (onOk && onOk() === false) return; close(true); } }))));
    document.body.append(back); document.addEventListener("keydown", key);
    (back.querySelector("input[type=search]") || back.querySelector("button"))?.focus();
  });
  /** Pick one row from a catalog table; resolves to the picked id or null. */
  const pickOne = async ({ title, rows, current, columns, search, size = 10, noun, disabled, wide, livePic, asList, filterKey }) => {
    let cur = current;
    const note = el("span", { class: "oe-selname" });
    const live = livePic ? el("div", { class: "oe-liveprev" }) : null;
    const label = () => {
      const r = rows.find(x => idOf(x) === +cur);
      note.textContent = `Selected ${noun || "item"}: ${r ? (r.Value ?? "#" + cur) : (cur != null ? "#" + cur : "none")}`;
      if (live) put(live, livePic(cur, r));
    };
    if (asList) {
      let q = "", filter = "", sort = "catalog";
      const key = filterKey || "Category";
      const cats = [...new Set(rows.map(r => r[key]).filter(Boolean))];
      const listBox = el("div", { class: "oe-list" });
      const preview = (columns || []).find(c => c.h === "Preview" || c.h === "Mobile Suit" || c.h === "Navigator");
      const drawList = () => {
        let l = rows.slice();
        if (filter) l = l.filter(r => String(r[key] || "") === filter);
        if (q) l = l.filter(r => (search ? search(r) : JSON.stringify(r)).toLowerCase().includes(q));
        if (sort === "name") l = l.sort((a, b) => String(a.Value || "").localeCompare(String(b.Value || ""), undefined, { sensitivity: "base" }));
        put(listBox, ...(l.length ? l.map(r => el("div", { class: "oe-rowitem" + (idOf(r) === +cur ? " sel" : "") + (disabled && disabled(r) ? " dis" : "") },
          preview ? preview.cell(r) : el("div", { class: "oe-plate", text: r.Value ?? ("#" + idOf(r)) }),
          el("div", {}, el("div", { class: "oe-plate", text: r.Value ?? ("#" + idOf(r)) }), r.Category ? el("div", { class: "oe-note", text: r.Category }) : null),
          el("button", { type: "button", class: "oe-choose", text: "Select", disabled: !!(disabled && disabled(r)),
            onclick: () => { if (disabled && disabled(r)) return; cur = idOf(r); label(); drawList(); } }))) : [el("p", { class: "oe-note", text: "No matching records" })]));
      };
      const searchIn = el("input", { type: "search", placeholder: "Search", "aria-label": "Search", oninput: () => { q = searchIn.value.trim().toLowerCase(); drawList(); } });
      const fs = el("select", { class: "oe-dd-input", "aria-label": "Filter", onchange: () => { filter = fs.value; drawList(); } },
        el("option", { value: "", text: "All" }), ...cats.map(c => el("option", { value: c, text: c })));
      const ss = el("select", { class: "oe-dd-input", "aria-label": "Sort", onchange: () => { sort = ss.value; drawList(); } },
        el("option", { value: "catalog", text: "Catalog order", selected: true }), el("option", { value: "name", text: "Name" }));
      const filters = el("div", { class: "oe-filters" }, el("div", { class: "oe-dd-row" }, fs, el("span", { class: "oe-dd-chev", "aria-hidden": "true" })),
        el("div", { class: "oe-dd-row" }, ss, el("span", { class: "oe-dd-chev", "aria-hidden": "true" })));
      drawList(); label();
      return (await dialog(title, el("div", {}, el("div", { class: "oe-search" }, svg(ICON.search), searchIn), filters, listBox), null, note, { wide, live })) ? cur : null;
    }
    const g = grid({ columns, rows, search, pageSize: size, sizes: [5, 10, 25, 50], selected: r => idOf(r) === +cur, rowClass: r => disabled && disabled(r) ? "dis" : "",
      onRow: r => { if (disabled && disabled(r)) return; cur = idOf(r); label(); } });
    label();
    return (await dialog(title, g.node, null, note, { wide, live })) ? cur : null;
  };
  const idCol = { h: "Id", cell: r => String(idOf(r)) };
  const nameCol = { h: "Name", cell: r => r.Value ?? "" };
  const previewCol = (prefix, px) => ({ h: "Preview", cell: r => width(pic(`${prefix}/${idOf(r)}.webp`, r.Value || ""), px || 160) });
  const textSearch = r => [idOf(r), r.Value, r.ValueJP, r.Pilot, r.Series, r.Category, r.Clues, r.Clues2].filter(x => x != null).join(" ");
  const catRows = (kind, fallbackIds) => (C[kind] && C[kind].length) ? C[kind] : (fallbackIds || []).map(id => ({ Id: +id, Value: nm(kind, id) }));
  const costColor = c => ({ 1500: "#7fd320", 2000: "#e6d300", 2500: "#f08a00", 3000: "#e5395b" }[c] || "inherit");
  const suitColumns = () => [idCol,
    { h: "Mobile Suit", cell: r => el("div", { class: "oe-ms" }, pic(`mobile_suits/${idOf(r)}.webp`, r.Value), el("span", { text: r.Value })) },
    { h: "Pilot", cell: r => el("div", { class: "oe-name" }, width(pic(`pilots/${idOf(r)}_0.webp`, ""), 90), el("div", { text: r.Pilot || "" })) },
    { h: "Seiyuu", cell: r => r.PilotSeiyuu || "" }, { h: "Series", cell: r => r.Series || "" },
    { h: "Cost", cell: r => { const s = el("span", { class: "oe-cost", text: r.Cost || "" }); s.style.color = costColor(r.Cost);
        return r.Cost ? el("span", { class: "cardpic-costcell" }, costIcon(r.Cost, 44), s) : s; } }];
  const pickSuit = (title, current, extraCols) => pickOne({ title, current, size: 5, noun: "mobile suit", search: textSearch, asList: true,
    rows: catRows("suits", Object.keys(ed.labels.suits || {})).filter(r => idOf(r) > 0), columns: suitColumns().concat(extraCols || []) });

  // ---------------------------------------------------------------- state and saving
  let ed = null, tab = 0;
  // Panels send only the controls / customize fields they show; the server wants the whole group, so fill it in here.
  const finish = body => { const b = Object.assign({}, body);
    if (b.controls) b.controls = Object.assign({}, ed.controls, b.controls);
    if (b.customize) b.customize = Object.assign({}, ed.customize, b.customize);
    return b; };
  const save = (btn, body, msg) => window.exvs2Editor.save(btn, finish(body), msg);
  const fullControls = over => Object.assign({}, over || {});
  const fullCustomize = over => Object.assign({}, over || {});
  const sections = [];   // { tab, collect() -> body part } for Save All

  const TABS = ["Titles", "Gauge", "Navi", "Pilot costumes", "MS skins", "Battle BGM", "Stickers", "Name", "Favorite suits", "Messages", "Training", "Gamepad", "Play options", "Region", "Profile", "Connection", "Route Battle", "Triad"];
  // [2026-11-20] My card opens on Player settings (its first page, Name). A "#customize" link still opens Customize.
  const DEFAULT_TAB = TABS.indexOf("Name");
  const tabSlug = name => name.toLowerCase().replace(/[^a-z0-9]+/g, "-");
  const tabFromHash = () => {
    const h = location.hash.slice(1).toLowerCase();
    return h === "customize" ? 0 : Math.max(0, TABS.findIndex(t => tabSlug(t) === h));
  };
  tab = location.hash && location.hash !== "#settings" ? tabFromHash() : DEFAULT_TAB;
  const pickTab = i => { tab = i; history.replaceState(null, "", location.pathname + location.search + "#" + tabSlug(TABS[i])); redraw(); };
  window.addEventListener("hashchange", () => { tab = location.hash ? tabFromHash() : DEFAULT_TAB; if (ed) redraw(); });

  // ---------------------------------------------------------------- pages (Customize, then Player settings)
  const tName = () => {
    const p = ed.profile;
    const name = text("Player Name", ed.name, { maxlength: 12, id: "oename" });
    const opl = sw("Player Level Display", p.openPlayerLevel);
    const lv = ed.level || { level: 1, exp: 0 }, need = 300;
    const bar = el("div", { class: "oe-bar", role: "progressbar", "aria-valuemin": 0, "aria-valuemax": need, "aria-valuenow": Math.min(lv.exp, need) }, el("i"));
    bar.firstChild.style.width = Math.min(100, 100 * lv.exp / need) + "%";
    const collect = () => ({ profile: { openPlayerLevel: opl.get() } });
    const saveName = async () => { const n = name.get().trim(); if (n && n !== ed.name) { const me = await api("/api/card/me"); await api("/api/card/name", { name: n, revision: me.revision }); } };
    sections.push({ collect, before: saveName });
    return panel("Name", { save: btn => busy(btn, async () => { await saveName(); await save(null, collect(), "Name saved."); }) },
      name.node, opl.node,
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Player Level" }),
        el("div", { class: "oe-level" }, el("div", { class: "oe-name" }, lv.level >= 1 && lv.level <= 1000 ? cpPic("playerLevel", lv.level, "Lv. " + lv.level, { width: 150 }) : null, el("div", { text: `Lv. ${lv.level}` })),
          el("div", {}, bar, el("div", { class: "oe-name" }, el("b", { text: `EXP: ${lv.exp} / ${need}` }))))));
  };

  const tPlayOptions = () => {
    const p = ed.profile;
    let marker = p.markerColorId ?? 0;
    const markers = (C.markers && C.markers.length ? C.markers : [0, 1, 2, 3].map(i => ({ Id: i, Value: i ? "Type " + i : "Default" })))
      .map(m => ({ id: idOf(m), label: m.Value, img: `lock_on_markers/${idOf(m)}.webp` }));
    const radar = sw("Fixed Radar Angle", ed.controls.radarType), qs = sw("Enable Quick Start", p.quickStart);
    const collect = () => ({ profile: { markerColorId: marker, quickStart: qs.get() }, controls: fullControls({ radarType: radar.get() }) });
    sections.push({ collect });
    return panel("Play options", btn => save(btn, collect(), "Play options saved."),
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Lock-on Marker Color" }), chips(markers, marker, id => marker = id, 150)),
      radar.node, qs.node);
  };

  // [2026-11-20] Connection filter: who the matchmaker may pair you with. Kept by this Client (not on the card) and sent
  // with your search; the matchmaker checks "wired" with its own probes. Owner only, like the rest of this page.
  // [2026-11-22] Three choices. Sent as: anyone | wired-only (Wired first: the server widens it toward Wi-Fi as its
  // widening steps pass) | wired-only + strictWired (never widens). An old "wired-or-unknown" loads as Wired first.
  const CONN = [
    { v: "anyone", t: "Anyone", d: "Match with every player. Fastest searches." },
    { v: "wired-first", t: "Wired first, then Wi-Fi", d: "Wired players first. If no one is found after a while, the search widens and Wi-Fi players can match too." },
    { v: "wired-strict", t: "Wired only, no Wi-Fi ever", d: "Only players on a verified wired connection, however long you search. Searches can take much longer, or find no one." },
  ];
  const connPick = r => r.filter === "wired-only" || r.filter === "wired-or-unknown" ? (r.strictWired ? "wired-strict" : "wired-first") : "anyone";
  const KIND = { wired: "Wired", wifi: "Wi-Fi", unknown: "Not detected" };
  const MINBARS = [
    { v: 0, t: "Any", d: "Any connection quality." },
    { v: 3, t: "3+", d: "Only opponents with 3 bars or more." },
    { v: 4, t: "4+", d: "Only opponents with 4 bars or more. Searches can take longer." },
    { v: 5, t: "5 only", d: "Only opponents with 5 bars. Searches can take much longer." },
  ];
  const tConnectionPanel = () => {
    let pick = "anyone", minBars = 0;
    let canEditP2P = false;
    const maxP2P = el("select", { "aria-label": "Max player ping (P2P)", disabled: true },
      ...[0, 80, 120, 160, 200].map(ms => el("option", { value: String(ms), text: ms ? `${ms} ms` : "Any" })));
    const p2pSupport = el("div", { class: "oe-help" });
    let p2pEnabled = false;
    let avoidEnabled = false;
    const avoidLag = el("select", { "aria-label": "Avoid laggy players" },
      ...[["off", "Off"], ["on", "On"], ["always", "Always"]].map(([value, text]) => el("option", { value, text })));
    const avoidNote = el("div", { class: "oe-help" });
    const avoidBox = el("div", { class: "oe-inner", hidden: true },
      el("label", {}, el("span", { class: "oe-ititle", text: "Avoid laggy players" }), avoidLag), avoidNote);
    const segOf = (label, opts, get, set) => {
      const seg = el("div", { class: "oe-seg", role: "radiogroup", "aria-label": label });
      const desc = el("div", { class: "oe-help oe-conn-desc" });
      const draw = () => {
        put(seg, ...opts.map(o => el("button", { type: "button", role: "radio", "aria-checked": String(o.v === get()), class: "oe-segb" + (o.v === get() ? " on" : ""), text: o.t,
          onclick: () => { set(o.v); draw(); } })));
        desc.textContent = (opts.find(o => o.v === get()) || opts[0]).d;
      };
      draw();
      return { seg, desc, draw };
    };
    const wiredSeg = segOf("Connection filter", CONN, () => pick, v => pick = v);
    const barsSeg = segOf("Minimum connection bars", MINBARS, () => minBars, v => minBars = v);
    const never = sw("Never widen my search", false);
    // [2026-11-20 player region] optional: only players of my chosen region (theirs = None / unknown counts as any)
    const sameRegion = sw("Same region only", false);
    const regionNote = el("div", { class: "oe-help" });
    const widenNote = el("div", { class: "oe-help" });
    const here = el("div", { class: "oe-conn-rows" }, el("div", { class: "oe-note", text: "Checking this PC's connection…" }));
    const row = (label, value, cls) => el("div", { class: "oe-conn-row" }, el("span", { class: "oe-conn-k", text: label }), typeof value === "string" ? el("span", { class: "oe-conn-v " + (cls || ""), text: value }) : el("span", { class: "oe-conn-v " + (cls || "") }, value));
    const steps = s => (s && s.widenSteps && s.widenSteps.length) ? s.widenSteps : [];
    const load = async () => {
      let r;
      try { r = await api("/api/card/connfilter"); } catch (e) { put(here, el("div", { class: "oe-note", text: "Couldn't read the connection status: " + e.message })); return; }
      pick = connPick(r); wiredSeg.draw();
      minBars = r.minBars || 0; barsSeg.draw();
      maxP2P.value = String(r.maxP2PPingMs || 0);
      canEditP2P = !!r.canEditMaxP2PPing;
      p2pEnabled = r.p2pPing?.enabled === true;
      maxP2P.disabled = !canEditP2P || !p2pEnabled;
      for (const option of maxP2P.querySelectorAll("option"))
        option.disabled = Number(option.value) !== 0 && !(r.p2pPing?.choicesMs || []).includes(Number(option.value));
      p2pSupport.textContent = p2pEnabled
        ? "This is a preferred limit. The server may relax it while you wait, even with Never widen. Private and friend rooms are not affected."
        : "This server has not confirmed support for the P2P ping limit.";
       const lag = r.p2pPing?.avoidLag;
       avoidBox.hidden = !lag;
       avoidEnabled = lag?.enabled === true;
       avoidLag.disabled = !avoidEnabled;
       avoidLag.value = r.avoidLagPairs || "on";
       for (const option of avoidLag.querySelectorAll("option")) {
        option.disabled = !(lag?.choices || []).includes(option.value);
        if (option.value === "always") option.textContent = avoidLag.value === "always" && option.disabled
          ? "On (Always not allowed on this server)" : "Always";
       }
       avoidNote.textContent = lag
        ? `Remember pairs above ${lag.thresholdMs} ms (${lag.metric}) for ${lag.cooldownMinutes} minutes. On tries other rooms first, then allows a match after ${lag.holdSeconds} s. Always keeps them apart during that time and can time out. This is separate from Max player ping (P2P).`
        : "";
      never.set ? never.set(!!r.noWiden) : (never.node.querySelector("input").checked = !!r.noWiden);
      sameRegion.node.querySelector("input").checked = !!r.sameRegion;
      const routes = (r.routes || []).filter(x => x.kind !== "unresolved");
      const s = r.server;
      // bug 5: "not checked yet" (no answer) and "this server doesn't use filters" (answered: off) are different
      const verdict = r.serverState === "not_set" ? ["No Client default server: open Servers and press Use this server", "muted"]
        : r.serverState === "off" ? [avoidEnabled
          ? "This server doesn't use connection filters. Lag avoidance is separate."
          : p2pEnabled
          ? "This server doesn't use connection filters. Its P2P ping limit is separate."
          : "This server doesn't use connection filters. Matches ignore these settings.", "muted"]
        : !s ? ["Not checked yet. Put your card in a cab; the server checks it within a minute.", "muted"]
        : s.probe === "stable" ? ["Verified wired by the server", "ok"]
        : s.probe === "wireless-like" ? ["Looks like Wi-Fi to the server, so it doesn't count as wired", "warn"]
        : s.probe === "checking" ? [`Checking (${s.samples} pings so far)`, "muted"]
        : [KIND[s.effective] || "Not detected", "muted"];
      const st = steps(s);
      widenNote.textContent = r.serverState === "off" ? ""
        : !s ? "Searches widen after a while on servers that allow it."
        : st.length ? `On this server, a search widens after ${st.map(x => x + " s").join(", then ")}: each step loosens your filters one level (Wired first → Wi-Fi allowed, 5 only → 4+ → 3+; "no Wi-Fi ever" never loosens), and the last step drops them.` + (s.allowNeverWiden ? "" : " This server doesn't allow \"never widen\".")
        : s.widenAfterSeconds > 0 ? `On this server, the filter is dropped after you've searched for ${s.widenAfterSeconds} seconds.` : "This server never widens searches.";
      never.node.hidden = !!s && !s.allowNeverWiden;
      regionNote.textContent = (s && !s.regionFilter ? "This server doesn't use the region filter yet, so matches ignore it. " : "")
        + "Uses the region you picked on the Region page (or Auto, detected from your connection, if you haven't picked one). Players with no region (None) count as any region. It loosens at the first widening step unless you chose never widen."
        + (s && s.region ? ` The server matches you as ${s.region}.` : "");
      const search = s && s.search ? (s.search.level >= s.search.steps && s.search.steps > 0 ? `Searching ${Math.round(s.search.waitedSeconds)} s · filters dropped (widest)`
        : `Searching ${Math.round(s.search.waitedSeconds)} s · widened ${s.search.level} of ${s.search.steps}` + (s.search.nextStepSeconds ? ` · next at ${s.search.nextStepSeconds} s` : "") + (r.noWiden ? " · you chose never widen" : "")) : null;
      put(here,
        row("This PC's game connection", KIND[r.thisPc] || "Not detected", r.thisPc === "wired" ? "ok" : r.thisPc === "wifi" ? "warn" : ""),
        routes.length ? el("div", { class: "oe-help", text: routes.map(x => `${x.target}: ${KIND[x.kind] || "Not detected"}`).join(" · ") }) : null,
        row("Server check", verdict[0], verdict[1]),
        s ? row("Others see you as", window.exvs2QIcon(s.bars, s.shown || s.effective, s)) : null,
        s && s.samples ? el("div", { class: "oe-help", text: `Only you see these: ${s.rttMs ? s.rttMs + " ms to the server · " : ""}jitter ${s.jitterMs} ms · spikes ${s.spikeMs} ms · loss ${s.lossPercent}%` }) : null,
        s && !s.barsFilter && minBars > 0 ? el("div", { class: "oe-help warn", text: "This server shows bars but doesn't use the minimum bars filter yet." }) : null,
        search ? row("Search", search, "") : null,
        // [2026-11-22] never widen freezes only the bars and the region now; the connection type still opens on schedule
        pick === "wired-first" && r.noWiden ? el("div", { class: "oe-help", text: "\"Never widen my search\" keeps your minimum connection and same region only as they are. Wired first still opens to Wi-Fi when the search widens. Servers older than this version keep it wired only." }) : null,
        pick === "wired-strict" && s && !s.strictWired ? el("div", { class: "oe-help warn", text: "This server doesn't support \"no Wi-Fi ever\" yet (or doesn't allow never widen), so it treats this as Wired only and can still widen it." }) : null);
    };
    load();
    const collectConn = () => ({ filter: pick === "anyone" ? "anyone" : "wired-only", strictWired: pick === "wired-strict", minBars, noWiden: never.get(), sameRegion: sameRegion.get(),
      ...(avoidEnabled ? { avoidLagPairs: avoidLag.value } : {}) });
    const saveConnData = async () => {
      await api("/api/card/connfilter", collectConn());
      if (canEditP2P && p2pEnabled) await api("/api/op/match-prefs/p2p", { maxP2PPingMs: Number(maxP2P.value) });
      await load();
    };
    const saveConn = btn => busy(btn, async () => { await saveConnData(); banner("Connection settings saved."); });
    sections.push({ before: saveConnData, collect: () => ({}) });
    return panel("Connection", { save: saveConn },
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Minimum connection" }), barsSeg.seg, barsSeg.desc,
        el("div", { class: "oe-help", text: "Bars are measured by the matchmaking server (ping, jitter and packet loss), the same bars shown next to names." })),
      el("div", { class: "oe-inner" }, el("label", {}, el("span", { class: "oe-ititle", text: "Max player ping (P2P)" }), maxP2P),
        el("div", { class: "oe-help", text: "Cab-to-cab estimate, not connection bars to the server. Stricter limits can mean longer waits, especially in four-player rooms. Applies to every card at this Client; only this Client's operator can change it." }), p2pSupport),
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Connection type" }), wiredSeg.seg, wiredSeg.desc,
        el("div", { class: "oe-help", text: "Both players' settings must allow the match. In a team, the team counts as its weakest connection and its strictest setting." })),
      avoidBox,
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Region" }), sameRegion.node, regionNote),
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Widening" }), never.node, widenNote),
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Your connection" }), here, window.exvs2BarsLegend(),
        el("div", { class: "oe-help", text: "Detected from the network adapter your game traffic actually goes out of. Virtual switches, bridges and VPN or N2N adapters are followed to the real network card under them. Only Wired, Wi-Fi or Not detected is sent. Adapter names, network names and addresses never leave this PC. Phone tethering, mobile broadband and powerline adapters count as not detected." })));
  };

  // [2026-12-04] Match preferences live on this Connection page (and the same component on Servers).
  const tConnection = () => tConnectionPanel();

  window.exvs2MountConnection = host => {
    if (!host) return;
    host.replaceChildren(el("div", { class: "oe" }, tConnectionPanel()));
  };

  // [2026-11-21 player region] The player's own region tag (exvs2-lobbies docs/REGIONS.md): the chip others see next to
  // your name. Auto (default) = detect from this PC's public IP; None = no chip. The IP is never shown or stored.
  // Kept by this Client per card and sent with presence; only the card's owner can change it.
  const tRegion = () => {
    const rp = window.exvs2RegionPicker({ selectClass: "oe-dd-input", wrap: sel => field("Region", el("div", { class: "oe-dd-row" }, sel, el("span", { class: "oe-dd-chev", "aria-hidden": "true" })))[0] });
    rp.load().catch(e => put(rp.node, el("div", { class: "oe-note", text: "Couldn't read your region: " + e.message })));
    const saveRegion = btn => busy(btn, async () => { await rp.save(); banner("Region saved."); });
    return panel("Region", { save: saveRegion, revert: () => rp.load(), reset: () => rp.reset() },
      document.getElementById("plcard-host"),
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Your region" }), rp.node,
        el("div", { class: "oe-help", text: "Also in Setup; both change the same setting. It's your own choice and isn't checked against where you play from. \"Same region only\" on Servers uses it." })));
  };

  // [2026-12-08 profiles] Every profile is always shared; the old per-card profile sharing switch is gone.
  // [2026-12-13 inline profile] The Profile page shows the owner's profile right in the panel, as other players see it
  // (the same renderer as the profile popup, window.exvs2RenderProfile in app.js). The old button and its popup are gone.
  const tProfile = () => {
    const box = el("div", { class: "pf pfx pf-inline oe-myprofile", "aria-label": "Your profile as other players see it" });
    // Every page is built on each redraw, so load the profile only while the Profile page is the one shown.
    if (TABS[tab] === "Profile") window.exvs2RenderProfile?.(box, { mine: true, name: ed?.name || "" });
    return panel("Profile", null,
      el("div", { class: "oe-inner oe-profileinner", "data-nodirty": "" },
        el("div", { class: "oe-help", text: "Your profile is shared with other players." }), box));
  };

  const tBgm = () => {
    const commentary = sw("Game Commentary Mode", ed.customize.bgmSafeMode);
    const playType = select("BGM Play Type", [[0, "None"], [1, "Sequential"], [2, "Random"]], ed.customize.bgmPlayMethod);
    let bgm = [...ed.customize.defaultBgm];
    const bgmList = el("div");
    const drawBgm = () => put(bgmList, ...(bgm.length ? bgm.map((id, i) => el("div", { class: "oe-note", text: `${i + 1}. ${nm("bgms", id, "BGM #" + id)}` })) : [el("div", { text: "No Entries" })]));
    drawBgm();
    const collect = () => ({ customize: fullCustomize({ bgmSafeMode: commentary.get(), bgmPlayMethod: playType.get(), defaultBgm: bgm }) });
    sections.push({ collect });
    return panel("Battle BGM", btn => save(btn, collect(), "Battle BGM saved."),
      el("div", { class: "oe-inner" }, commentary.node, playType.node,
        el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, exp("BGM Play List / Order", true, bgmList)),
          iconBtn("edit", "Edit BGM order", async () => { const r = await bgmOrder(bgm); if (r) { bgm = r; drawBgm(); } }, true))));
  };

  const tTitles = () => {
    const p = ed.profile;
    let title = p.titleTextId ?? 0;
    const titleBox = el("div");
    const custom = text("Custom text", p.titleCustom, { maxlength: 24 });
    const drawTitle = () => put(titleBox, picBox("Title", `titles/${title}.webp`, nm("titles", title, title ? "Title #" + title : "None"), async () => {
      const id = await pickOne({ title: "Change Title", current: title, noun: "title", asList: true, filterKey: "Category",
        rows: catRows("titles", Object.keys(ed.labels.titles || {}).concat([title])), search: textSearch,
        columns: [idCol, nameCol, { h: "Category", cell: r => r.Category || "" }, { h: "Clues", cell: r => [r.Clues, r.Clues2].filter(Boolean).join("\n") }, previewCol("titles")] });
      if (id != null) { title = id; drawTitle(); } }, 250));
    drawTitle();
    const slot = select("Title slot", [[0, "Main title"]], 0);
    const collect = () => ({ profile: { titleTextId: title, titleCustom: custom.get() } });
    sections.push({ collect });
    const subTitle = n => exp("Sub Title " + n, false, picBox("Title", null, "Not stored on this card", null, 250),
      el("p", { class: "oe-note", text: "The IB card has one title slot. Sub titles from an old card server are kept with the card but the game has no field for them." }));
    return panel("Titles", { save: btn => save(btn, collect(), "Titles saved."),
      reset: () => { title = 0; custom.input.value = ""; drawTitle(); } },
      slot.node,
      title ? null : el("div", { class: "oe-unset", text: "Not set" }),
      titleBox, custom.node, badgeBox(), subTitle(1), subTitle(2));
  };
  /** [2026-12-08] The card's badge, shown with its picture next to the title. Display only: the badge comes from play.
   *  [2026-12-08 ranks-badges] Always shown (with "No badge yet" at 0), with its points and the VS. Route Battle best
   *  records per difficulty. The game awards the badge (Route Battle rank); like Server-Infinite it can't be picked here. */
  const badgeBox = () => {
    const id = Number(ed.badge?.id ?? ed.profile?.badgeId ?? 0);
    const points = Number(ed.badge?.points ?? 0);
    const label = id > 0 ? ((ed.labels?.badges && ed.labels.badges[String(id)]) || ("Badge #" + id)) : "";
    const row = id > 0
      ? el("div", { class: "cardpic-badgerow" }, cpPic("badge", id, label, { width: 72 }), el("span", { class: "oe-name", text: label }))
      : el("div", { class: "oe-unset", text: "No badge yet" });
    const pts = el("div", { class: "cardpic-badgepoints" }, el("span", { class: "muted", text: "Badge points" }), el("b", { text: String(points) }));
    return el("div", { class: "oe-inner cardpic-badgebox" }, el("div", { class: "oe-ititle", text: "Badge" }), row, pts,
      el("p", { class: "oe-help", text: "Your badge is your VS. Route Battle rank. The game gives it to you as you play; it can't be picked here." }),
      routeRecords());
  };
  /** [2026-12-08 ranks-badges] Best VS. Route Battle records the game saved, one row per difficulty (read only). */
  const routeRecords = () => {
    const recs = Array.isArray(ed.routeRecords) ? ed.routeRecords : [];
    const n = (v) => (v ? String(v) : "—");
    const head = el("tr", {}, ...["Difficulty", "Stage 1", "Stage 2", "Stage 3", "Total"].map(h => el("th", { text: h })));
    const body = recs.length
      ? recs.map(r => el("tr", {}, el("td", { text: String(r.difficulty) }),
          ...(r.stages || []).slice(0, 3).map(st => el("td", { text: n(st.score) + " · " + n(st.time) })),
          el("td", { text: n(r.totalScore) + " · " + n(r.totalTime) })))
      : [el("tr", {}, el("td", { colspan: 5, class: "muted", text: "No Route Battle records yet." }))];
    return el("div", { class: "cardpic-routerecords" },
      el("div", { class: "oe-ititle", text: "VS. Route Battle best records" }),
      el("p", { class: "oe-help", text: "Best score · best clear time for each difficulty." }),
      el("div", { class: "scrollx" }, el("table", { class: "tbl" }, el("thead", {}, head), el("tbody", {}, ...body))));
  };

  const tGauge = () => {
    const p = ed.profile;
    let gauge = p.gaugeDesignId ?? 0;
    const gaugeBox = el("div");
    const drawGauge = () => put(gaugeBox, picBox("Gauge UI", `gauges/${gauge}.webp`, nm("gauges", gauge, "Gauge #" + gauge), async () => {
      const id = await pickOne({ title: "Change Gauge UI", current: gauge, noun: "gauge", size: 5, wide: true, asList: true,
        rows: catRows("gauges", Object.keys(ed.labels.gauges || {}).concat([gauge])), search: textSearch,
        columns: [idCol, nameCol, { h: "Clues", cell: r => r.Clues || "" }, previewCol("gauges", 340)],
        livePic: (id, r) => width(pic(`gauges/${id}.webp`, r?.Value || nm("gauges", id, "Gauge #" + id)), 880) });
      if (id != null) { gauge = id; drawGauge(); } }, 720));
    drawGauge();
    const collect = () => ({ profile: { gaugeDesignId: gauge } });
    sections.push({ collect });
    return panel("Gauge", { save: btn => save(btn, collect(), "Gauge saved."),
      reset: () => { gauge = 0; drawGauge(); } },
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Gauge UI" }), gaugeBox));
  };

  /** The old "Edit BGM Order" dialog: tick songs, then order them. */
  const bgmOrder = async current => {
    let picked = [...current];
    const order = el("div");
    const rows = catRows("bgms", Object.keys(ed.labels.bgm || {}).concat(current));
    const drawOrder = () => put(order, el("h4", { text: `Play order (${picked.length} / 16)` }), ...(picked.length ? picked.map((id, i) => el("div", { class: "row" },
      el("span", { text: `${i + 1}. ${nm("bgms", id, "BGM #" + id)}` }),
      el("button", { type: "button", class: "oe-text", text: "Up", disabled: i === 0, onclick: () => { [picked[i - 1], picked[i]] = [picked[i], picked[i - 1]]; drawOrder(); } }),
      el("button", { type: "button", class: "oe-text", text: "Down", disabled: i === picked.length - 1, onclick: () => { [picked[i + 1], picked[i]] = [picked[i], picked[i + 1]]; drawOrder(); } }),
      el("button", { type: "button", class: "oe-text", text: "Remove", onclick: () => { picked.splice(i, 1); drawOrder(); g.redraw(); } }))) : [el("p", { class: "oe-note", text: "No Entries" })]));
    const g = grid({ columns: [idCol, nameCol, { h: "Series", cell: r => r.Series || "" }, { h: "", cell: r => el("input", { type: "checkbox", "aria-label": "Play " + (r.Value || idOf(r)), checked: picked.includes(idOf(r)) }) }],
      rows: rows.filter(r => idOf(r) > 0), search: textSearch, pageSize: 10, selected: r => picked.includes(idOf(r)),
      onRow: r => { const id = idOf(r), i = picked.indexOf(id); if (i >= 0) picked.splice(i, 1); else if (picked.length < 16) picked.push(id); drawOrder(); } });
    drawOrder();
    return (await dialog("Edit BGM Order", el("div", {}, g.node, order))) ? picked : null;
  };

  const tNavigator = () => {
    const owned = new Map(ed.navigators.map(n => [n.id, n]));
    let ui = (ed.navigators.find(n => n.selected) || {}).id ?? 0;
    let battle = (ed.navigators.find(n => n.battle) || {}).id ?? 0;
    const costumes = Object.fromEntries(ed.navigators.map(n => [n.id, n.costume]));
    const naviRows = () => catRows("navis", ed.navigators.map(n => n.id)).filter(r => idOf(r) > 0);
    // one picker box for each navigator slot (menus, and in battle)
    const naviBox = (legend, get, set) => {
      const box = el("div");
      const draw = () => { const id = get(); put(box, el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, el("span", { class: "oe-legend", text: legend }),
        width(pic(`navis/${id}.webp`, id ? nm("navis", id) : "NOT SET"), 120), el("div", { class: "oe-name", text: id ? nm("navis", id) : "" })),
        iconBtn("edit", "Change " + legend, async () => {
          const pickedId = await pickOne({ title: "Change " + legend, current: get(), noun: "navigator", search: textSearch, size: 10, rows: [{ Id: 0, Value: "-" }].concat(naviRows()),
            columns: [idCol, { h: "Navigator", cell: r => el("div", { class: "oe-name" }, idOf(r) ? width(pic(`navis/${idOf(r)}.webp`, ""), 80) : null, el("div", { text: r.Value })) },
              { h: "Series", cell: r => r.Series || "" }, { h: "Seiyuu", cell: r => r.Seiyuu || "" }, { h: "On this card", cell: r => idOf(r) === 0 ? "" : owned.has(idOf(r)) ? "Yes" : "Added when saved" }] });
          if (pickedId != null) { set(pickedId); draw(); } }, true))); };
      draw();
      return box;
    };
    const uiBox = naviBox("UI Navigator", () => ui, v => { ui = v; });
    const battleBox = naviBox("In Battle Navigator", () => battle, v => { battle = v; });
    const advise = sw("Battle Advice", ed.navi?.advise);
    const notify = sw("Battle Alerts", ed.navi?.notify);
    const box = el("div", {}, uiBox, battleBox, advise.node, notify.node,
      el("p", { class: "oe-note", text: "The top navigator talks in the menus. The bottom one talks during a match. After you save, close the game and start it again, then insert your card." }));
    const rows = naviRows().filter(r => (r.Costumes || []).length > 1);
    const changed = new Map();
    const g = grid({ rows, search: textSearch, pageSize: 5, columns: [
      { h: "Navigator", cell: r => r.Value }, { h: "Series", cell: r => r.Series || "" }, { h: "Seiyuu", cell: r => r.Seiyuu || "" },
      { h: "Costume", cell: r => chips((r.Costumes || [{ Id: 0, Value: "Default" }]).map(c => ({ id: idOf(c), label: c.Value, img: `navis/${idOf(r)}_${idOf(c)}.webp` })),
        changed.get(idOf(r)) ?? costumes[idOf(r)] ?? 0, id => changed.set(idOf(r), id), 90) }] });
    const collect = () => ({ navi: { ui, battle, advise: advise.get(), notify: notify.get(), costumes: Object.fromEntries(changed) } });
    sections.push({ collect });
    const sv = btn => save(btn, collect(), "Navigator saved.");
    return el("div", {}, panel("Navigator", sv, box), panel("Navigator Alternative Costumes", sv, g.node));
  };

  let liveFavs = null;
  const BURSTS = [{ id: 2, label: "Shooting" }, { id: 0, label: "Extend" }, { id: 1, label: "Fighting" }].map(b => Object.assign(b, { img: `bursts/${b.id}.webp` }));
  const burstName = id => (BURSTS.find(b => b.id === +id) || { label: "Burst " + id }).label;
  const tFavourites = () => {
    let favs = ed.favorites.map(f => Object.assign({}, f, { bgm: [...f.bgm] }));
    const tb = el("tbody");
    const editFav = async (f, isNew) => {
      const w = Object.assign({ suitId: 0, skinId: 0, burstType: 2, bgm: [], bgmPlayMethod: 0 }, f, { bgm: [...(f.bgm || [])] });
      const suitBox = el("div");
      const drawSuit = () => put(suitBox, el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, el("span", { class: "oe-legend", text: "Mobile Suit" }),
        w.suitId ? width(pic(`mobile_suits/${w.suitId}.webp`, suitText(w.suitId)), 240) : el("div", { class: "oe-tile", text: "NOT SET" }), el("div", { class: "oe-name", text: w.suitId ? suitText(w.suitId) : "" })),
        iconBtn("edit", "Change mobile suit", async () => { const id = await pickSuit("Select Mobile Suit", w.suitId); if (id != null) { w.suitId = id; drawSuit(); } }, true)));
      drawSuit();
      const pm = select("Bgm Play Type", [[0, "None"], [1, "Sequential"], [2, "Random"]], w.bgmPlayMethod);
      const bl = el("div"); const drawBl = () => put(bl, ...(w.bgm.length ? w.bgm.map((id, i) => el("div", { class: "oe-note", text: `${i + 1}. ${nm("bgms", id, "BGM #" + id)}` })) : [el("div", { text: "No Entries" })])); drawBl();
      const ok = await dialog(isNew ? "Add Favorite Mobile Suit" : "Edit Favorite Mobile Suit", el("div", { class: "oe" }, suitBox,
        el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Burst Type" }), chips(BURSTS, w.burstType, id => w.burstType = id, 170)), pm.node,
        el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, exp("BGM Play List / Order", true, bl)), iconBtn("edit", "Edit BGM order", async () => { const r = await bgmOrder(w.bgm); if (r) { w.bgm = r; drawBl(); } }, true))),
        () => { if (!w.suitId) { banner("Pick a mobile suit first.", "warn"); return false; } w.bgmPlayMethod = pm.get(); });
      return ok ? w : null;
    };
    const draw = () => { liveFavs = favs; try { drawHeader(); } catch { }
      put(tb, ...(favs.length ? favs.map((f, i) => el("tr", {},
      el("td", {}, el("div", { class: "oe-ms" }, pic(`mobile_suits/${f.suitId}.webp`, nm("suits", f.suitId, "MS #" + f.suitId)), el("span", { text: nm("suits", f.suitId, "MS #" + f.suitId) }))),
      el("td", {}, el("div", { class: "oe-name" }, width(pic(`pilots/${f.suitId}_0.webp`, ""), 70), el("div", { text: C.byId?.suits?.get(f.suitId)?.Pilot || "" }))),
      el("td", {}, width(pic(`bursts/${f.burstType}.webp`, burstName(f.burstType)), 55)),
      el("td", {}, suitCost(f.suitId) ? costIcon(suitCost(f.suitId), 48, String(suitCost(f.suitId))) : el("span", { class: "muted", text: "—" })),
      el("td", {}, masteryChip(f.suitId) || el("span", { class: "muted", text: "—" })),
      el("td", {}, el("div", { class: "row" }, iconBtn("edit", "Edit", async () => { const w = await editFav(f); if (w) { favs[i] = w; draw(); } }, true),
        iconBtn("del", "Remove", () => { favs.splice(i, 1); draw(); }, true))))) : [el("tr", {}, el("td", { colspan: 6, class: "muted", text: "No Entries" }))])); };
    draw();
    const collect = () => ({ favorites: favs });
    sections.push({ collect });
    return panel("Favorite Mobile Suits", btn => save(btn, collect(), "Favorite suits saved."),
      el("div", { class: "row" }, el("button", { type: "button", class: "oe-btn", text: "Add Item", onclick: async () => {
        if (favs.length >= 10) { banner("Up to 10 favorite suits.", "warn"); return; } const w = await editFav({}, true); if (w) { favs.push(w); draw(); } } })),
      el("table", { class: "oe-tbl" }, el("thead", {}, el("tr", {}, ...["Mobile Suit", "Pilot", "Burst Type", "Cost", "Mastery", ""].map(h => el("th", { text: h })))), tb));
  };

  /** Pilot costumes and suit skins: every suit that has more than one, as image chips. */
  const altTab = (title, kind) => {
    const isSkin = kind === "skins";
    const cur = new Map((isSkin ? ed.skins.map(s => [s.suitId, s.skinId]) : ed.costumes.map(c => [c.suitId, c.costumeId])));
    // skins can be set for any suit; a pilot costume needs the suit's play record on the card
    const known = isSkin ? { has: () => true } : new Set(ed.costumes.map(c => c.suitId));
    const changed = new Map();
    let rows = (C.suits || []).filter(r => (r[isSkin ? "Skins" : "Costumes"] || []).length > 1);
    if (!rows.length) rows = [...cur.keys()].map(id => ({ Id: id, Value: nm("suits", id, "MS #" + id), [isSkin ? "Skins" : "Costumes"]: [{ Id: 0, Value: "Default" }, { Id: cur.get(id), Value: "#" + cur.get(id) }] }));
    const g = grid({ rows, search: textSearch, pageSize: 5, columns: [
      { h: "Mobile Suit", cell: r => r.Value }, { h: "Pilot", cell: r => r.Pilot || "" },
      ...(isSkin ? [] : [{ h: "Mastery", cell: r => masteryChip(idOf(r)) || el("span", { class: "muted", text: "—" }) }]),
      { h: isSkin ? "Skin" : "Costume", cell: r => known.has(idOf(r))
        ? chips((r[isSkin ? "Skins" : "Costumes"]).map(c => ({ id: idOf(c), label: c.Value, img: `${isSkin ? "ms_skins" : "pilots"}/${idOf(r)}_${idOf(c)}.webp` })),
          changed.get(idOf(r)) ?? cur.get(idOf(r)) ?? 0, id => changed.set(idOf(r), id), isSkin ? 120 : 80)
        : el("span", { class: "oe-note", text: "Play this suit once to unlock its setting" }) }] });
    const collect = () => changed.size ? (isSkin ? { skins: [...changed].map(([suitId, skinId]) => ({ suitId, skinId })) } : { costumes: [...changed].map(([suitId, costumeId]) => ({ suitId, costumeId })) }) : {};
    sections.push({ collect });
    return panel(title, btn => { const b = collect(); if (!Object.keys(b).length) { banner("Nothing changed.", "warn"); return; } save(btn, b, title + " saved."); }, g.node);
  };

  const SLOT_LABELS = ["Custom Message (Start)", "Up Verbal Message", "Down Verbal Message", "Left Verbal Message", "Right Verbal Message", "Custom Message (End)"];
  const stampRows = () => [{ Id: 0, Value: "Disable" }, { Id: 1, Value: "Using Customize Message Text" }]
    .concat((C.stamps || []).filter(r => idOf(r) > 1).map(r => Object.assign({}, r, { Id: idOf(r) < 10000 ? idOf(r) + 10000 : idOf(r) })));
  const stampName = id => id === 0 ? "Disable" : id === 1 ? "Using Customize Message Text" : ((C.stamps || []).find(r => (idOf(r) < 10000 ? idOf(r) + 10000 : idOf(r)) === id)?.Value ?? "Stamp #" + id);
  const tMessages = () => {
    const pos = select("Message Position", [[0, "Center"], [1, "Left Bottom"]], ed.controls.messagePosition);
    const allow = sw("Allow Receive Message", ed.profile.mute), auto = sw("Auto Command Message", ed.profile.commandMessageAuto);
    const tmpl = C.templates && !Array.isArray(C.templates) ? [].concat(C.templates.OpenTemplates || [], C.templates.BattleTemplates || [], C.templates.ResultTemplates || []) : [];
    const dl = el("datalist", { id: "oe-msg-templates" }, ...tmpl.map(t => el("option", { value: t })));
    const groups = { solo: "Solo Mode Message", team: "Team Mode Message", instantTeam: "Instant Team Mode Message" };
    const state = {};
    const groupNode = key => {
      const src = ed.messages[key] && ed.messages[key].length === 6 ? ed.messages[key] : SLOT_LABELS.map(() => ({ id: 0, text: "" }));
      state[key] = src.map(m => ({ id: m.id, text: m.text || "" }));
      return exp(groups[key], false, ...state[key].map((m, i) => {
        const input = el("input", { value: m.text, maxlength: 24, list: "oe-msg-templates", disabled: m.id !== 1, oninput: () => m.text = input.value });
        const show = el("div");
        const drawShow = () => { put(show, m.id > 1 ? width(pic(`stamps/${m.id}.webp`, ""), 200) : null, el("div", { class: "oe-name", text: stampName(m.id) })); input.disabled = m.id !== 1; };
        drawShow();
        return el("div", { class: "oe-grid2" }, field(SLOT_LABELS[i], input)[0], el("div", { class: "oe-box" }, show,
          iconBtn("edit", "Change stamp", async () => {
            const id = await pickOne({ title: "Change Stamp", current: m.id, noun: "stamp", rows: stampRows(), search: textSearch, size: 10,
              columns: [idCol, nameCol, { h: "Clues", cell: r => r.Clues || "" }, { h: "Preview", cell: r => idOf(r) > 1 ? width(pic(`stamps/${idOf(r)}.webp`, ""), 120) : "" }] });
            if (id != null) { m.id = id; drawShow(); } }, true)));
      }));
    };
    const body = el("div", {}, ...Object.keys(groups).map(groupNode));
    const collect = () => ({ messages: { solo: state.solo, team: state.team, instantTeam: state.instantTeam }, profile: { mute: allow.get(), commandMessageAuto: auto.get() }, controls: fullControls({ messagePosition: pos.get() }) });
    sections.push({ collect });
    return panel("Communication Message Config", btn => save(btn, collect(), "Messages saved."), dl, pos.node, allow.node, auto.node,
      el("div", { class: "oe-help", text: "Enabling this setting will ignore four verbal custom messages" }), body);
  };

  /** Tracker selector value <-> the card's (type, text id). Title selectors (type 9) use the main title. */
  const trackerOptions = () => (C.trackers && C.trackers.length ? C.trackers : [{ Id: 0, Type: 8, Value: "None" }]).map(t => [idOf(t), t.Value]);
  const trackerSel = t => { if (!t) return 0; const hit = (C.trackers || []).find(x => x.Type === t.type && (x.Type === 9 ? true : idOf(x) === t.textId)); return hit ? idOf(hit) : (t.type === 8 ? 0 : `${t.type}:${t.textId}`); };
  const trackerWire = sel => { const x = (C.trackers || []).find(r => idOf(r) === +sel); if (!x) return { type: 8, textId: 0 }; return x.Type === 9 ? { type: 9, textId: ed.profile.titleTextId || 0 } : { type: x.Type, textId: idOf(x) }; };
  const stickerEditor = (st, isSuit) => {
    const w = { background: st?.background ?? 0, effect: st?.effect ?? 0, pilotImage: !!st?.pilotImage, poses: [...(st?.poses || [])] };
    const pil = sw("Pilot Image Display", w.pilotImage);
    // [2026-12-07] cut-in uses the pilot image, so it only turns on while Pilot Image Display is on
    const cut = sw("Pilot Cut-in", !!st?.cutinImage && w.pilotImage);
    const cutBox = cut.node.querySelector("input");
    const syncCut = () => { const on = pil.get(); cutBox.disabled = !on; if (!on) cutBox.checked = false; };
    pil.node.querySelector("input").addEventListener("change", syncCut);
    syncCut();
    const bgBox = el("div"), fxBox = el("div");
    const pickArt = async (titleTxt, kind, prefix, cur) => pickOne({ title: titleTxt, current: cur, noun: "item", rows: catRows(kind, [cur]), search: textSearch, size: 10,
      columns: [idCol, nameCol, { h: "Category", cell: r => r.Category || "" }, { h: "Clues", cell: r => r.Clues || "" }, previewCol(prefix)] });
    const drawBg = () => put(bgBox, picBox("Sticker Background", `sticker/background/${w.background}.webp`, nm("stBg", w.background, w.background ? "#" + w.background : "None"),
      async () => { const id = await pickArt("Change Sticker Background", "stBg", "sticker/background", w.background); if (id != null) { w.background = id; drawBg(); } }, 300));
    const drawFx = () => put(fxBox, picBox("Sticker Effect", `sticker/effect/${w.effect}.webp`, nm("stFx", w.effect, w.effect ? "#" + w.effect : "None"),
      async () => { const id = await pickArt("Change Sticker Effect", "stFx", "sticker/effect", w.effect); if (id != null) { w.effect = id; drawFx(); } }, 300));
    drawBg(); drawFx();
    const trk = [0, 1, 2].map(i => select(`Sticker Tracker ${i + 1}`, trackerOptions(), trackerSel(st?.trackers?.[i])));
    const nodes = [pil.node, cut.node, el("div", { class: "oe-help", text: "Pilot Cut-in needs Pilot Image Display on." })];
    if (isSuit) {
      const r = C.byId?.suits?.get(st.suitId);
      const poses = (r?.Poses || []);
      const poseWrap = el("div", { class: "oe-chips" });
      const drawPoses = () => put(poseWrap, ...(poses.length ? poses.map(p => el("button", { type: "button", class: "oe-chip" + (w.poses.includes(idOf(p)) ? " on" : ""), "aria-pressed": String(w.poses.includes(idOf(p))),
        onclick: () => { const i = w.poses.indexOf(idOf(p)); if (i >= 0) w.poses.splice(i, 1); else w.poses.push(idOf(p)); drawPoses(); } },
        width(pic(`sticker/ms/${st.suitId}_${idOf(p)}.webp`, p.Value), 110), el("span", { text: p.Value }))) : [el("span", { class: "oe-note", text: "No pose list for this suit in the image folder." })]));
      drawPoses();
      nodes.push(el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Selected Poses" }), poseWrap));
    }
    nodes.push(el("div", { class: "oe-grid2" }, bgBox, fxBox), ...trk.map(t => t.node));
    const typed = v => typeof v === "string" && v.includes(":") ? { type: +v.split(":")[0], textId: +v.split(":")[1] } : null;
    return { nodes, collect: () => ({ suitId: st?.suitId ?? 0, background: w.background, effect: w.effect, pilotImage: pil.get(), cutinImage: pil.get() && cut.get(), poses: isSuit ? w.poses : undefined,
      trackers: trk.map((t, i) => typed(t.input.value) || trackerWire(t.get())) }) };
  };
  const tDefaultSticker = () => {
    const st = ed.stickers.find(s => s.suitId === 0) || { suitId: 0 };
    const e = stickerEditor(st, false);
    const collect = () => ({ stickers: [e.collect()] });
    sections.push({ collect, tab: 6 });
    return panel("Default Sticker", btn => save(btn, collect(), "Default sticker saved."), ...e.nodes);
  };
  let stickerSuit = null;
  const tSuitSticker = () => {
    const suits = ed.stickers.filter(s => s.suitId !== 0);
    if (stickerSuit == null) stickerSuit = suits[0]?.suitId ?? (ed.favorites[0]?.suitId ?? 1);
    const st = ed.stickers.find(s => s.suitId === stickerSuit) || { suitId: stickerSuit, trackers: [] };
    const e = stickerEditor(st, true);
    const collect = () => ({ stickers: [e.collect()] });
    sections.push({ collect });
    const pickBox = el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, el("span", { class: "oe-legend", text: "Selected Mobile Suit for Editing" }), el("div", { text: suitText(stickerSuit) })),
      iconBtn("edit", "Select mobile suit", async () => {
        const has = new Set(suits.map(s => s.suitId));
        const id = await pickSuit("Select Mobile Suit to Edit its Sticker", stickerSuit, [{ h: "Extra Sticker Pose", cell: r => String(Math.max(0, (r.Poses || []).length - 1)) }, { h: "Has sticker", cell: r => has.has(idOf(r)) ? "Yes" : "" }]);
        if (id != null) { stickerSuit = id; redraw(); } }, true));
    return panel("Mobile Suit Sticker", btn => save(btn, collect(), "Sticker saved."), pickBox, ...e.nodes);
  };

  const tTeams = () => {
    const box = el("div", {}, el("p", { class: "oe-note", text: "Loading teams…" }));
    (async () => {
      let t; try { t = await api("/api/card/teams"); } catch (err) { put(box, el("p", { class: "oe-note", text: err.message })); return; }
      if (t.enabled === false) { put(box, el("p", { class: "oe-note", text: "The operator turned teams off on this Client." })); return; }
      const open = (t.invites || []).find(i => i.mine && !i.joined);
      const code = text("Your partner code (the other person enters this under Join)", open ? open.code : "", { readonly: true });
      const join = text("Partner's code", "");
      const list = t.teams || [];
      const invites = new Map((t.invites || []).filter(i => i.joined).map(i => [i.teamId, i]));
      put(box, 
        el("div", { class: "row" }, el("button", { type: "button", class: "oe-btn", text: "Open Teams Page", onclick: () => window.exvs2OpenTeams?.() })),
        el("p", { class: "oe-note", text: "Teams now have their own page, like Friends. Open a team from the list to rename it, change its look, or delete it." }),
        exp("Your Information", false, text("Your User ID", t.friendId ?? "", { readonly: true }).node),
        el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Partner on another card server" }),
          el("p", { class: "oe-note", text: "One partner taps Create a code and sends that code to the other. The other partner types it under Partner's code and taps Join. Then open this tab again so the team appears on both sides. Both servers must point at the same matchmaker." }),
          el("div", { class: "oe-box" }, code.node, el("button", { type: "button", class: "oe-btn", text: "Create a code", onclick: e => busy(e.target, async () => { const r = await api("/api/card/teams/invite", {}); code.input.value = r.code || ""; }) })),
          el("div", { class: "oe-box" }, join.node, el("button", { type: "button", class: "oe-btn pink", text: "Join", onclick: e => busy(e.target, async () => { await api("/api/card/teams/join", { code: join.get().trim() }); banner("Joined the team."); redraw(); }) }))),
        el("table", { class: "oe-tbl" }, el("thead", {}, el("tr", {}, ...["Team", "Partner", "Partner pilot ID", "Points", "Online / Local"].map(h => el("th", { text: h })))),
          el("tbody", {}, ...(list.length ? list.map(x => el("tr", {}, el("td", { text: x.name || "" }), el("td", { text: x.partnerName || "" }), el("td", { text: x.partnerId ?? "" }),
            el("td", { text: x.points ?? 0 }), el("td", {}, el("span", { class: "pill " + (invites.has(x.id) ? "ok" : ""), text: invites.has(x.id) ? "Online tag" : x.imported ? "Imported" : "Local" })))) : [el("tr", {}, el("td", { colspan: 5, class: "muted", text: "No teams yet" }))]))),
        el("div", { class: "oe-note", text: `${list.length} teams` }));
    })();
    return panel("Teams", null, box);
  };

  const PAD = [["x", "X / □ Button"], ["y", "Y / △ Button"], ["a", "A / × Button"], ["b", "B / ○ Button"], ["lb", "LB / L1 Button"], ["rb", "RB / R1 Button"], ["lt", "LT / L2 Button"], ["rt", "RT / R2 Button"], ["lsb", "LSB / L3 Button"], ["rsb", "RSB / R3 Button"]];
  const tGamepad = () => {
    const c = ed.controls, gp = c.gamepad || {};
    const style = select("Operation Mode", [[0, "No Gamepad"], [1, "Lite Type"], [2, "Normal Type (Default)"], [3, "Normal Type (Custom)"]], c.gamePadStyle);
    const disp = select("Command Display", [[0, "None"], [1, "Arcade Button"], [2, "Operation Name"]], c.commandDispConfig);
    const opts = (C.pad && C.pad.length ? C.pad : ["Nothing"].map((v, i) => ({ Id: i, Value: v }))).map(o => [idOf(o), o.Value]);
    const keys = PAD.map(([k, l]) => [k, select(l, opts, gp[k] ?? 0)]);
    const collect = () => ({ controls: fullControls({ gamePadStyle: style.get(), commandDispConfig: disp.get(), gamepad: Object.fromEntries(keys.map(([k, s]) => [k, s.get()])) }) });
    sections.push({ collect });
    return panel("Gamepad Config", btn => save(btn, collect(), "Gamepad saved."), el("div", { class: "oe-gpad" }, style.node, disp.node, ...keys.map(([, s]) => s.node)));
  };

  const tTraining = () => {
    const t = Object.assign({ suitId: 1, burstType: 2, cpuLevel: 1, exBurstGauge: 0, damageDisplay: true, cpuAutoGuard: true, commandGuideDisplay: 0, armor: 0, cpuAutoHeal: false, exOverLimit: false, fastReload: false }, ed.training || {});
    const box = el("div");
    const drawSuit = () => put(box, el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, el("span", { class: "oe-legend", text: "CPU Mobile Suit" }),
      width(pic(`mobile_suits/${t.suitId}.webp`, suitText(t.suitId)), 300), el("div", { class: "oe-name", text: suitText(t.suitId) })),
      iconBtn("edit", "Change CPU mobile suit", async () => { const id = await pickSuit("CPU Mobile Suit", t.suitId); if (id != null) { t.suitId = id; drawSuit(); } }, true)));
    drawSuit();
    const lvl = select("CPU Level", ["STOP", "EASY", "NORMAL", "HARD", "EXTREME", "WALK", "AVOID", "JUMP(LOW)", "JUMP(MIDDLE)", "JUMP(HIGH)"].map((v, i) => [i, v]), t.cpuLevel);
    const exb = select("EX Burst Level", ["0%", "100%", "200%", "200%(R)", "200%(R) EX BURST X"].map((v, i) => [i, v]), t.exBurstGauge);
    const hint = select("Command Hint", [[0, "None"], [1, "Arcade Button"], [2, "Operation Name"]], t.commandGuideDisplay);
    const armor = select("Armor", ["100%", "50%", "33%", "25%", "20%"].map((v, i) => [i, v]), t.armor ?? 0, "\"Revive\" can only be selected in game");
    const dmg = sw("Damage Display", t.damageDisplay), guard = sw("CPU Auto Guard", t.cpuAutoGuard), heal = sw("CPU Auto Heal", t.cpuAutoHeal), over = sw("EX Over Limit", t.exOverLimit), fast = sw("Fast Reload", t.fastReload);
    const collect = () => ({ training: { suitId: t.suitId, burstType: t.burstType, cpuLevel: lvl.get(), exBurstGauge: exb.get(), commandGuideDisplay: hint.get(), armor: armor.get(),
      damageDisplay: dmg.get(), cpuAutoGuard: guard.get(), cpuAutoHeal: heal.get(), exOverLimit: over.get(), fastReload: fast.get() } });
    sections.push({ collect });
    return panel("Training Setting", btn => save(btn, collect(), "Training settings saved."), box,
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Burst Type" }), chips(BURSTS, t.burstType, id => t.burstType = id, 170)),
      el("div", { class: "oe-grid2" }, lvl.node, exb.node, hint.node, armor.node), el("div", { class: "oe-grid2" }, dmg.node, guard.node, heal.node, over.node, fast.node));
  };

  let stickerView = "default";
  const tStickers = () => {
    const defSt = ed.stickers.find(x => x.suitId === 0) || { suitId: 0 };
    const eDef = stickerEditor(defSt, false);
    const suits = ed.stickers.filter(x => x.suitId !== 0);
    if (stickerSuit == null) stickerSuit = suits[0]?.suitId ?? (ed.favorites[0]?.suitId ?? 1);
    const st = ed.stickers.find(x => x.suitId === stickerSuit) || { suitId: stickerSuit, trackers: [] };
    const eSuit = stickerEditor(st, true);
    const collect = () => ({ stickers: [eDef.collect(), eSuit.collect()] });
    sections.push({ collect });
    const pickBox = el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, el("span", { class: "oe-legend", text: "Selected Mobile Suit for Editing" }), el("div", { text: suitText(stickerSuit) })),
      iconBtn("edit", "Select mobile suit", async () => {
        const has = new Set(suits.map(x => x.suitId));
        const id = await pickSuit("Select Mobile Suit to Edit its Sticker", stickerSuit, [{ h: "Extra Sticker Pose", cell: r => String(Math.max(0, (r.Poses || []).length - 1)) }, { h: "Has sticker", cell: r => has.has(idOf(r)) ? "Yes" : "" }]);
        if (id != null) { stickerSuit = id; redraw(); } }, true));
    const pane = el("div");
    const draw = () => put(pane,
      el("div", { class: "oe-istabs", role: "tablist" },
        el("button", { type: "button", class: "oe-istab" + (stickerView === "default" ? " on" : ""), text: "Default", onclick: () => { stickerView = "default"; draw(); } }),
        el("button", { type: "button", class: "oe-istab" + (stickerView === "suit" ? " on" : ""), text: "Mobile suit", onclick: () => { stickerView = "suit"; draw(); } })),
      ...(stickerView === "default" ? eDef.nodes : [pickBox, ...eSuit.nodes]));
    draw();
    return panel("Stickers", btn => save(btn, collect(), "Stickers saved."), pane);
  };

  // VS. Route Battle: the CPU partner and the sortie options the cabinet reads on the next card insert.
  const tRouteBattle = () => {
    const rb = ed.routeBattle || { cpuSuitId: 0, burstType: 0, points: 0, optionsEnabled: false, options: [], catalog: [] };
    const catalog = Array.isArray(rb.catalog) ? rb.catalog : [];
    let suit = Number(rb.cpuSuitId) || 0;
    let burst = Number(rb.burstType) || 0;
    let equipped = (rb.options || []).map(Number).filter(id => catalog.some(o => o.id === id));
    const use = sw("Use sortie options", !!rb.optionsEnabled);
    const points = Number(rb.points) || 0;
    const costOf = id => Number((catalog.find(o => o.id === id) || {}).cost) || 0;
    const total = () => equipped.reduce((s, id) => s + costOf(id), 0);
    const effectLine = o => o.withGoodLuck ? `${o.effect} [${o.withGoodLuck}]` : o.effect;
    const suitBox = el("div");
    const drawSuit = () => put(suitBox, el("div", { class: "oe-box" }, el("div", { class: "oe-field" }, el("span", { class: "oe-legend", text: "CPU partner" }),
      suit ? width(pic(`mobile_suits/${suit}.webp`, suitText(suit)), 240) : el("div", { class: "oe-tile", text: "Not set" }),
      el("div", { class: "oe-name", text: suit ? suitText(suit) : "The cabinet picks a partner until you choose one." })),
      el("button", { type: "button", class: "oe-choose", text: "Change", onclick: async () => {
        const id = await pickSuit("CPU partner", suit);
        if (id != null) { suit = id; drawSuit(); } } })));
    drawSuit();
    const tiles = el("div", { class: "rb-grid" });
    const list = el("div", { class: "rb-equipped" });
    const totalNode = el("div", { class: "rb-total" });
    const drawOpts = () => {
      const used = total();
      totalNode.textContent = `Points used: ${used} pt`;
      totalNode.className = "rb-total" + (use.get() && used > points ? " over" : "");
      put(tiles, ...catalog.map(o => el("button", { type: "button", class: "rb-opt" + (equipped.includes(o.id) ? " on" : ""), "aria-pressed": String(equipped.includes(o.id)),
        onclick: () => {
          const i = equipped.indexOf(o.id);
          if (i >= 0) equipped.splice(i, 1);
          else if (equipped.length >= 3) { banner("Equip up to 3 sortie options.", "warn"); return; }
          else if (use.get() && total() + costOf(o.id) > points) { banner("You don't have enough points for that.", "warn"); return; }
          else equipped.push(o.id);
          drawOpts();
        } },
        el("b", { text: o.name }), el("span", { class: "rb-cost", text: o.cost + " pt" }), el("span", { class: "rb-eff", text: effectLine(o) }))));
      put(list, ...(equipped.length ? equipped.map(id => {
        const o = catalog.find(x => x.id === id) || { name: "Option " + id, cost: 0 };
        return el("div", { class: "rb-row" }, el("span", { text: o.name }), el("span", { class: "rb-cost", text: o.cost + " pt" }),
          el("button", { type: "button", class: "oe-text", text: "Remove", onclick: () => { equipped = equipped.filter(x => x !== id); drawOpts(); } }));
      }) : [el("p", { class: "oe-note", text: "No sortie options equipped." })]));
    };
    use.node.querySelector("input").addEventListener("change", drawOpts);
    drawOpts();
    const collect = () => ({ routeBattle: { cpuSuitId: suit, burstType: burst, optionsEnabled: use.get(), options: equipped } });
    sections.push({ collect });
    return panel("Route Battle", btn => save(btn, collect(), "Route Battle saved."),
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "CPU partner" }), suitBox,
        el("div", { class: "oe-ititle", text: "EX burst type" }), chips(BURSTS, burst, id => burst = id, 140)),
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Sortie options" }),
        el("div", { class: "rb-points" }, el("span", { text: "Points you have" }), el("b", { text: points + " pt" })),
        use.node, tiles, totalNode, list,
        el("p", { class: "oe-note", text: "Numbers in [brackets] apply while Good Luck is equipped." }),
        el("p", { class: "oe-help", text: "The cabinet may take an option off for one run: Class Down on difficulties 1–3, Reserve Gauge in time rental, and Good Luck when it would not change anything. A two-player route does not use sortie options." })));
  };

  // Legacy data only: Infinite Boost replaced Triad with VS. Route Battle. Keep the stored data reachable,
  // but do not advertise a working in-game partner editor. The legacy tab is revealed by its link or #triad.
  const legacyTriadHost = document.getElementById("triad-host");
  const playerListHost = document.getElementById("plcard-host");
  const tTriad = () => panel("Triad (legacy)", null,
    el("p", { class: "oe-help", text: "Infinite Boost uses VS. Route Battle instead of Triad. These are preserved legacy partner settings and course scores; they are not sent to the Infinite Boost game." }), legacyTriadHost);
  const BUILD = [tTitles, tGauge, tNavigator, () => altTab("Pilot costumes", "costumes"), () => altTab("MS skins", "skins"), tBgm, tStickers, tName, tFavourites, tMessages, tTraining, tGamepad, tPlayOptions, tRegion, tProfile, tConnection, tRouteBattle, tTriad];

  /** Read-only: what the old card server kept for this card that the game has no field for (sub titles, missions, ...). */
  const oldServerData = () => {
    const box = el("div");
    const d = el("details", { class: "oe-exp oe-old" }, el("summary", { text: "Kept from your old card server (read-only)" }), box);
    let loaded = false;
    d.addEventListener("toggle", async () => {
      if (!d.open || loaded) return; loaded = true;
      put(box, el("p", { class: "oe-note mo-loading", text: "Loading…" }));
      try {
        const o = await api("/api/card/oldserver");
        if (!o.sections.length) { put(box, el("p", { class: "oe-note", text: "Nothing kept from the old server for this card." })); return; }
        put(box, ...o.sections.map(sct => exp(`${sct.name} (${sct.rows} row${sct.rows === 1 ? "" : "s"})`, false,
          el("p", { class: "oe-note", text: "Kept with the card and " + sct.usedIn + "." }),
          sct.columns.length ? el("div", { class: "tablewrap" }, el("table", { class: "oe-tbl" }, el("thead", {}, el("tr", {}, ...sct.columns.map(cn => el("th", { text: cn })))),
            el("tbody", {}, ...sct.sample.map(r => el("tr", {}, ...r.map(x => el("td", { text: x }))))))) : el("p", { class: "oe-note", text: "No columns to show." }),
          sct.rows > sct.sample.length ? el("p", { class: "oe-note", text: `First ${sct.sample.length} rows shown.` }) : null)));
      } catch (err) { loaded = false; put(box, el("p", { class: "oe-note", text: err.message || String(err) })); }
    });
    return el("div", { class: "oe-panel" }, d,
      el("button", { type: "button", class: "ghost", text: "Open legacy Triad settings", onclick: () => pickTab(TABS.indexOf("Triad")) }));
  };

  // ---------------------------------------------------------------- page
  // [2026-12-02 face-lift] Layout ideas only (a card header, a grouped menu on the left with what each page is set to
  // now, one page at a time on the right); our own markup, words and VS Mobile colors. Same pages, same saves.
  const HELP = {
    "Titles": "The title shown under your name in matches and on your profile.",
    "Gauge": "The look of your health and boost gauges in battle.",
    "Navi": "Who talks in the menus, and who talks during a match.",
    "Pilot costumes": "Alternative costumes for the pilots of suits you've played.",
    "MS skins": "Alternative colors for mobile suits you've unlocked them for.",
    "Battle BGM": "The music played in your matches, and in what order.",
    "Stickers": "The sticker shown with your name before a match.",
    "Name": "Your pilot name and level. A new name shows after your next card insert.",
    "Favorite suits": "Suits at the top of your list on the select screen.",
    "Messages": "The quick messages you send to your partner during a match.",
    "Training": "The CPU and rules used when you practice in Training.",
    "Gamepad": "Which button does what when you play on a gamepad.",
    "Play options": "Lock-on marker color, radar and Quick Start.",
    "Region": "The region tag other players see next to your name.",
    "Profile": "See your profile as other players see it.",
    "Connection": "Who the matchmaker may pair you with.",
    "Route Battle": "The CPU partner who sorties with you, and the sortie options you take in.",
    "Triad": "Older Triad settings kept from earlier versions.",
  };
  const count = (n, one, many) => n ? `${n} ${n === 1 ? one : many}` : "";
  const SUMMARY = {
    "Titles": () => ed.profile.titleCustom || (ed.profile.titleTextId ? nm("titles", ed.profile.titleTextId, "Title #" + ed.profile.titleTextId) : "Default title"),
    "Gauge": () => ed.profile.gaugeDesignId ? nm("gauges", ed.profile.gaugeDesignId, "Gauge #" + ed.profile.gaugeDesignId) : "Standard gauge",
    "Navi": () => count((ed.navigators || []).length, "navigator", "navigators") || "Default navigator",
    "Pilot costumes": () => count((ed.costumes || []).length, "costume set", "costumes set") || "None set",
    "MS skins": () => count((ed.skins || []).length, "skin set", "skins set") || "None set",
    "Battle BGM": () => count((ed.customize.defaultBgm || []).length, "track", "tracks") || "Game default",
    "Stickers": () => count((ed.stickers || []).length, "sticker", "stickers") || "Default sticker",
    "Name": () => ed.name || "",
    "Favorite suits": () => count((ed.favorites || []).length, "suit", "suits") || "None yet",
    "Messages": () => "Solo, team and quick team",
    "Training": () => ed.training && ed.training.suitId ? suitText(ed.training.suitId) : "Default CPU",
    "Gamepad": () => "Style " + (ed.controls.gamePadStyle ?? 0),
    "Play options": () => "Quick Start " + (ed.profile.quickStart ? "on" : "off"),
    "Region": () => "Your region tag",
    "Profile": () => "As other players see it",
    "Connection": () => "Match preferences",
    "Route Battle": () => {
      const rb = ed.routeBattle || {};
      const suit = rb.cpuSuitId ? suitText(rb.cpuSuitId) : "No partner yet";
      const n = (rb.options || []).length;
      return suit + (rb.optionsEnabled && n ? ` · ${n} option${n === 1 ? "" : "s"}` : "");
    },
    "Triad": () => "Legacy",
  };
  const summary = t => { try { return (SUMMARY[t] && SUMMARY[t]()) || ""; } catch { return ""; } };

  // The card header above the editor (card.html #cardscope): emblem, level and what the card shows now.
  // Filled from the same data the editor uses; each fact opens its page.
  const drawHeader = () => {
    const emblem = document.getElementById("cardemblem");
    if (emblem) {
      const initials = (ed.name || "?").replace(/\s+/g, "").slice(0, 2).toUpperCase();
      const favs = liveFavs || ed.favorites || [];
      const fav = favs.find(f => f && +f.suitId > 0);
      if (fav && (window.exvs2GamePic || window.exvs2SuitPics)) {
        emblem.classList.add("has-suit");
        const label = suitText(fav.suitId);
        emblem.removeAttribute("aria-hidden");
        emblem.setAttribute("aria-label", label);
        emblem.replaceChildren(window.exvs2GamePic
          ? window.exvs2GamePic("suit", fav.suitId, label)
          : window.exvs2SuitPics(fav.suitId, label, { compact: true, showName: false, title: label }));
      } else {
        emblem.classList.remove("has-suit");
        emblem.setAttribute("aria-hidden", "true");
        emblem.removeAttribute("aria-label");
        emblem.replaceChildren();
        emblem.textContent = initials;
      }
    }
    const lvBox = document.getElementById("cardlevel");
    if (lvBox) {
      const lv = ed.level || { level: 1, exp: 0 }, need = 300;
      const bar = el("span", { class: "card-lvbar", role: "progressbar", "aria-label": "EXP", "aria-valuemin": 0, "aria-valuemax": need, "aria-valuenow": Math.min(lv.exp, need) }, el("i"));
      bar.firstChild.style.width = Math.min(100, 100 * lv.exp / need) + "%";
      put(lvBox, lv.level >= 1 && lv.level <= 1000 ? cpPic("playerLevel", lv.level, "Lv. " + lv.level, { width: 44 }) : null,
        el("b", { text: `Lv. ${lv.level}` }), bar, el("span", { class: "muted", text: `EXP ${lv.exp} / ${need}` }));
    }
    const facts = document.getElementById("cardfacts");
    if (facts) put(facts, ...["Titles", "Gauge", "Battle BGM", "Favorite suits"].map(t => el("button", { type: "button", class: "card-fact", title: "Change " + t,
      onclick: () => { pickTab(TABS.indexOf(t)); host?.scrollIntoView({ block: "start", behavior: "smooth" }); } },
      el("span", { class: "card-fact-k", text: t === "Titles" ? "Title" : t }), el("span", { class: "card-fact-v", text: summary(t) }))));
  };

  let imgState = null;
  const redraw = () => {
    sections.length = 0;
    // Reuse these nodes across tab redraws, including their event listeners and loaded values.
    document.getElementById("card-panels")?.append(playerListHost, legacyTriadHost);
    const built = BUILD.map(f => { const before = sections.length; let node; try { node = f(); } catch (err) { node = el("p", { class: "oe-note", text: "This section couldn't be drawn: " + err.message }); } return { node, parts: sections.slice(before) }; });
    // [2026-12-13] Player settings is listed above Customize (Justin). Items inside each group keep their order.
    const MENUS = [
      { id: "settings", label: "Player settings", note: "How you play", pages: ["Name", "Favorite suits", "Messages", "Training", "Route Battle", "Gamepad", "Play options", "Region", "Profile", "Connection", ...(TABS[tab] === "Triad" ? ["Triad"] : [])] },
      { id: "customize", label: "Customize", note: "How you look in battle", pages: ["Titles", "Gauge", "Navi", "Pilot costumes", "MS skins", "Battle BGM", "Stickers"] },
    ];
    const page = TABS[tab] || TABS[0];
    const menu = MENUS.find(m => m.pages.includes(page)) || MENUS[0];
    // Left: both groups at once, each page with what it's set to now. Phones: one scrolling row (CSS).
    const side = el("nav", { class: "oe-side", "aria-label": "Card settings" }, ...MENUS.map(m => el("div", { class: "oe-sgroup" + (m.id === menu.id ? " on" : "") },
      el("div", { class: "oe-sgroup-h" }, el("b", { text: m.label }), el("span", { text: m.note })),
      el("div", { class: "oe-slist", role: "tablist", "aria-label": m.label }, ...m.pages.map(t => {
        const i = TABS.indexOf(t), on = i === tab;
        return el("button", { type: "button", role: "tab", class: "oe-tab oe-sitem" + (on ? " on" : ""), "aria-selected": String(on), "aria-current": on ? "page" : null, onclick: () => pickTab(i) },
          el("span", { class: "oe-sitem-t", text: t }), el("span", { class: "oe-sitem-v", text: summary(t) }));
      })))));
    const saveAll = el("button", { type: "button", class: "oe-btn oe-saveall", text: "Save All", title: "Save every page's changes at once", onclick: e => busy(e.target, async () => {
      const merged = {}; for (const b of built) for (const s of b.parts) { if (s.before) await s.before(); const part = s.collect();
        for (const [k, v] of Object.entries(part)) merged[k] = (merged[k] && typeof v === "object" && !Array.isArray(v)) ? Object.assign({}, merged[k], v) : (Array.isArray(merged[k]) && Array.isArray(v) ? merged[k].concat(v) : v); }
      await save(null, merged, "All settings saved."); }) });
    const main = el("div", { class: "oe-main" },
      el("div", { class: "oe-pagehead" },
        el("div", { class: "oe-pagehead-t" },
          el("div", { class: "oe-crumb", text: menu.label }),
          el("h3", { class: "oe-vstitle", text: page }),
          HELP[page] ? el("p", { class: "oe-pagehelp", text: HELP[page] }) : null),
        saveAll),
      ed.inCab ? el("div", { class: "banner warn oe-incab" },
        el("span", { text: "This card is marked in use. If the cab is already closed, unlock it to edit." }),
        el("button", { type: "button", class: "oe-btn oe-unlock", text: "Unlock", onclick: ev => busy(ev.target, async () => { ed = await api("/api/card/unlock", {}); redraw(); }) })) : null,
      imgState && !imgState.available ? el("div", { class: "banner oe-incab", text: "Pictures and names come from your old card server's files. Set Settings > Image source folder (the old server's folder) to show them; until then you see text tiles." }) : null,
      el("div", { class: "oe-vscontent oe-pagebody" }, built[tab].node),
      el("p", { class: "oe-savenote", text: "Changes take effect the next time you insert your card. Only you can change this card." }));
    put(host, el("div", { class: "oe-layout" }, side, main), oldServerData());
    drawHeader();
    if (page === "Triad") window.exvs2CardPlay?.();
    // Phones show the menu as one scrolling row: bring the open page into that row without scrolling the page itself.
    const onItem = side.querySelector(".oe-sitem.on");
    if (onItem && side.scrollWidth > side.clientWidth + 1) side.scrollLeft = Math.max(0, onItem.offsetLeft - side.offsetLeft - 24);
  };

  // Shared with social.js (Friends / Teams in the same old-server look).
  window.exvs2Oe = { put, pic, width, field, text, select, sw, panel, exp, picBox, chips, grid, dialog, pickOne, idCol, nameCol, previewCol, textSearch, cat, iconBtn, svg, ICON, idOf,
    catalogs: async () => { if (!C.byId) C = await loadCatalogs(); return C; }, openTeamsTab: () => { window.exvs2OpenTeams?.(); } };

  window.exvs2OpenEditorTab = name => {
    if (!host) return;
    const i = TABS.indexOf(name);
    if (i < 0) return;
    pickTab(i);
    host.scrollIntoView({ block: "start" });
  };

  if (host) document.addEventListener("exvs2:editor", async e => {
    ed = e.detail;
    const ren = $("#renform"); if (ren) ren.hidden = true; const rh = $("#renhint"); if (rh) rh.hidden = true;   // the name is edited in General card info, like the old editor
    if (!imgState) { try { imgState = await api("/api/imagesource"); } catch { imgState = { available: false }; } }
    if (!C.byId) C = await loadCatalogs();
    redraw();
  });
})();
