"use strict";
// [2026-12-08] Settings search. A search box at the top of Settings filters as you type, across every Settings tab,
// including the tabs that open another page in a frame (Controls, Updates, Log).
// - Matches setting labels, their help text, section and tab names, and a few synonyms ("resolution" finds display
//   settings, "controller" finds pad and input settings). Case-insensitive; every word of the query must match.
// - While searching, the matching settings from all tabs are listed together in tab order. Non-matching settings and
//   empty sections are hidden, collapsed groups that hold a match are opened, and the matched text is highlighted.
// - Nothing matched: one line, "No settings match". Esc in the box or the X clears the search and brings back the tab
//   that was open. Searching never saves or changes a setting.
(() => {
  // ---- matching (pure; the tests load this part in Node) ----
  const SYNONYMS = [
    ["resolution", "display", "graphics"],
    ["controller", "pad", "gamepad", "joystick", "input", "controls", "keyboard"],
    ["language", "translation", "locale"],
    ["look", "theme", "skin", "appearance", "color"],
    ["animation", "animations", "motion"],
    ["sound", "audio", "volume"],
    ["update", "updates", "upgrade", "version"],
    ["backup", "backups", "back up", "restore"],
    ["password", "passphrase"],
    ["picture", "pictures", "image", "images"],
    ["log", "logs"],
    ["notification", "notifications"],
    ["network", "lan", "connection"],
    ["router", "upnp", "port forwarding"],
    ["replay", "replays"],
  ];
  const STOP = new Set(["a", "an", "the", "my", "of", "for", "to", "and", "or", "setting", "settings", "option", "options"]);
  const norm = s => String(s || "").normalize("NFKC").toLowerCase().replace(/\s+/g, " ").trim();
  const esc = s => s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  // A word matches a whole word, or a word plus a plural ending: "port" finds "ports", but "pad" doesn't find "padding"
  // and "input" doesn't find "XInput".
  // The other way too: the query "ports" finds "Discovery port".
  const stem = t => t.length > 3 && !/\s/.test(t) && /[^s]s$/.test(t) ? t.slice(0, -1) : t;
  const wordRe = t => new RegExp("(^|[^\\p{L}\\p{N}])" + esc(stem(t)) + "(e?s)?(?=$|[^\\p{L}\\p{N}])", "u");
  const has = (text, t) => wordRe(t).test(text);
  const expand = t => {
    const out = new Set([t]);
    for (const g of SYNONYMS) if (g.includes(t)) for (const w of g) out.add(w);
    return [...out];
  };
  const tokens = q => {
    const all = norm(q).split(" ").filter(Boolean);
    const kept = all.filter(t => !STOP.has(t));
    return kept.length ? kept : all;
  };
  // The words (query words and their synonyms) that occur in the text, or null when some query word is missing.
  const hits = (text, q) => {
    const t = norm(text), toks = tokens(q);
    if (!toks.length) return null;
    const found = [];
    for (const tok of toks) {
      const alts = expand(tok).filter(a => has(t, a));
      if (!alts.length) return null;
      found.push(...alts);
    }
    return [...new Set(found)];
  };
  const matches = (text, q) => hits(text, q) !== null;
  const core = { norm, tokens, expand, hits, matches, stem };
  if (typeof module !== "undefined" && module.exports) module.exports = core;
  if (typeof window === "undefined" || typeof document === "undefined") return;
  window.exvs2SettingsSearchCore = core;

  if (document.body?.dataset.page !== "settings") return;
  const api = window.exvs2SettingsTabs;
  const main = document.querySelector("main");
  const layout = main && main.querySelector(".stabs-layout"), panel = main && main.querySelector(".stabpanel");
  if (!api || !layout || !panel) return;
  const TABS = api.tabs;
  const tabName = id => (TABS.find(t => t.id === id) || {}).text || "";
  const tabOrder = id => { const i = TABS.findIndex(t => t.id === id); return i < 0 ? 99 : i; };
  const frameHost = panel.querySelector(".stabframe-host");
  const saveRow = document.getElementById("saverow"), saveMsg = document.getElementById("savemsg");
  const make = (tag, attrs = {}, ...kids) => {
    const n = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs)) {
      if (v === null || v === undefined || v === false) continue;
      if (k === "text") n.textContent = v; else if (k === "hidden") n.hidden = !!v; else n.setAttribute(k, v === true ? "" : v);
    }
    for (const k of kids.flat()) if (k !== null && k !== undefined) n.append(k);
    return n;
  };

  // ---- search box ----
  const input = make("input", { type: "search", id: "ssearchq", autocomplete: "off", spellcheck: "false", placeholder: "Search settings",
    "aria-label": "Search settings", "aria-describedby": "ssearchstatus" });
  const clearBtn = make("button", { type: "button", class: "ssearch-clear", "aria-label": "Clear search", title: "Clear search (Esc)", text: "\u2715", hidden: true });
  const status = make("p", { class: "ssearch-status", id: "ssearchstatus", role: "status", "aria-live": "polite" });
  const box = make("div", { class: "ssearch", "data-nodirty": "", role: "search" },
    make("div", { class: "ssearch-field" }, make("span", { class: "ssearch-ico", "aria-hidden": "true" }), input, clearBtn), status);
  (main.querySelector(".stabs-pick") || layout).before(box);

  // ---- blocks: one setting = its control (or text) plus the help text right under it ----
  const HEAD = "h2,h3,h4,legend";
  const SKIP = "script,style,template,h1,.lmpv-back,.ss-tabchip";
  const CONTROL = "input,select,textarea,button,a.btn";
  const isHint = n => n.matches("p,small,ul.hint") && !n.querySelector(CONTROL);
  const isStruct = n => n.matches("details,fieldset,section,dialog") ||
    (n.matches("div") && !n.matches(".row") && !!n.querySelector(":scope > label, :scope > details, :scope > fieldset, :scope > section, :scope > h3, :scope > div, :scope > p, :scope > .hookopt"));
  const textOf = els => els.map(e => e.textContent || "").join(" ").replace(/\s+/g, " ").trim();

  // Items: { type: "block", els, head, groups } or { type: "group", node, title, items }
  function scan(container) {
    const out = [];
    const kids = [...container.children];
    let head = null;
    for (let i = 0; i < kids.length; i++) {
      const n = kids[i];
      if (n.matches(SKIP)) continue;
      if (n.matches(HEAD)) { if (!n.matches("h2")) head = n; n._ssHead = true; continue; }
      if (n.matches("summary")) continue;
      if (isStruct(n)) {
        // a group's name: a <details> summary, or an h3/legend that is its first element
        const first = [...n.children].find(c => !c.matches(SKIP));
        const title = n.matches("details") ? n.querySelector(":scope > summary") : (first && first.matches("h3,h4,legend") ? first : null);
        out.push({ type: "group", node: n, title, items: scan(n) });
        continue;
      }
      const els = [n];
      while (i + 1 < kids.length && isHint(kids[i + 1])) els.push(kids[++i]);
      out.push({ type: "block", els, head });
    }
    return out;
  }
  const eachBlock = (items, fn, groups = []) => {
    for (const it of items) {
      if (it.type === "block") fn(it, groups);
      else eachBlock(it.items, fn, [...groups, it]);
    }
  };

  // [2026-12-13] Game folders left Settings (it opens Cabs now), so per-cab settings are listed in their own card that
  // links to Cabs, under the Cab Settings tab each one is on (Play, Card & Network, Advanced).
  const CAB_SETTINGS = [
    ["Play", "Cab display mode"], ["Play", "Cab resolution"], ["Play", "Cab frame limit"], ["Play", "Cab opening screens"],
    ["Play", "VSync on"], ["Play", "Gamepad play"], ["Play", "Input delay"],
    ["Card & Network", "TERMINAL No. (seat)"], ["Card & Network", "This cab's address"],
    ["Advanced", "LM resolution"], ["Advanced", "LM display mode"], ["Advanced", "LM frame limit"], ["Advanced", "LM opening screens"],
    ["Advanced", "Real LM IP"], ["Advanced", "Full dev menu"], ["Advanced", "Online matching ID"], ["Advanced", "Card server address"],
  ].map(([where, label]) => ({ label, where: "Cab Settings › " + where }));

  // ---- state ----
  let active = false, before = null, query = "", frameView = null;   // frameView: page tab shown on its own after a jump
  const openedDetails = new Map();
  const revealed = new Set();
  const pages = new Map();       // tab id -> blocks parsed from the fetched page
  const pageCards = new Map();   // tab id -> result card
  let panelOrder = null;

  const sections = () => [...panel.querySelectorAll(":scope > section[data-stab]")];
  const hide = n => n && n.classList.add("ss-hide");
  const show = n => n && n.classList.remove("ss-hide");

  async function loadPages() {
    await Promise.all(TABS.filter(t => t.page).map(async t => {
      if (pages.has(t.id)) return;
      try {
        const r = await fetch(t.page + "?embed=1", { credentials: "same-origin" });
        if (!r.ok) return;
        const doc = new DOMParser().parseFromString(await r.text(), "text/html");
        const m = doc.querySelector("main");
        if (m) pages.set(t.id, scan(m));
      } catch { }
    }));
    if (active) apply();
  }

  // ---- highlight (CSS Custom Highlight API: no DOM changes, so translations stay whole) ----
  const HL = "ss-hit";
  const canHL = typeof CSS !== "undefined" && !!CSS.highlights && typeof Highlight !== "undefined";
  const hlDocs = new Set();
  function clearHighlights() {
    for (const d of hlDocs) { try { d.defaultView.CSS.highlights.delete(HL); } catch { } }
    hlDocs.clear();
    document.querySelectorAll(".ss-mark").forEach(n => n.classList.remove("ss-mark"));
  }
  function highlightIn(roots, needles) {
    if (!needles || !needles.length) return;
    for (const root of roots) {
      if (!root) continue;
      const doc = root.ownerDocument;
      const walker = doc.createTreeWalker(root, NodeFilter.SHOW_TEXT, {
        acceptNode: t => {
          const p = t.parentElement;
          if (!p || !t.data.trim() || p.closest("script,style,textarea,option,.ss-tabchip,.ss-count")) return NodeFilter.FILTER_REJECT;
          if (t.parentElement.closest(".ss-hide")) return NodeFilter.FILTER_REJECT;
          return NodeFilter.FILTER_ACCEPT;
        },
      });
      const ranges = [];
      for (let t = walker.nextNode(); t; t = walker.nextNode()) {
        const low = t.data.toLowerCase();
        if (low.length !== t.data.length) continue;
        for (const n0 of needles) {
          const n = stem(n0);
          let from = 0, at;
          while ((at = low.indexOf(n, from)) >= 0) {
            let end = at + n.length;
            from = end;
            const prev = at > 0 ? low[at - 1] : "";
            if (/[\p{L}\p{N}]/u.test(prev)) continue;   // only from the start of a word
            const plural = n.length >= 3 ? /^(e?s)(?=$|[^\p{L}\p{N}])/u.exec(low.slice(end)) : null;
            if (plural) end += plural[1].length;          // highlight "ports" for "port" too
            else if (/[\p{L}\p{N}]/u.test(low[end] || "")) continue;
            if (canHL) { const r = doc.createRange(); r.setStart(t, at); r.setEnd(t, end); ranges.push(r); }
            else t.parentElement.classList.add("ss-mark");
          }
        }
      }
      if (canHL && ranges.length) {
        try {
          const reg = doc.defaultView.CSS.highlights;
          const old = reg.get(HL);
          reg.set(HL, new Highlight(...(old ? [...old] : []), ...ranges));
          hlDocs.add(doc);
        } catch { }
      }
    }
  }

  // ---- collapsed / mode-specific ancestors ----
  function modeHidden(e) {
    const b = e.ownerDocument.body;
    for (const m of ["relay", "official", "lite", "custom", "standin"])
      if (e.classList.contains(m + "only") && !b.classList.contains(m)) return true;
    return false;
  }
  function openAncestors(node, stop) {
    for (let e = node.parentElement; e && e !== stop; e = e.parentElement) {
      if (e.matches("details") && !e.open) { if (!openedDetails.has(e)) openedDetails.set(e, false); e.open = true; }
      if (modeHidden(e)) { e.classList.add("ss-reveal"); revealed.add(e); }
    }
  }

  // ---- enter / leave search mode ----
  function enter() {
    if (active) return;
    active = true;
    before = api.current();
    panelOrder = [...panel.children];
    document.body.classList.add("ss-on");
    loadPages();
  }
  function restoreDom() {
    clearHighlights();
    panel.querySelectorAll(".ss-hide").forEach(show);
    revealed.forEach(n => n.classList.remove("ss-reveal")); revealed.clear();
    for (const [d, was] of openedDetails) d.open = was;
    openedDetails.clear();
    panel.querySelectorAll(".ss-tabchip").forEach(n => n.remove());
    for (const c of pageCards.values()) c.remove();
    pageCards.clear();
    const none = panel.querySelector(":scope > .ss-none-msg"); if (none) none.remove();
    if (panelOrder) { panelOrder.filter(n => n.isConnected).forEach(n => panel.append(n)); }
    main.querySelectorAll(".stabs a .ss-count").forEach(n => n.remove());
    main.querySelectorAll(".stabs a.ss-none").forEach(n => n.classList.remove("ss-none"));
  }
  function leave() {
    if (!active) return;
    active = false;
    frameView = null;
    document.body.classList.remove("ss-on");
    restoreDom();
    panelOrder = null;
    status.textContent = "";
    clearBtn.hidden = true;
    const cur = api.current();
    api.open(before && cur !== before ? before : cur, false);   // the tab's own show/hide (sections, frame, Save row)
    before = null;
  }

  // ---- chips: which tab a listed section belongs to ----
  function chipFor(sec, tab) {
    let chip = sec.querySelector(":scope > .ss-tabchip");
    if (!chip) {
      chip = make("p", { class: "ss-tabchip" });
      sec.prepend(chip);
    }
    if (chip.dataset.tab !== tab) { chip.replaceChildren(tabLink(tab, tabName(tab))); chip.dataset.tab = tab; }
    // The section's own heading already names it: no second label saying the same.
    const h2 = sec.querySelector(":scope > h2");
    chip.classList.toggle("ss-hide", !!h2 && norm(h2.textContent) === norm(tabName(tab)));
    return chip;
  }
  function tabLink(tab, text) {
    const a = make("a", { href: "/settings/" + tab, text });
    a.addEventListener("click", e => { if (e.button || e.metaKey || e.ctrlKey || e.shiftKey) return; e.preventDefault(); jumpToTab(tab); });
    return a;
  }

  // ---- matching inside one section ----
  const groupText = g => {
    if (g.title) return g.title.textContent;
    if (g.node.matches("dialog")) { const h = g.node.querySelector("h2"); return h ? h.textContent : ""; }
    return "";
  };
  function sectionTitle(sec) {
    const h2 = sec.querySelector(":scope > h2");
    return (h2 ? h2.textContent : "") + " " + tabName(sec.dataset.stab);
  }
  function filterSection(sec, q, counts) {
    const items = scan(sec);
    const secNeedles = hits(sectionTitle(sec), q);
    const shownHeads = new Set(), hiddenHeads = new Set();
    let shown = 0;
    eachBlock(items, (b, groups) => {
      const own = textOf(b.els) + " " + (b.head ? b.head.textContent : "") + " " + groups.map(groupText).join(" ");
      const ownNeedles = hits(own, q);
      const ok = !!secNeedles || !!ownNeedles;
      b.els.forEach(ok ? show : hide);
      if (b.head) (ok ? shownHeads : hiddenHeads).add(b.head);
      if (!ok) return;
      shown++;
      openAncestors(b.els[0], sec);
      highlightIn(b.els, secNeedles && !ownNeedles ? secNeedles : ownNeedles);
      if (b.head && ownNeedles) highlightIn([b.head], ownNeedles);
    });
    // groups: hide when nothing inside is shown
    const walkGroups = list => {
      for (const it of list) {
        if (it.type !== "group") continue;
        walkGroups(it.items);
        let any = false;
        eachBlock(it.items, b => { if (!b.els[0].classList.contains("ss-hide")) any = true; });
        if (any) show(it.node); else hide(it.node);
      }
    };
    walkGroups(items);
    shownHeads.forEach(h => { show(h); hiddenHeads.delete(h); });
    hiddenHeads.forEach(hide);
    const h2 = sec.querySelector(":scope > h2");
    if (h2 && secNeedles) highlightIn([h2], secNeedles);
    if (shown) {
      show(sec);
      counts.set(sec.dataset.stab, (counts.get(sec.dataset.stab) || 0) + shown);
      chipFor(sec, sec.dataset.stab);
    } else hide(sec);
    return shown;
  }

  // ---- page tabs (frames) ----
  function labelOf(b) {
    const first = b.els[0];
    const lab = first.matches("label,.hookopt") ? first : first.querySelector("label,.hookopt,h2,h3,summary");
    const src = lab || first;
    const clone = src.cloneNode(true);
    clone.querySelectorAll("input,select,textarea,button,.pill,option").forEach(x => x.remove());
    let t = (clone.textContent || "").replace(/\s+/g, " ").trim();
    if (!t) { const a = src.matches("[aria-label]") ? src : src.querySelector("[aria-label]"); t = a ? a.getAttribute("aria-label") : ""; }
    return t;
  }
  function pageMatches(t, q) {
    const out = [], seen = new Set();
    const add = (label, where) => { const k = norm(label); if (!k || k.length > 90 || seen.has(k)) return; seen.add(k); out.push({ label, where }); };
    const tabHit = matches(t.text, q);
    let items = null;
    const fr = frameHost && frameHost.querySelector("iframe");
    if (fr && api.current() === t.id) { try { const m = fr.contentDocument && fr.contentDocument.querySelector("main"); if (m) items = scan(m); } catch { } }
    if (!items) items = pages.get(t.id) || null;
    if (items) eachBlock(items, (b, groups) => {
      const own = textOf(b.els) + " " + (b.head ? b.head.textContent : "") + " " + groups.map(groupText).join(" ");
      if (!hits(own, q)) return;
      const lab = labelOf(b);
      const where = b.head && norm(b.head.textContent) !== norm(lab) ? b.head.textContent.trim() : "";
      add(lab, where);
    });
    if (!out.length && tabHit) add(t.text, "");
    return out;
  }
  function pageCard(t, found) {
    let card = pageCards.get(t.id);
    if (!card) { card = make("section", { class: "card ss-page", "data-ss-tab": t.id }); pageCards.set(t.id, card); panel.append(card); }
    const list = make("ul", { class: "ss-snips" });
    for (const f of found) {
      const btn = make("button", { type: "button", class: "ss-jump" }, make("span", { class: "ss-jump-label", text: f.label }),
        f.where ? make("span", { class: "ss-jump-where", text: f.where }) : null);
      btn.addEventListener("click", () => jumpToTab(t.id, f.label));
      list.append(make("li", {}, btn));
    }
    const hint = make("p", { class: "hint ss-page-hint", text: "Opens the " + t.text + " tab." });
    const sig = JSON.stringify(found);
    if (card.dataset.sig !== sig || card.dataset.q !== query) {
      card.replaceChildren(make("p", { class: "ss-tabchip" }, tabLink(t.id, t.text)), list, hint);
      card.dataset.sig = sig; card.dataset.q = query;
    } else {
      for (const li of card.querySelectorAll(".ss-snips > li")) highlightIn([li], hits(li.textContent, query));
    }
    for (const li of list.children) highlightIn([li], hits(li.textContent, query));
    return card;
  }

  // Per-cab settings live on Cabs (pick a cab, then Cab Settings); these rows link there.
  function cabCard(found) {
    let card = pageCards.get("cabs");
    if (!card) { card = make("section", { class: "card ss-page", "data-ss-tab": "cabs" }); pageCards.set("cabs", card); panel.append(card); }
    const sig = JSON.stringify(found);
    if (card.dataset.sig !== sig || card.dataset.q !== query) {
      const list = make("ul", { class: "ss-snips" });
      for (const f of found) list.append(make("li", {}, make("a", { class: "ss-jump", href: "/cabs" },
        make("span", { class: "ss-jump-label", text: f.label }), make("span", { class: "ss-jump-where", text: f.where }))));
      card.replaceChildren(make("p", { class: "ss-tabchip" }, make("a", { href: "/cabs", text: "Cabs" })), list,
        make("p", { class: "hint ss-page-hint", text: "Opens Cabs. Pick a cab, then Cab Settings." }));
      card.dataset.sig = sig; card.dataset.q = query;
    }
    for (const li of card.querySelectorAll(".ss-snips > li")) highlightIn([li], hits(li.textContent, query));
    return card;
  }

  // ---- apply ----
  let applying = false;
  function apply() {
    if (!active || applying) return;
    applying = true;
    try {
      clearHighlights();
      const q = query;
      const counts = new Map();
      let total = 0;
      const listed = [];
      for (const sec of sections()) {
        const n = filterSection(sec, q, counts);
        if (n) { listed.push(sec); total += n; }
      }
      for (const t of TABS.filter(t => t.page)) {
        const found = pageMatches(t, q);
        const card = pageCards.get(t.id);
        if (found.length) {
          const c = pageCard(t, found);
          show(c); listed.push(c);
          counts.set(t.id, found.length); total += found.length;
        } else if (card) hide(card);
      }
      const cabHits = CAB_SETTINGS.filter(c => matches(c.label + " " + c.where, q));
      if (cabHits.length) { const c = cabCard(cabHits); show(c); listed.push(c); total += cabHits.length; }
      else if (pageCards.get("cabs")) hide(pageCards.get("cabs"));
      listed.sort((a, b) => tabOrder(a.dataset.stab || a.dataset.ssTab) - tabOrder(b.dataset.stab || b.dataset.ssTab));
      // Move nodes only when the order differs, so the observer below doesn't see our own moves and re-run.
      const tail = [frameHost, saveRow, saveMsg].filter(Boolean);
      const want = [...listed, ...tail];
      const have = [...panel.children].filter(n => want.includes(n));
      if (have.length !== want.length || want.some((n, i) => have[i] !== n)) want.forEach(n => panel.append(n));

      // A jump to a page tab shows that page's frame, filtered; otherwise the combined list.
      const fr = frameHost && frameHost.querySelector("iframe");
      if (frameView && fr && api.current() === frameView) {
        listed.forEach(hide);
        show(frameHost);
        filterFrame(fr);
      } else {
        frameView = null;
        if (frameHost) hide(frameHost);
      }

      const noSave = new Set(["language", "export", "hook"]);
      const wantsSave = !frameView && listed.some(s => s.dataset.stab && !noSave.has(s.dataset.stab));
      if (saveRow) saveRow.classList.toggle("ss-hide", !wantsSave);
      if (saveMsg) saveMsg.classList.toggle("ss-hide", !wantsSave);

      // "No settings match" is the one status line under the search box.

      tabBadges(counts);
      clearBtn.hidden = !input.value;
      const msg = !total ? "No settings match" : total === 1 ? "1 setting matches" : total + " settings match";
      if (status.textContent !== msg) status.textContent = msg;
    } finally { applying = false; }
  }

  let jumpNeedle = null;
  function jumpToTab(tab, needle) {
    const t = TABS.find(x => x.id === tab);
    jumpNeedle = needle || null;
    if (t && t.page) {
      frameView = tab;
      api.open(tab, true);
      apply();
      const fr = frameHost && frameHost.querySelector("iframe");
      if (fr) { fr.addEventListener("load", () => setTimeout(() => { if (active) apply(); }, 300), { once: true }); setTimeout(() => { if (active && frameView) apply(); }, 1500); }
    } else {
      frameView = null;
      apply();
      const sec = sections().find(s => s.dataset.stab === tab && !s.classList.contains("ss-hide")) ||
        [...pageCards.values()].find(c => c.dataset.ssTab === tab);
      if (sec) sec.scrollIntoView({ block: "start", behavior: "smooth" });
    }
  }
  function filterFrame(fr) {
    let doc; try { doc = fr.contentDocument; } catch { return; }
    const m = doc && doc.querySelector("main"); if (!m) return;
    const q = query, t = TABS.find(x => x.id === frameView);
    const tabHit = t && matches(t.text, q);
    const items = scan(m);
    const heads = new Map();
    eachBlock(items, (b, groups) => {
      const own = textOf(b.els) + " " + (b.head ? b.head.textContent : "") + " " + groups.map(groupText).join(" ");
      const n = hits(own, q);
      const ok = tabHit || !!n;
      b.els.forEach(ok ? show : hide);
      if (b.head) heads.set(b.head, (heads.get(b.head) || false) || ok);
      if (ok) { openAncestors(b.els[0], m); if (n) highlightIn(b.els, n); }
    });
    heads.forEach((ok, h) => ok ? show(h) : hide(h));
    if (jumpNeedle) {
      const want = norm(jumpNeedle);
      const target = [...m.querySelectorAll("label,.hookopt,h2,h3,summary")].find(x => norm(x.textContent).includes(want));
      if (target) target.scrollIntoView({ block: "center" });
      jumpNeedle = null;
    }
  }

  function tabBadges(counts) {
    main.querySelectorAll(".stabs a[data-stab]").forEach(a => {
      const n = counts.get(a.dataset.stab) || 0;
      a.classList.toggle("ss-none", !n);
      let c = a.querySelector(".ss-count");
      if (n) { if (!c) { c = make("span", { class: "ss-count", "aria-hidden": "true" }); a.append(c); } if (c.textContent !== String(n)) c.textContent = String(n); }
      else if (c) c.remove();
    });
  }

  // Left list: while searching, a click shows that tab's matches (no history entry).
  layout.addEventListener("click", e => {
    const a = e.target.closest && e.target.closest(".stabs a[data-stab]");
    if (!a || !active || e.button || e.metaKey || e.ctrlKey || e.shiftKey) return;
    e.preventDefault(); e.stopPropagation();
    jumpToTab(a.dataset.stab);
  }, true);
  const pickSel = main.querySelector(".stabs-pick");
  if (pickSel) pickSel.addEventListener("change", e => {
    if (!active) return;
    e.stopImmediatePropagation();
    jumpToTab(pickSel.value);
  }, true);

  // ---- input ----
  let debounce = 0;
  function onInput() {
    input.value = input.value.replace(/^\s+/, "");
    query = input.value;
    frameView = null;
    if (!norm(query)) { leave(); return; }
    enter();
    apply();
  }
  input.addEventListener("input", () => { clearTimeout(debounce); debounce = setTimeout(onInput, 60); });
  input.addEventListener("keydown", e => {
    if (e.key === "Escape" && input.value) {
      const pv = document.getElementById("lmpreview");
      if (pv && !pv.hidden) return;
      e.preventDefault(); e.stopPropagation();
      input.value = ""; onInput();
    } else if (e.key === "Enter") {
      e.preventDefault();
      const first = [...panel.children].find(s => s.matches("section[data-stab],.ss-page") && !s.classList.contains("ss-hide"));
      if (first) first.scrollIntoView({ block: "start", behavior: "smooth" });
    }
  });
  clearBtn.addEventListener("click", () => { input.value = ""; onInput(); input.focus(); });

  // Content added later by script (hook options, pickers, LM mode) is filtered too while searching.
  let moTimer = 0;
  const ours = n => n.nodeType === 1 && n.matches(".ss-count,.ss-tabchip,.ss-page");
  new MutationObserver(muts => {
    if (!active || applying) return;
    if (muts.every(m => m.target.closest?.(".ssearch") || [...m.addedNodes, ...m.removedNodes].every(ours))) return;
    clearTimeout(moTimer);
    moTimer = setTimeout(apply, 250);
  }).observe(panel, { childList: true, subtree: true });
})();
