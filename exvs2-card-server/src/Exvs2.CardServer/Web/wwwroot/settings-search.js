"use strict";
// [2026-12-08] Settings search. A search box at the top of Settings filters as you type, across every Settings tab,
// including the tabs that open another page in a frame (Controls, Updates, Log) and the Cabs page.
// [2026-12-13] Polish (feat/settings-search-polish):
// - Matching: case, accents (configuracion finds configuración), the plain word, a word's start ("resol" finds Resolution)
//   and, when nothing else matches, typos ("resoltuion"). Japanese and Chinese match inside a sentence; Korean from a word's start.
//   Every word of the query must match; many plain words players type are synonyms (fps, vsync, lag, ipv6, ...).
// - The text searched is the text on screen in the current language plus its English source, so English words keep
//   working in every language. Words of the query are folded the same way.
// - Where it looks: the live Settings page (so anything a script adds later is searchable with no list to keep),
//   the Controls, Updates and Log pages, the Cabs page (its static text, found by reading /cabs), the test menu options
//   (read from the Client, one list for every cab) and the per-cab settings (CAB_SETTINGS below).
// - Results that belong to the Cabs page all open through openCabsSection(name, { find }) (one place to change when the
//   Cabs page changes its layout). name: "cab-settings" (the first cab's settings, opened on the tab named in "tab"),
//   "cards", "seatmap", "arrange", "advanced" or "" for the cab list. The Cabs page then scrolls to the setting and flashes it (cabs-find.js).
// - Keyboard: / focuses the search box, Up and Down move through the results, Enter opens the highlighted one (the first
//   by default), Esc clears. Nothing matched: a plain message with a hint. Searching never saves or changes a setting.
(() => {
  // ---- matching (pure; the tests load this part in Node) ----
  const MARKS = /[\u0300-\u036f]/g;
  // Folded text keeps its length (1 character in, 1 out) so highlights line up: NFKC, lower case, accents off, - _ / \ as spaces.
  const foldKeep = s => String(s == null ? "" : s).normalize("NFKC").toLowerCase().normalize("NFD").replace(MARKS, "").normalize("NFC").replace(/[-_\u2010-\u2015\/\\]/g, " ");
  const norm = s => foldKeep(s).replace(/\s+/g, " ").trim();
  const esc = s => s.replace(/[.*+?^$\u007b\u007d()|[\]\\]/g, "\\$&");
  const WORD = "\\p{L}\\p{N}\\p{M}";
  const CJK = /[\u3040-\u30ff\u31f0-\u31ff\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]/;
  const HANGUL = /[\u1100-\u11ff\u3130-\u318f\uac00-\ud7af]/;
  const JOIN = "\u2060";   // glues the words of a phrase into one query word
  const STOP = new Set(["a", "an", "the", "my", "of", "for", "to", "and", "or", "setting", "settings", "option", "options",
    "de", "del", "la", "el", "los", "las", "para", "por", "y", "en", "con", "un", "una", "do", "da", "dos", "das", "um", "uma", "o", "os", "as", "e", "no"]);

  // Plain words players type -> words the settings use. GROUPS find each other both ways; ONE goes from the typed word only.
  const GROUPS = [
    ["resolution", "display", "graphics", "screen size"],
    ["controller", "pad", "gamepad", "joystick", "input", "controls", "keyboard"],
    ["language", "translation", "locale", "lang"],
    ["look", "theme", "skin", "appearance", "color"],
    ["animation", "animations", "motion"],
    ["sound", "audio", "volume"],
    ["update", "updates", "upgrade", "version"],
    ["backup", "backups", "back up", "restore"],
    ["password", "passphrase"],
    ["picture", "pictures", "image", "images"],
    ["log", "logs"],
    ["notification", "notifications", "notify", "alert", "alerts"],
    ["network", "lan", "connection", "wifi", "wi fi", "wireless", "ethernet"],
    ["router", "upnp", "port forwarding"],
    ["replay", "replays"],
    ["hook", "patch", "patches", "mod", "mods"],
    ["fullscreen", "full screen", "windowed", "borderless", "window mode", "display mode"],
    ["fps", "framerate", "frame rate", "frame limit"],
    ["vsync", "v sync", "vertical sync", "tearing"],
    ["ping", "latency", "rtt"],
    ["delay", "input delay", "input lag"],
  ];
  const ONE = {
    fps: ["frame timing", "frame pacer", "frame pacing", "60 fps"],
    stutter: ["frame timing", "fps", "frame limit", "stall"],
    lag: ["ping", "latency", "delay", "input delay", "frame timing", "stall"],
    res: ["resolution"], "1080p": ["resolution"], "4k": ["resolution"], "8k": ["resolution"],
    window: ["display mode", "windowed", "borderless"],
    udp: ["port", "ports", "firewall"], firewall: ["port", "ports", "router", "upnp"],
    nat: ["router", "upnp", "port", "port forwarding"], cgnat: ["router", "upnp", "port", "port forwarding"],
    forward: ["port forwarding", "router", "upnp", "port"], forwarding: ["port forwarding", "router", "upnp", "port"],
    ip: ["address", "ipv4", "ipv6"], ipv4: ["address", "ip"], ipv6: ["ip v6", "address", "ip"], "ip v6": ["ipv6", "address", "ip"],
    controller: ["xinput", "dualsense", "xbox", "playstation"],
    xbox: ["controller", "xinput", "gamepad"], ps4: ["controller", "gamepad", "playstation"], ps5: ["controller", "gamepad", "playstation"], dualsense: ["controller", "gamepad", "playstation"],
    binds: ["controls", "controller", "keyboard"], bindings: ["controls", "controller", "keyboard"], keybinds: ["controls", "controller", "keyboard"],
    remap: ["controls", "controller", "keyboard"], rebind: ["controls", "controller", "keyboard"],
    english: ["language"], japanese: ["language"], korean: ["language"], chinese: ["language"], spanish: ["language"], portuguese: ["language"],
    espanol: ["language"], portugues: ["language"], idioma: ["language"], "\u8a00\u8a9e": ["language"], "\uc5b8\uc5b4": ["language"],
    dark: ["theme", "look", "skin"], light: ["theme", "look", "skin"], night: ["theme", "look", "skin"],
    "dark mode": ["theme", "look", "skin"], "light mode": ["theme", "look", "skin"],
    minimize: ["tray"], background: ["tray"],
    profile: ["card", "player", "name"], "access code": ["card"],
    key: ["private key", "invite code"], keys: ["private key", "invite code"], register: ["key", "invite code", "server"],
    revoke: ["key", "keys"], invite: ["invite code"],
    online: ["matchmaking", "server"], matchmaker: ["matchmaking", "server"], "master list": ["matchmaking", "server"],
    lm: ["live monitor", "stand in"], "live monitor": ["lm"], livemonitor: ["lm"], "stand in": ["lm"],
    "game folder": ["cabs", "cab"], "game folders": ["cabs", "cab"],
    terminal: ["seat"], seat: ["terminal"], pcb: ["cab", "terminal", "seat"],
    discord: ["rich presence"], presence: ["discord"],
    mute: ["sound", "audio", "volume"], music: ["sound", "audio"],
    crash: ["log", "logs", "export logs"], bug: ["log", "logs", "export logs"], error: ["log", "logs"], debug: ["log", "logs"], report: ["log", "logs", "export logs"],
    startup: ["start", "starts"], autostart: ["start", "starts"], boot: ["start", "starts"],
    release: ["update", "updates"], autoupdate: ["update", "updates"], "auto update": ["update", "updates"],
    operator: ["password"], login: ["password"], "sign in": ["password", "card", "key"],
  };
  const SYN = new Map();
  const addSyn = (k, v) => { k = norm(k); v = norm(v); if (!k || !v || k === v) return; if (!SYN.has(k)) SYN.set(k, new Set()); SYN.get(k).add(v); };
  for (const g of GROUPS) for (const a of g) for (const b of g) addSyn(a, b);
  for (const k of Object.keys(ONE)) for (const v of ONE[k]) addSyn(k, v);
  const PHRASE_KEYS = [...SYN.keys()].filter(k => k.includes(" ")).sort((a, b) => b.length - a.length);

  // A word matches a whole word, or a word plus a plural ending: "port" finds "ports", but "pad" doesn't find "padding"
  // and "input" doesn't find "XInput". The other way too: the query "ports" finds "Discovery port", "lms" finds "LM".
  const stem = t => t.length >= 3 && !/\s/.test(t) && /[^s]s$/.test(t) && !/[ui]s$/.test(t) ? t.slice(0, -1) : t;
  const reCache = new Map();
  // mode: "w" a whole word (plus plural), "p" the start of a word, "s" anywhere (Japanese and Chinese have no spaces).
  const rx = (term, mode) => {
    const k = mode + term;
    let r = reCache.get(k);
    if (r) return r;
    const b = "(^|[^" + WORD + "])";
    r = new RegExp(mode === "s" ? esc(term) : mode === "p" ? b + esc(term) : b + esc(stem(term)) + "(e?s)?(?=$|[^" + WORD + "])", "u");
    if (reCache.size > 4000) reCache.clear();
    reCache.set(k, r);
    return r;
  };
  const modeOf = (t, tier) => CJK.test(t) ? "s" : HANGUL.test(t) || tier === 2 ? "p" : "w";
  const wordsOf = t => t.match(new RegExp("[" + WORD + "]+", "gu")) || [];
  // Optimal string alignment distance (a swap of two letters counts once), giving up above max.
  const osa = (a, b, max) => {
    if (Math.abs(a.length - b.length) > max) return max + 1;
    let p2 = null, p1 = Array.from({ length: b.length + 1 }, (_, j) => j);
    for (let i = 1; i <= a.length; i++) {
      const cur = [i];
      let lo = i;
      for (let j = 1; j <= b.length; j++) {
        let v = Math.min(p1[j] + 1, cur[j - 1] + 1, p1[j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1));
        if (p2 && i > 1 && j > 1 && a[i - 1] === b[j - 2] && a[i - 2] === b[j - 1]) v = Math.min(v, p2[j - 2] + 1);
        cur[j] = v; if (v < lo) lo = v;
      }
      if (lo > max) return max + 1;
      p2 = p1; p1 = cur;
    }
    return p1[b.length];
  };
  const slack = n => n >= 8 ? 2 : n >= 5 ? 1 : 0;
  const fuzzyWord = (words, tok) => {
    const k = slack(tok.length);
    if (!k) return null;
    for (const w of words) {
      if (w[0] !== tok[0] || w.length < tok.length - k) continue;   // a typo rarely changes the first letter
      if (osa(tok, w, k) <= k || (w.length > tok.length && osa(tok, w.slice(0, tok.length), k) <= k)) return w;
    }
    return null;
  };
  const tokens = q => {
    let s = " " + norm(q) + " ";
    for (const k of PHRASE_KEYS) { const at = " " + k + " "; if (s.includes(at)) s = s.split(at).join(" " + k.replace(/ /g, JOIN) + " "); }
    const all = s.split(" ").map(t => t.replace(/^[("'\u201c\u2018\[]+|[)"'\u201d\u2019,.;:!?\]]+$/g, "")).filter(Boolean);
    const kept = all.filter(t => !STOP.has(t));
    return kept.length ? kept : all;
  };
  // Other words for a query word. Tier 2 also takes the start of a synonym key ("contr" -> controller), tier 3 a typo of one.
  const synFor = (t, tier) => {
    const out = new Set(SYN.get(t) || []);
    if (tier >= 2 && t.length >= 3 && !t.includes(" ")) for (const [k, vs] of SYN) if (k !== t && !k.includes(" ") && k.startsWith(t)) { out.add(k); vs.forEach(v => out.add(v)); }
    if (tier === 3 && t.length >= 5 && !CJK.test(t) && !HANGUL.test(t)) for (const [k, vs] of SYN) if (!k.includes(" ") && k !== t && k[0] === t[0] && osa(t, k, 1) <= 1) { out.add(k); vs.forEach(v => out.add(v)); }
    return out;
  };
  // tier 1: whole words. 2: the start of a word. 3: typos (only tried when 1 and 2 find nothing at all).
  const plan = (q, tier) => {
    tier = tier || 1;
    const toks = tokens(q);
    if (!toks.length) return null;
    return { tier, toks: toks.map(raw => {
      const t = raw.split(JOIN).join(" ");
      const fuzzy = tier === 3 && !t.includes(" ") && t.length >= 5 && !CJK.test(t) && !HANGUL.test(t);
      const alts = [fuzzy ? { s: t, mode: "f" } : { s: t, mode: modeOf(t, tier) }];
      for (const s of synFor(t, tier)) alts.push({ s, mode: CJK.test(s) ? "s" : "w" });
      return alts;
    }) };
  };
  // The needles ({ s, mode }) that occur in the already folded text, or null when some query word is missing.
  const test = (t, p) => {
    if (!p) return null;
    const found = [];
    let words = null;
    for (const alts of p.toks) {
      let any = false;
      for (const a of alts) {
        if (a.mode === "f") { words = words || wordsOf(t); const w = fuzzyWord(words, a.s); if (w) { found.push({ s: w, mode: "w" }); any = true; } }
        else if (rx(a.s, a.mode).test(t)) { found.push(a); any = true; }
      }
      if (!any) return null;
    }
    return found;
  };
  const hits = (text, q, tier) => test(norm(text), plan(q, tier));
  const matches = (text, q, tier) => hits(text, q, tier) !== null;
  // The first tier that finds anything in the given folded texts (the page runs the same loop over its settings).
  const best = (texts, q) => { for (let tier = 1; tier <= 3; tier++) { const p = plan(q, tier); if (p && texts.some(t => test(t, p))) return tier; } return 0; };
  // Up and Down through n results; -1 means none picked yet.
  const step = (cur, n, key) => n <= 0 ? -1 : key === "ArrowDown" ? Math.min(cur + 1, n - 1) : key === "ArrowUp" ? Math.max(cur - 1, 0) : cur;

  // [2026-12-13] Per-cab settings (the cab's settings window on Cabs). One row per setting: [tab, group, label, help, extra words].
  // The labels are exactly the ones the window shows (a test compares them with app.js); the test menu options come from the Client at run time.
  const CAB_TABS = { play: "Play", net: "Card & Network", advanced: "Advanced" };
  const CAB_SETTINGS = [
    ["play", "", "Matchmaking server", "", "server online region"],
    ["play", "Display", "Display mode", "", "windowed borderless fullscreen full screen window"],
    ["play", "Display", "Resolution", "", "screen size 1080p 4k 8k"],
    ["play", "Display", "Frame limit (60 fps)", "", "fps framerate frame rate cap"],
    ["play", "Display", "Skip opening screens", "", "intro logos splash"],
    ["play", "Display", "VSync on", "", "vsync v sync tearing"],
    ["play", "Input", "Gamepad play", "Turn Gamepad on in the game's test menu first.", "controller pad useGamePad"],
    ["play", "Input", "Input delay", "Lower feels snappier. 4 is the arcade default.", "input lag latency keyDelay frames"],
    ["net", "", "Seat (TERMINAL No.)", "", "terminal seat pcb number"],
    ["net", "", "This cab's address", "Picked for you. Only change it if a check below fails.", "ip address ipv4 lan"],
    ["advanced", "LM display", "LM resolution", "", "live monitor screen size"],
    ["advanced", "LM display", "LM display mode", "", "live monitor windowed borderless fullscreen"],
    ["advanced", "LM display", "LM frame limit", "", "live monitor fps framerate"],
    ["advanced", "LM display", "LM opening screens", "", "live monitor intro logos"],
    ["advanced", "LM display", "Real LM IP (lmnfig.ini, only used when you run the real LM)", "", "live monitor address lan"],
    ["advanced", "Dev menu", "Full dev menu (Development settings at the bottom of the Test menu)", "", "devmenu EnableFullDevMenu"],
    ["advanced", "Dev menu", "Online matching ID", "0 = normal public matching.", "matching group wan"],
    ["advanced", "Dev menu", "LAN matching ID", "0 = default.", "matching group"],
    ["advanced", "Dev menu", "Initial win streak", "", ""],
    ["advanced", "Dev menu", "CPU route stage count", "", "cpu stages"],
    ["advanced", "Dev menu", "#6 Connect during ALL.Net maintenance (JST 2\u20137)", "", "debug parameter 6"],
    ["advanced", "Dev menu", "#27 No error when PCB 1/2 are absent", "", "debug parameter 27"],
    ["advanced", "Dev menu", "All debug parameters (#0\u201361)", "", "debug development settings"],
    ["advanced", "", "Test menu", "", "testmenu test mode game options coin close time pcb"],
    ["advanced", "Files", "Card server address", "", "server url config.ini"],
    ["advanced", "Files", "Randomize cab serial", "", "serial number"],
    ["advanced", "Files", "Also update SnowLauncher.ini so it doesn't put the old values back", "", "snow launcher"],
    ["advanced", "Danger", "Remove this folder", "Takes this folder off the Client. Game files are not deleted.", "delete cab"],
  ];

  const core = { norm, fold: foldKeep, tokens, plan, test, hits, matches, best, step, stem, osa, CAB_SETTINGS, CAB_TABS, SYN, GROUPS, ONE, STOP };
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

  // ---- language: the text searched is what is on screen plus its English source ----
  const I18N = () => window.exvs2I18n || null;
  const locale = () => { const i = I18N(); return (i && i.locale) || "en"; };
  const T = s => { const i = I18N(); try { return i && locale() !== "en" ? i.tr(String(s)) : String(s); } catch { return String(s); } };
  let rev = null, revLoc = "", revGen = 0;    // folded text in this language -> folded English (revGen: a new table was read, so cached text is stale)
  async function loadRev() {
    const loc = locale();
    if (loc === "en") { rev = null; revLoc = loc; return; }
    if (rev && revLoc === loc) return;
    try {
      const [en, tb] = await Promise.all(["/i18n/en.json", "/i18n/" + loc + ".json"].map(u => fetch(u, { credentials: "same-origin" }).then(r => r.ok ? r.json() : {})));
      const m = new Map();
      for (const k of Object.keys(en)) { const a = tb[k]; if (a && a !== en[k]) { const f = norm(a); if (f.length > 1 && !m.has(f)) m.set(f, norm(en[k])); } }
      rev = m; revLoc = loc; revGen++;
    } catch { rev = null; }
  }

  // ---- search box ----
  const input = make("input", { type: "search", id: "ssearchq", autocomplete: "off", spellcheck: "false", placeholder: "Search settings",
    "aria-label": "Search settings", "aria-describedby": "ssearchstatus", "aria-keyshortcuts": "/" });
  const clearBtn = make("button", { type: "button", class: "ssearch-clear", "aria-label": "Clear search", title: "Clear search (Esc)", text: "\u2715", hidden: true });
  const status = make("p", { class: "ssearch-status", id: "ssearchstatus", role: "status", "aria-live": "polite" });
  const keysHint = make("p", { class: "ssearch-keys", hidden: true, text: "Up and Down arrows move through the results, Enter opens one, Esc clears." });
  const box = make("div", { class: "ssearch", "data-nodirty": "", role: "search" },
    make("div", { class: "ssearch-field" }, make("span", { class: "ssearch-ico", "aria-hidden": "true" }), input, clearBtn), status, keysHint);
  (main.querySelector(".stabs-pick") || layout).before(box);

  // ---- blocks: one setting = its control (or text) plus the help text right under it ----
  const HEAD = "h2,h3,h4,legend";
  const SKIP = "script,style,template,h1,.lmpv-back,.ss-tabchip";
  const CONTROL = "input,select,textarea,button,a.btn";
  const isHint = n => n.matches("p,small,ul.hint") && !n.querySelector(CONTROL);
  const isStruct = n => n.matches("details,fieldset,section,dialog") ||
    (n.matches("div") && !n.matches(".row") && !!n.querySelector(":scope > label, :scope > details, :scope > fieldset, :scope > section, :scope > h3, :scope > div, :scope > p, :scope > .hookopt"));
  // Text with a space between every piece of text, so a button right after a drop-down doesn't glue "default" and "Load" together.
  const spaced = e => {
    const out = [];
    const w = e.ownerDocument.createTreeWalker(e, 4);
    for (let n = w.nextNode(); n; n = w.nextNode()) { if (n.data.trim() && !/^(script|style)$/i.test(n.parentNode.nodeName)) out.push(n.data); }
    return out.join(" ");
  };
  const textOf = els => els.map(e => (e.textContent || "") + " " + spaced(e)).join(" ").replace(/\s+/g, " ").trim();
  const ATTR = ["title", "placeholder", "aria-label", "data-search"];
  // The block's words: its text plus tooltips, placeholders and the optional data-search="more words" hint.
  function rawOf(els) {
    const parts = [];
    for (const e of els) {
      parts.push((e.textContent || "") + " " + spaced(e));
      for (const n of [e, ...e.querySelectorAll("[title],[placeholder],[aria-label],[data-search]")]) for (const a of ATTR) { const s = n.getAttribute && n.getAttribute(a); if (s) parts.push(s); }
    }
    return parts.join(" ");
  }
  // English source of what this language shows (needs the string tables; none in English).
  function englishOf(els) {
    if (!rev) return "";
    const out = [];
    for (const e of els) {
      const w = e.ownerDocument.createTreeWalker(e, 5);
      for (let n = w.currentNode; n; n = w.nextNode()) {
        if (n.nodeType === 3) { const k = norm(n.data); const v = k && rev.get(k); if (v) out.push(v); }
        else if (n.nodeType === 1) for (const a of ATTR) { const s = n.getAttribute(a); const v = s && rev.get(norm(s)); if (v) out.push(v); }
      }
    }
    return out.join(" ");
  }
  // The same for a page read from the server (always English): its text in the current language.
  function translatedOf(els) {
    if (locale() === "en") return "";
    const out = [];
    for (const e of els) {
      const w = e.ownerDocument.createTreeWalker(e, 5);
      for (let n = w.currentNode; n; n = w.nextNode()) {
        if (n.nodeType === 3) { const s = n.data.trim(); if (s) out.push(T(s)); }
        else if (n.nodeType === 1) for (const a of ATTR) { const s = n.getAttribute(a); if (s) out.push(T(s)); }
      }
    }
    return out.join(" ");
  }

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
  const groupTitleEl = g => g.title || (g.node.matches("dialog,section,div") ? g.node.querySelector(":scope > h2") : null);
  const groupText = g => { const t = groupTitleEl(g); return t ? t.textContent : ""; };

  // Folded text of a block on the live page: its words, its heading and group names, and the English source.
  let foldCache = new WeakMap();
  function ownFold(b, groups) {
    const heads = [b.head, ...groups.map(groupTitleEl)].filter(Boolean);
    const raw = rawOf(b.els) + " " + heads.map(h => h.textContent).join(" ");
    const c = foldCache.get(b.els[0]);
    if (c && c.raw === raw && c.gen === revGen) return c.t;
    const t = norm(raw + " " + englishOf(b.els) + " " + englishOf(heads));
    foldCache.set(b.els[0], { raw, t, gen: revGen });
    return t;
  }

  // ---- state ----
  let active = false, before = null, query = "", frameView = null;   // frameView: page tab shown on its own after a jump
  const openedDetails = new Map();
  const revealed = new Set();
  const pages = new Map();       // tab id -> blocks parsed from the fetched page
  const pageCards = new Map();   // card id -> result card
  let panelOrder = null;
  let cabsPage = null;           // blocks of the Cabs page (read from /cabs)
  let cabsData = null;           // /api/op/games: the cabs, the test menu options
  let cur = -1;                  // the highlighted result (Up and Down)

  const sections = () => [...panel.querySelectorAll(":scope > section[data-stab]")];
  const hide = n => n && n.classList.add("ss-hide");
  const show = n => n && n.classList.remove("ss-hide");

  async function readPage(url) {
    try {
      const r = await fetch(url, { credentials: "same-origin" });
      if (!r.ok) return null;
      const m = new DOMParser().parseFromString(await r.text(), "text/html").querySelector("main");
      return m ? scan(m) : null;
    } catch { return null; }
  }
  async function loadPages() {
    await Promise.all(TABS.filter(t => t.page).map(async t => {
      if (pages.has(t.id)) return;
      const items = await readPage(t.page + "?embed=1");
      if (items) pages.set(t.id, items);
    }));
  }
  async function loadCabs() {
    const items = cabsPage ? null : await readPage("/cabs?embed=1");
    if (items) cabsPage = items;
    try { cabsData = typeof window.api === "function" ? await window.api("/api/op/games") : await (await fetch("/api/op/games", { credentials: "same-origin" })).json(); } catch { cabsData = null; }
  }
  let loading = null;
  function loadAll() {
    if (!loading) loading = Promise.all([loadPages(), loadCabs(), loadRev()]).then(() => { if (active) apply(); });
    return loading;
  }

  // ---- highlight (CSS Custom Highlight API: no DOM changes, so translations stay whole) ----
  const HL = "ss-hit";
  const canHL = typeof CSS !== "undefined" && !!CSS.highlights && typeof Highlight !== "undefined";
  const hlDocs = new Set();
  const isWord = ch => !!ch && new RegExp("[" + WORD + "]", "u").test(ch);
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
        const low = foldKeep(t.data);
        if (low.length !== t.data.length) continue;
        for (const nd of needles) {
          const n = nd.mode === "w" ? stem(nd.s) : nd.s;
          if (!n) continue;
          let from = 0, at;
          while ((at = low.indexOf(n, from)) >= 0) {
            let end = at + n.length;
            from = end;
            if (nd.mode !== "s" && isWord(at > 0 ? low[at - 1] : "")) continue;   // only from the start of a word
            if (nd.mode === "w") {
              const plural = /^(e?s)(?=$|[^\p{L}\p{N}\p{M}])/u.exec(low.slice(end));
              if (plural) end += plural[1].length;          // highlight "ports" for "port" too
              else if (isWord(low[end])) continue;
            }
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
    loadAll();
  }
  function restoreDom() {
    clearHighlights();
    panel.querySelectorAll(".ss-hide").forEach(show);
    panel.querySelectorAll(".ss-cur").forEach(n => n.classList.remove("ss-cur"));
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
  // restore: bring back the tab that was open (not after the Back button, which already chose a tab)
  function leave(restore = true) {
    if (!active) return;
    active = false;
    frameView = null; cur = -1; lastMsg = "";
    document.body.classList.remove("ss-on");
    restoreDom();
    panelOrder = null;
    status.textContent = "";
    keysHint.hidden = true;
    clearBtn.hidden = true;
    if (restore) { const now = api.current(); api.open(before && now !== before ? before : now, false); }   // the tab's own show/hide (sections, frame, Save row)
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
  function sectionFold(sec) {
    const h2 = sec.querySelector(":scope > h2");
    const tab = sec.dataset.stab;
    return norm((h2 ? h2.textContent + " " + englishOf([h2]) : "") + " " + tabName(tab) + " " + T(tabName(tab)));
  }
  function filterSection(sec, p, counts) {
    const items = scan(sec);
    const secNeedles = test(sectionFold(sec), p);
    const shownHeads = new Set(), hiddenHeads = new Set();
    sec._ssBlocks = [];
    let shown = 0;
    eachBlock(items, (b, groups) => {
      const ownNeedles = test(ownFold(b, groups), p);
      const ok = !!secNeedles || !!ownNeedles;
      b.els.forEach(ok ? show : hide);
      if (b.head) (ok ? shownHeads : hiddenHeads).add(b.head);
      if (!ok) return;
      shown++;
      sec._ssBlocks.push(b.els[0]);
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

  // ---- other pages: Controls, Updates and Log (frames), the Cabs page, the per-cab settings ----
  // An entry: { label, where: [parts], nodes: [English strings it is found by], run }. Its text in the current language is built when it is matched.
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
  const entryText = new WeakMap();   // entry -> { loc, t }
  function entryFold(e) {
    const loc = locale();
    const c = entryText.get(e);
    if (c && c.loc === loc) return c.t;
    const base = e.nodes.join(" ") + " " + (e.extra || "") + " " + e.where.join(" ");
    const t = norm(base + " " + (loc === "en" ? "" : e.nodes.map(T).join(" ") + " " + e.where.map(T).join(" ")));
    entryText.set(e, { loc, t });
    return t;
  }
  // Blocks of a read page -> entries. paneOf: which part of the page a block is in (a tab of the Cabs page, a dialog).
  // Only blocks with something to use (a field, a button) and the names of sections are listed; plain notes are found through their setting.
  function pageEntries(items, base, run, filter) {
    const out = [], seen = new Set();
    const add = (label, heads, nodes, groups) => {
      const k = norm(label);
      if (!k || label.length > 90 || seen.has(k)) return;
      seen.add(k);
      const pane = groups.map(g => g.node.dataset && g.node.dataset.cabtab).filter(Boolean)[0] || "";
      out.push({ label, where: [...base, ...heads.slice(-1)], nodes: [label, ...nodes, ...heads], pane, run: () => run(pane, label) });
    };
    const walk = (list, groups) => {
      for (const it of list) {
        if (it.type === "group") {
          if (filter && !filter(it, groups)) continue;
          const t = groupTitleEl(it);
          if (t) { const label = t.textContent.trim(); add(label, groups.map(g => groupTitleEl(g)).filter(Boolean).map(h => h.textContent.trim()).filter(x => x && norm(x) !== norm(label)), [], [...groups, it]); }
          walk(it.items, [...groups, it]);
        } else {
          if (filter && !filter(it, groups)) continue;
          if (!it.els.some(e => e.matches(CONTROL) || e.querySelector(CONTROL))) continue;
          const label = labelOf(it);
          const heads = [it.head, ...groups.map(groupTitleEl)].filter(Boolean).map(h => h.textContent.trim()).filter(x => x && norm(x) !== norm(label));
          add(label, heads, [textOf(it.els)], groups);
        }
      }
    };
    walk(items, []);
    return out;
  }
  const PANES = { cards: "Cards", seatmap: "Seat map", arrange: "Arrange windows", advanced: "Advanced" };
  function cabEntries() {
    const out = [];
    const folders = cabsData && Array.isArray(cabsData.folders) ? cabsData.folders.filter(f => !f.error) : null;
    const many = !folders || folders.length > 1;
    const run = (tab, label) => () => openCabsSection("cab-settings", { tab, find: label });
    for (const [tab, group, label, help, kw] of CAB_SETTINGS) {
      if (tab === "net" && !many) continue;
      out.push({ label, where: ["Cabs", "Cab settings", CAB_TABS[tab], group].filter(Boolean), nodes: [label, help, group].filter(Boolean), extra: kw, run: run(tab, label) });
    }
    const tm = cabsData && cabsData.options && Array.isArray(cabsData.options.testMenu) ? cabsData.options.testMenu : [];
    for (const o of tm) {
      const dev = o.group === "Development settings";
      out.push({ label: o.setting, where: ["Cabs", "Cab settings", "Advanced", dev ? "Dev menu" : "Test menu", dev ? "All debug parameters" : o.group], nodes: [o.setting, o.help || "", o.group || ""].filter(Boolean),
        extra: "test menu testmode_pcb.json " + (o.key || ""), run: run("advanced", o.setting) });
    }
    return out;
  }
  function cabsPageEntries() {
    if (!cabsPage) return [];
    const folders = cabsData && Array.isArray(cabsData.folders) ? cabsData.folders.filter(f => !f.error) : null;
    return pageEntries(cabsPage, ["Cabs"], (pane, label) => openCabsSection(pane, { find: label }), (b, groups) => {
      const ids = [...(b.els ? [b.els[0]] : []), ...(b.node ? [b.node] : []), ...groups.map(g => g.node)];
      if (cabsData && cabsData.windows === true && (ids.some(n => n.id === "lxcard") || [...groups, ...(b.node ? [b] : [])].some(g => /^linux\b/i.test((groupTitleEl(g) || { textContent: "" }).textContent.trim())))) return false;   // Linux launch and runner: Linux only
      if (folders && folders.length < 2 && ids.some(n => n.classList && n.classList.contains("multi-only"))) return false;   // needs 2 or more cabs
      return true;
    }).map(e => ({ ...e, where: e.pane ? ["Cabs", PANES[e.pane] || e.pane, ...e.where.slice(1)] : e.where }));
  }
  function framePageEntries(t) {
    let items = null;
    const fr = frameHost && frameHost.querySelector("iframe");
    if (fr && api.current() === t.id) { try { const m = fr.contentDocument && fr.contentDocument.querySelector("main"); if (m) items = scan(m); } catch { } }
    if (!items) items = pages.get(t.id) || null;
    return items ? pageEntries(items, [t.text], () => jumpToTab(t.id, ""), null).map(e => ({ ...e, run: () => jumpToTab(t.id, e.label) })) : [];
  }
  function matchEntries(entries, p) {
    const out = [];
    for (const e of entries) { const n = test(entryFold(e), p); if (n) out.push({ e, n }); }
    return out;
  }

  // The one way into the Cabs page. name: "cab-settings", "cards", "seatmap", "arrange", "advanced" or "" (the cab list).
  function firstCabId() {
    const fs = cabsData && Array.isArray(cabsData.folders) ? cabsData.folders.filter(f => !f.error) : [];
    const leaf = f => String(f.path || f.name || "").replace(/[\\/]+$/, "").split(/[\\/]/).pop();
    const f = fs.find(x => !/_P\d+$/i.test(leaf(x))) || fs[0];
    return f ? (f.id || f.name) : "";
  }
  function cabsUrl(name, opts) {
    opts = opts || {};
    const q = new URLSearchParams();
    if (name === "cab-settings") { const id = firstCabId(); if (id) q.set("cab", id); if (opts.tab) q.set("tab", opts.tab); }
    else if (name) q.set("section", name);
    if (opts.find) q.set("find", opts.find);
    const s = q.toString();
    return "/cabs" + (s ? "?" + s : "");
  }
  function openCabsSection(name, opts) { location.href = cabsUrl(name, opts); }
  window.exvs2OpenCabsSection = openCabsSection;

  function resultCard(id, tabLinkEl, found, hint) {
    let card = pageCards.get(id);
    if (!card) { card = make("section", { class: "card ss-page", "data-ss-tab": id }); pageCards.set(id, card); panel.append(card); }
    const sig = locale() + "|" + query + "|" + JSON.stringify(found.map(f => [f.e.label, f.e.where]));
    if (card.dataset.sig !== sig) {
      const list = make("ul", { class: "ss-snips" });
      for (const f of found) {
        const btn = make("button", { type: "button", class: "ss-jump" }, make("span", { class: "ss-jump-label", text: T(f.e.label) }),
          make("span", { class: "ss-jump-where", text: "\u2014 " + f.e.where.map(T).join(" \u203a ") }));
        btn.addEventListener("click", () => f.e.run());
        list.append(make("li", {}, btn));
      }
      card.replaceChildren(make("p", { class: "ss-tabchip" }, tabLinkEl), list, make("p", { class: "hint ss-page-hint", text: hint }));
      card.dataset.sig = sig;
    }
    found.forEach((f, i) => highlightIn([card.querySelectorAll(".ss-snips > li")[i]], f.n));
    return card;
  }
  function cabsLink(text) {
    const a = make("a", { href: cabsUrl("", {}), text });
    a.addEventListener("click", e => { if (e.button || e.metaKey || e.ctrlKey || e.shiftKey) return; e.preventDefault(); openCabsSection(""); });
    return a;
  }

  // ---- one pass of the search at one tier ----
  function pass(p) {
    clearHighlights();
    const counts = new Map();
    let total = 0;
    const listed = [];
    for (const sec of sections()) {
      const n = filterSection(sec, p, counts);
      if (n) { listed.push(sec); total += n; }
    }
    for (const t of TABS.filter(t => t.page)) {
      const found = matchEntries(framePageEntries(t), p);
      const tabHit = !found.length && test(norm(t.text + " " + T(t.text)), p);
      const card = pageCards.get(t.id);
      if (found.length || tabHit) {
        const list = found.length ? found : [{ e: { label: t.text, where: [], run: () => jumpToTab(t.id, "") }, n: tabHit }];
        const c = resultCard(t.id, tabLink(t.id, t.text), list, T("Opens the " + t.text + " tab."));
        show(c); listed.push(c);
        counts.set(t.id, list.length); total += list.length;
      } else if (card) hide(card);
    }
    const cabFound = matchEntries([...cabEntries(), ...cabsPageEntries()], p);
    if (cabFound.length) {
      const c = resultCard("cabs", cabsLink("Cabs"), cabFound, "Opens the Cabs page with the setting selected.");
      show(c); listed.push(c); total += cabFound.length;
    } else if (pageCards.get("cabs")) hide(pageCards.get("cabs"));
    listed.sort((a, b) => tabOrder(a.dataset.stab || a.dataset.ssTab) - tabOrder(b.dataset.stab || b.dataset.ssTab));
    return { total, listed, counts };
  }

  // ---- apply ----
  let applying = false, lastMsg = "";
  function apply() {
    if (!active || applying) return;
    applying = true;
    try {
      let res = { total: 0, listed: [], counts: new Map() }, tier = 1;
      for (tier = 1; tier <= 3; tier++) {
        const p = plan(query, tier);
        if (!p) break;
        res = pass(p);
        if (res.total) break;
      }
      if (tier > 3) tier = 3;
      const { total, listed, counts } = res;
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

      // Nothing matched: one plain message in the list, and the same short line under the box.
      let none = panel.querySelector(":scope > .ss-none-msg");
      if (!total && !frameView) {
        const msg = "No settings match \u201c" + query.trim() + "\u201d. Try a shorter or different word, such as fps, port or language.";
        if (!none) { none = make("section", { class: "card ss-none-msg" }, make("p", { class: "muted" })); panel.prepend(none); }
        const pEl = none.firstChild;
        if (none.dataset.q !== query || none.dataset.loc !== locale()) { pEl.textContent = msg; none.dataset.q = query; none.dataset.loc = locale(); }
        show(none);
      } else if (none) none.remove();

      tabBadges(counts);
      clearBtn.hidden = !input.value;
      keysHint.hidden = !total;
      const closest = tier === 3 && total > 0;
      const msg = !total ? "No settings match" : closest ? (total === 1 ? "1 close match" : total + " close matches") : total === 1 ? "1 setting matches" : total + " settings match";
      if (lastMsg !== msg) { lastMsg = msg; status.textContent = msg; }
      markCurrent(false);
    } finally { applying = false; }
  }

  // ---- results: Up and Down, Enter ----
  function results() {
    const out = [];
    for (const n of panel.children) {
      if (n.classList.contains("ss-hide")) continue;
      if (n.matches("section[data-stab]")) { for (const b of n._ssBlocks || []) if (b.isConnected && !b.classList.contains("ss-hide")) out.push(b); }
      else if (n.matches(".ss-page")) n.querySelectorAll(".ss-jump").forEach(b => out.push(b));
    }
    return out;
  }
  function markCurrent(scroll) {
    panel.querySelectorAll(".ss-cur").forEach(n => n.classList.remove("ss-cur"));
    const list = results();
    if (cur >= list.length) cur = list.length - 1;
    const el = cur >= 0 ? list[cur] : null;
    if (el) { el.classList.add("ss-cur"); if (scroll) el.scrollIntoView({ block: "center" }); }
  }
  function openResult() {
    const list = results();
    if (!list.length) return;
    const el = list[cur < 0 ? 0 : cur];
    if (!el) return;
    if (el.matches(".ss-jump")) { el.click(); return; }
    el.scrollIntoView({ block: "center" });
    const ctl = el.matches(CONTROL) ? el : el.querySelector(CONTROL);
    if (ctl && !ctl.disabled) ctl.focus({ preventScroll: true });
    el.classList.remove("ss-flash"); void el.offsetWidth; el.classList.add("ss-flash");
    setTimeout(() => el.classList.remove("ss-flash"), 2600);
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
    let p = null;
    for (let tier = 1; tier <= 3 && !p; tier++) { const pl = plan(q, tier); if (!pl) break; let any = false; eachBlock(scan(m), (b, g) => { if (test(ownFold(b, g), pl)) any = true; }); if (any || (t && test(norm(t.text + " " + T(t.text)), pl))) p = pl; }
    if (!p) p = plan(q, 1);
    const tabHit = t && p && test(norm(t.text + " " + T(t.text)), p);
    const items = scan(m);
    const heads = new Map();
    eachBlock(items, (b, groups) => {
      const n = test(ownFold(b, groups), p);
      const ok = tabHit || !!n;
      b.els.forEach(ok ? show : hide);
      if (b.head) heads.set(b.head, (heads.get(b.head) || false) || ok);
      if (ok) { openAncestors(b.els[0], m); if (n) highlightIn(b.els, n); }
    });
    heads.forEach((ok, h) => ok ? show(h) : hide(h));
    if (jumpNeedle) {
      const want = [norm(jumpNeedle), norm(T(jumpNeedle))];
      const target = [...m.querySelectorAll("label,.hookopt,h2,h3,summary,button")].find(x => { const s = norm(x.textContent); return want.some(w => w && s.includes(w)); });
      if (target) { target.scrollIntoView({ block: "center" }); target.classList.remove("ss-flash"); void target.offsetWidth; target.classList.add("ss-flash"); setTimeout(() => target.classList.remove("ss-flash"), 2600); }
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
    frameView = null; cur = -1;
    if (!norm(query)) { leave(); return; }
    enter();
    apply();
  }
  const clearSearch = () => { clearTimeout(debounce); input.value = ""; onInput(); };
  input.addEventListener("input", () => { clearTimeout(debounce); debounce = setTimeout(onInput, 60); });
  input.addEventListener("focus", () => { loadAll(); }, { once: true });
  input.addEventListener("keydown", e => {
    if (e.key === "Escape") {
      const pv = document.getElementById("lmpreview");
      if (pv && !pv.hidden) return;
      if (input.value) { e.preventDefault(); e.stopPropagation(); clearSearch(); } else input.blur();
    } else if (e.key === "Enter") {
      e.preventDefault();
      if (!active || norm(input.value) !== norm(query)) { clearTimeout(debounce); onInput(); }
      openResult();
    } else if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      if (!active) return;
      e.preventDefault();
      const n = results().length;
      cur = step(cur < 0 && e.key === "ArrowDown" ? -1 : cur, n, e.key);
      markCurrent(true);
    }
  });
  clearBtn.addEventListener("click", () => { clearSearch(); input.focus(); });
  // "/" jumps to the box from anywhere on the page (except while typing in a field); Esc leaves a result and clears the search.
  const typing = t => !!t && (t.isContentEditable || /^(input|textarea|select)$/i.test(t.tagName || ""));
  document.addEventListener("keydown", e => {
    if (e.defaultPrevented || e.ctrlKey || e.metaKey || e.altKey) return;
    if (e.key === "/" && !typing(e.target)) { e.preventDefault(); input.focus(); input.select(); }
    else if (e.key === "Escape" && active && e.target !== input && !(e.target.closest && e.target.closest("dialog[open]")) && !(e.target.tagName === "SELECT")) { clearSearch(); input.focus(); }
  });
  // The Back button picked a tab already: just stop searching.
  window.addEventListener("popstate", () => { if (active) { input.value = ""; query = ""; leave(false); } });
  // A new language: the text on screen changed, so everything searched is read again.
  window.addEventListener("exvs2:language", async () => {
    rev = null; revLoc = ""; revGen++; foldCache = new WeakMap();
    for (const c of pageCards.values()) delete c.dataset.sig;
    lastMsg = "";
    await loadRev();
    if (active) apply();
  });

  // Content added later by script (hook options, pickers, LM mode) is filtered too while searching.
  let moTimer = 0;
  const ours = n => n.nodeType === 1 && n.matches(".ss-count,.ss-tabchip,.ss-page,.ss-none-msg");
  new MutationObserver(muts => {
    if (!active || applying) return;
    if (muts.every(m => m.target.closest?.(".ssearch") || [...m.addedNodes, ...m.removedNodes].every(ours))) return;
    clearTimeout(moTimer);
    moTimer = setTimeout(apply, 250);
  }).observe(panel, { childList: true, subtree: true });
})();
