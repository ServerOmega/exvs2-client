"use strict";
// [2026-11-22] Shared match filters for Replays and Match history: date range (From / To + Today, 7 days, 30 days, All),
// "My matches", and player search. One copy, so both pages behave the same. Pure helpers are on window.exvs2MatchFilter;
// the page owns its state and redraws on change.
// [2026-11-24] Team search: four boxes (Teammate 1, Teammate 2, Opponent 1, Opponent 2). Team boxes match the viewed /
// signed-in player's own team (either seat); opponent boxes match the other team (either seat). AND across filled boxes;
// empty ignored. Names are case-insensitive substrings; a seat shown as "Pilot #N" also matches that label and the number.
// Each box drops down players who appear in matches that already fit the other boxes (and the date / My matches filters
// the page applied). A name already in another box is omitted from the list; a typed or pasted duplicate is rejected.
// [2026-11-28] Suit boxes: every player box has a Suit box under it. Name + suit in one slot = ONE seat that has that name
// AND that suit; a slot with only a suit is any seat with that suit. Every filled slot needs a DIFFERENT seat, so the same
// suit may be picked in two slots only when two seats on that side played it (mirror matches). Same group rules as the
// names: Team 1 slots on this card's team, opponent slots on the other team, either seat, empty slots ignored.
// The same rules live in MatchTeamFilter.cs (the history API searches the full list, not only the newest 200).
(() => {
  const norm = s => String(s || "").normalize("NFKC").trim().toLowerCase();
  const TEAM_KEYS = ["you", "teammate"], FOE_KEYS = ["opponent1", "opponent2"], ALL_KEYS = [...TEAM_KEYS, ...FOE_KEYS];
  // the local calendar day of a time ("utc" = the UTC day instead; replay save times are real UTC and use the local day too)
  const dayKey = (d, utc) => {
    if (!d) return "";
    const t = new Date(d); if (isNaN(t)) return "";
    return utc ? t.toISOString().slice(0, 10) : new Date(t.getTime() - t.getTimezoneOffset() * 6e4).toISOString().slice(0, 10);
  };
  const inDates = (state, d, utc) => {
    const k = dayKey(d, utc);
    if (state.from && (!k || k < state.from)) return false;
    if (state.to && (!k || k > state.to)) return false;
    return true;
  };
  // Every filled search row must be a DIFFERENT player of the match (order doesn't matter). Backtracking, so a broad row
  // ("any player on Unicorn") never uses up the only player a narrower row ("Amuro on Unicorn") could match.
  // players: [{ name, suit }]; rows: [{ name, suit }] (blank fields = any).
  // [2026-11-23] a name picked from the player menu matches that player exactly; a typed name still matches any part
  // The label the page shows: a name, or "Pilot #N" when that number is on screen (no stored name).
  const displayName = p => p && p.name ? p.name : (p && p.pilotId ? "Pilot #" + p.pilotId : (p && p.cardId ? String(p.cardId) : ""));
  const rowFits = (s, p) => {
    if (s.suit && String(p.suit) !== String(s.suit)) return false;
    if (!s.name) return true;
    const want = norm(s.name), shown = norm(displayName(p));
    if (s.exact) return shown === want;
    if (shown.includes(want)) return true;
    // only match a player / card id when it is what the page shows (unnamed seat)
    if (!p.name && p.pilotId) {
      const id = String(p.pilotId);
      if (id.includes(want) || norm("Pilot #" + id).includes(want)) return true;
    }
    if (!p.name && p.cardId && String(p.cardId).includes(want)) return true;
    return false;
  };
  function matchPlayers(players, rows) {
    const want = (rows || []).filter(s => s && (s.name || s.suit));
    if (!want.length) return true;
    const ps = players || [];
    if (want.length > ps.length) return false;
    const used = new Array(ps.length).fill(false);
    const go = i => {
      if (i === want.length) return true;
      for (let j = 0; j < ps.length; j++) {
        if (used[j] || !rowFits(want[i], ps[j])) continue;
        used[j] = true;
        if (go(i + 1)) return true;
        used[j] = false;
      }
      return false;
    };
    return go(0);
  }
  // Team queries vs the player's own team, opponent queries vs the other team; both groups AND together.
  const matchTeams = (team, foes, teamRows, foeRows) => matchPlayers(team, teamRows) && matchPlayers(foes, foeRows);

  // Names already entered in other boxes (exact equality after NFKC / case fold). Partial typing is not "picked".
  function takenNames(state, exceptKey) {
    const out = new Set();
    for (const k of ALL_KEYS) {
      if (k === exceptKey) continue;
      const n = norm(state?.[k]?.name);
      if (n) out.add(n);
    }
    return out;
  }
  function queriesFor(state, keys, exceptKey) {
    return keys.filter(k => k !== exceptKey).map(k => state[k] || { name: "", exact: false });
  }
  // matches: [{ team, foes }] or { either: true, a, b }. box: you | teammate | opponent1 | opponent2.
  // Counts players on the matching side of every match that already fits the OTHER boxes (this box is ignored).
  // Names already in another box are omitted. Returns [{ name, count }] sorted by name.
  function suggestForBox(matches, state, box) {
    const forTeam = TEAM_KEYS.includes(box);
    const teamRows = queriesFor(state, TEAM_KEYS, forTeam ? box : null);
    const foeRows = queriesFor(state, FOE_KEYS, forTeam ? null : box);
    const taken = takenNames(state, box);
    const by = new Map();
    const addSide = (ps, seen) => {
      for (const p of ps || []) {
        if (p && p.human === false) continue;
        const label = displayName(p);
        if (!label || label === "CPU") continue;
        const k = norm(label);
        if (!k || taken.has(k) || seen.has(k)) continue;
        seen.add(k);
        const cur = by.get(k);
        if (cur) cur.count++;
        else by.set(k, { name: label, count: 1 });
      }
    };
    for (const m of matches || []) {
      const seen = new Set();
      if (m && m.either) {
        if (matchTeams(m.a, m.b, teamRows, foeRows)) addSide(forTeam ? m.a : m.b, seen);
        if (matchTeams(m.b, m.a, teamRows, foeRows)) addSide(forTeam ? m.b : m.a, seen);
      } else if (m && matchTeams(m.team, m.foes, teamRows, foeRows)) {
        addSide(forTeam ? m.team : m.foes, seen);
      }
    }
    return [...by.values()].sort((a, b) => a.name.localeCompare(b.name));
  }

  /// [2026-11-28] The menu for one box of the team search. part "name" = the player box, "suit" = the Suit box under it.
  /// A candidate is listed when the match still fits ALL boxes with that candidate put into this slot (the slot's other
  /// half, the other boxes' picks and "a different seat for every box" included). Names already in another box are left out.
  /// Returns [{ name, count }] (names, sorted) or [{ id, count }] (suits, unsorted: the page labels and sorts them).
  function suggestBox(matches, state, box, part) {
    const forTeam = TEAM_KEYS.includes(box);
    const taken = takenNames(state, box);
    const own = state[box] || {};
    const rowsWith = repl => ({ t: TEAM_KEYS.map(k => k === box ? repl : (state[k] || {})), f: FOE_KEYS.map(k => k === box ? repl : (state[k] || {})) });
    const by = new Map();
    const side = (team, foes) => {
      const seen = new Set();
      for (const p of (forTeam ? team : foes) || []) {
        let key, label = "", id = 0, repl;
        if (part === "suit") {
          id = Number(p && p.suit); if (!(id > 0)) continue;
          key = String(id); repl = { name: own.name || "", exact: !!own.exact, suit: key };
        } else {
          if (!p || p.human === false) continue;
          label = displayName(p); if (!label || label === "CPU") continue;
          key = norm(label); if (!key || taken.has(key)) continue;
          repl = { name: label, exact: true, suit: own.suit || "" };
        }
        if (seen.has(key)) continue;
        const r = rowsWith(repl);
        if (!matchTeams(team, foes, r.t, r.f)) continue;
        seen.add(key);
        const cur = by.get(key);
        if (cur) cur.count++; else by.set(key, part === "suit" ? { id, count: 1 } : { name: label, count: 1 });
      }
    };
    for (const m of matches || []) {
      if (m && m.either) { side(m.a, m.b); side(m.b, m.a); }
      else if (m) side(m.team, m.foes);
    }
    const out = [...by.values()];
    return part === "suit" ? out : out.sort((a, b) => a.name.localeCompare(b.name));
  }

  /// [2026-11-28] Stage + Game mode selects (Match history and Replays share them). state: { stage, mode } (strings, ""
  /// = any). labels: { stage(id) → text, mode(key) → text }. root.setOptions(stages [id…], modes [key…]) refills the
  /// lists with only the values present in the data (the current pick is always kept so it never silently vanishes).
  function stageModeBar(state, labels, onChange) {
    const mk = (aria, key) => { const sel = el("select", { "aria-label": aria }); sel.addEventListener("change", () => { state[key] = sel.value; onChange(); }); return sel; };
    const stage = mk("Stage", "stage"), mode = mk("Game mode", "mode");
    const fill = (sel, any, items, cur) => {
      const have = items.map(i => String(i[0]));
      const all = cur && !have.includes(String(cur)) ? [...items, [cur, labels === null ? cur : (sel === stage ? labels.stage(cur) : labels.mode(cur))]] : items;
      sel.replaceChildren(el("option", { value: "", text: any }), ...all.map(([v, text]) => el("option", { value: String(v), text })));
      sel.value = cur || "";
    };
    const root = el("div", { class: "row rfilter rstagemode" },
      el("label", {}, el("span", { text: "Stage" }), stage), el("label", {}, el("span", { text: "Game mode" }), mode));
    root.setOptions = (stages, modes, extraMode) => {
      const st = [...new Set((stages || []).map(Number).filter(n => n > 0))].map(n => [String(n), labels.stage(n)]).sort((a, b) => a[1].localeCompare(b[1]));
      const md = [...new Set(modes || [])].map(m => [m, labels.mode(m)]).sort((a, b) => a[1].localeCompare(b[1]));
      if (extraMode) md.push(extraMode);
      fill(stage, "All stages", st, state.stage);
      fill(mode, "All modes", md, state.mode);
    };
    root.reset = () => { state.stage = ""; state.mode = ""; };
    return root;
  }

  const isoDay = d => new Date(d.getTime() - d.getTimezoneOffset() * 6e4).toISOString().slice(0, 10);

  /// Date range + "My matches" bar. state: { from, to, mine }; onChange() after any edit.
  function dateBar(state, onChange, opts) {
    opts = opts || {};
    const from = el("input", { type: "date", "aria-label": "From", value: state.from || "" });
    const to = el("input", { type: "date", "aria-label": "To", value: state.to || "" });
    const mine = el("input", { type: "checkbox", checked: !!state.mine });
    const set = () => { state.from = from.value; state.to = to.value; state.mine = mine.checked; onChange(); };
    [from, to, mine].forEach(i => i.addEventListener("change", set));
    const quick = (label, days) => el("button", { type: "button", class: "ghost", text: label, onclick: () => {
      if (days == null) { from.value = ""; to.value = ""; }
      else { const t = new Date(); from.value = isoDay(new Date(t.getTime() - days * 864e5)); to.value = isoDay(t); }
      set(); } });
    return el("div", { class: "row rfilter" }, el("label", {}, "From ", from), el("label", {}, "To ", to),
      quick("Today", 0), quick("7 days", 7), quick("30 days", 30), quick("All", null),
      opts.mine === false ? null : el("label", { class: "chk", title: opts.mineTitle || "" }, mine, " " + (opts.mineLabel || "My matches")));
  }

  /// [2026-11-23] Player picker: a search box that drops down the players in this list (instead of a <datalist>, which
  /// most phones and some desktop browsers hide until you type). Opens on focus / click / ArrowDown, filters as you
  /// type (any part of the name, accents and width folded), ↑ ↓ Enter Esc and Tab work, mouse and touch pick. A picked
  /// name matches that player exactly; typed text keeps matching any part. players: [{ name, count }].
  /// opts.getPlayers(): fresh list each time the menu opens (contextual suggestions). opts.isTaken(name): a typed or
  /// pasted name already used in another box — the value is not applied and opts.onTaken() can show a note.
  let pickerSeq = 0;
  function playerPicker(players, s, onChange, opts) {
    opts = opts || {};
    const id = "mfpick" + (++pickerSeq);
    const input = el("input", { type: "search", role: "combobox", autocomplete: "off", spellcheck: "false", "aria-autocomplete": "list", "aria-expanded": "false",
      "aria-controls": id, "aria-label": opts.label || "Player", placeholder: opts.placeholder || "Any player", value: s.name || "" });
    const list = el("ul", { class: "mfpick-list", id, role: "listbox", "aria-label": (opts.label || "Player") + " choices", hidden: true });
    const clear = el("button", { type: "button", class: "mfpick-clear", "aria-label": "Clear player", title: "Clear player", hidden: !s.name, text: "×" });
    const box = el("div", { class: "mfpick" + (s.exact && s.name ? " picked" : "") }, input, clear, list);
    let shown = [], active = -1;
    const pool = () => (typeof opts.getPlayers === "function" ? (opts.getPlayers() || []) : (players || []));
    const taken = n => !!(n && opts.isTaken && opts.isTaken(n));
    const set = (name, exact) => {
      if (taken(name)) { s.name = ""; s.exact = false; input.value = ""; clear.hidden = true; box.classList.remove("picked"); opts.onTaken && opts.onTaken(); onChange(); return; }
      opts.onOk && opts.onOk();
      s.name = name; s.exact = !!(exact && name);
      input.value = name; clear.hidden = !name; box.classList.toggle("picked", s.exact);
      onChange();
    };
    const mark = (i) => {
      active = i;
      [...list.children].forEach((li, j) => { li.classList.toggle("on", j === i); li.setAttribute("aria-selected", String(j === i)); });
      if (i >= 0 && list.children[i]) { input.setAttribute("aria-activedescendant", list.children[i].id); list.children[i].scrollIntoView({ block: "nearest" }); }
      else input.removeAttribute("aria-activedescendant");
    };
    const close = () => { list.hidden = true; input.setAttribute("aria-expanded", "false"); mark(-1); };
    const open = () => {
      const q = s.exact ? "" : norm(input.value);
      const src = pool();
      shown = src.filter(p => !q || norm(p.name).includes(q));
      list.replaceChildren(...(shown.length ? shown.map((p, i) => el("li", { id: `${id}-${i}`, role: "option", "aria-selected": "false",
        class: s.exact && norm(p.name) === norm(s.name) ? "cur" : null,
        onpointerdown: e => e.preventDefault(),            // keep focus in the box so the pick isn't lost to blur
        onclick: () => { set(p.name, true); close(); } },
        el("span", { class: "mfpick-name", "data-no-i18n": "", text: p.name }), p.count ? el("span", { class: "mfpick-n", text: String(p.count) }) : null))
        : [el("li", { class: "mfpick-none", role: "presentation", text: src.length ? "No player matches." : "No player names in this list yet." })]));
      list.hidden = false; input.setAttribute("aria-expanded", "true"); mark(-1);
    };
    const refreshIfOpen = () => { if (!list.hidden) open(); };
    input.addEventListener("focus", open);
    input.addEventListener("click", () => { if (list.hidden) open(); });
    input.addEventListener("input", () => {
      s.exact = false; box.classList.remove("picked");
      const raw = input.value;
      if (taken(raw)) { s.name = ""; clear.hidden = !raw; opts.onTaken && opts.onTaken(); onChange(); open(); return; }
      opts.onOk && opts.onOk();
      s.name = raw; clear.hidden = !raw; onChange(); open();
    });
    input.addEventListener("blur", () => {
      if (taken(input.value)) { input.value = ""; s.name = ""; s.exact = false; clear.hidden = true; box.classList.remove("picked"); opts.onTaken && opts.onTaken(); onChange(); }
      setTimeout(close, 120);
    });
    input.addEventListener("keydown", e => {
      const n = shown.length;
      if (e.key === "ArrowDown") { e.preventDefault(); if (list.hidden) open(); else if (n) mark(active < n - 1 ? active + 1 : 0); }
      else if (e.key === "ArrowUp") { e.preventDefault(); if (list.hidden) open(); else if (n) mark(active > 0 ? active - 1 : n - 1); }
      else if (e.key === "Enter") { if (!list.hidden && active >= 0 && shown[active]) { e.preventDefault(); set(shown[active].name, true); } close(); }
      else if (e.key === "Escape") { if (!list.hidden) { e.preventDefault(); close(); } else if (input.value) { e.preventDefault(); set("", false); } }
      else if (e.key === "Tab") close();
    });
    clear.addEventListener("click", () => { set("", false); input.focus(); });
    box.refreshIfOpen = refreshIfOpen;
    return box;
  }

  /// Player + suit search lines. rows: [{ name, suit, exact }] (edited in place); names: [string]; suits: [[id, label]];
  /// opts.counts: Map name → matches it's in (shown in the player menu).
  function searchLines(rows, names, suits, onChange, opts) {
    opts = opts || {};
    const players = names.map(n => ({ name: n, count: opts.counts?.get(n) || 0 }));
    const line = (s, i) => {
      const n = playerPicker(players, s, onChange, { label: `Player ${i + 1}` });
      const m = el("select", { "aria-label": `Player ${i + 1} suit` }, el("option", { value: "", text: "Any suit" }), ...suits.map(([id, label]) => el("option", { value: String(id), text: label })));
      m.value = s.suit || "";
      m.addEventListener("change", () => { s.suit = m.value; onChange(); });
      return el("div", { class: "rsearch-line" }, el("b", { text: `Player ${i + 1}` }), n, m);
    };
    return [...rows.map(line), el("p", { class: "hint", text: opts.hint || "Pick a player, a suit, or both. With two lines filled, both have to be in the same replay (on either team)." })];
  }

  /// [2026-11-28] Suit picker under a player box: type-ahead over the suits on offer, pick one to apply it (typing alone
  /// does not filter until a suit is picked). slot: { suit } (id as a string, "" = any). getSuits(): [{ id, name, count }].
  function suitPicker(slot, getSuits, onChange, opts) {
    opts = opts || {};
    const label = id => (window.exvs2SuitDisplay ? window.exvs2SuitDisplay(id, "") : "") || ("MS #" + id);
    let last = [];
    const proxy = { name: slot.suit ? label(slot.suit) : "", exact: !!slot.suit };
    const box = playerPicker([], proxy, () => {
      if (proxy.exact && proxy.name) { const hit = last.find(x => norm(x.name) === norm(proxy.name)); if (hit) slot.suit = String(hit.id); }
      else slot.suit = "";
      onChange();
    }, {
      label: opts.label || "Suit", placeholder: opts.placeholder || "Any suit",
      getPlayers: () => { last = (getSuits() || []).map(x => ({ id: x.id, name: label(x.id), count: x.count })).sort((a, b) => a.name.localeCompare(b.name)); return last; }
    });
    box.classList.add("mfsuit");
    return box;
  }

  /// [2026-11-24] Four name boxes: Team 1 (Teammate 1, Teammate 2) and Opponents (Opponent 1, Opponent 2), plus Clear.
  /// state: { you, teammate, opponent1, opponent2 } each { name, exact }. teamNames / foeNames: [string] or
  /// [{ name, count }] used when opts.suggest is omitted. opts.suggest(boxKey) returns the contextual list for that
  /// box (already excluding names in other boxes). Empty boxes are ignored; filled boxes are ANDed, seats in a group
  /// in either order. The same player cannot be in two boxes.
  function teamSearch(state, teamNames, foeNames, onChange, opts) {
    opts = opts || {};
    const list = (src) => (src || []).map(x => typeof x === "string" ? { name: x, count: opts.counts?.get(x) || 0 } : { name: x.name, count: x.count || 0 });
    const pickers = [];
    const refreshLists = () => pickers.forEach(p => p.refreshIfOpen && p.refreshIfOpen());
    const namesOf = (key) => {
      if (typeof opts.suggest === "function") return opts.suggest(key) || [];
      const src = (key === "you" || key === "teammate") ? teamNames : foeNames;
      const taken = takenNames(state, key);
      return list(src).filter(p => !taken.has(norm(p.name)));
    };
    const field = (s, key, label, ph) => {
      if (s.suit == null) s.suit = "";
      const note = el("p", { class: "hint rteam-dup", hidden: true, role: "status", text: "That player is already in another box." });
      const box = playerPicker([], s, ev => {
        onChange(ev);
        refreshLists();
      }, {
        label, placeholder: ph, getPlayers: () => namesOf(key),
        isTaken: n => takenNames(state, key).has(norm(n)),
        onTaken: () => { note.hidden = false; },
        onOk: () => { note.hidden = true; }
      });
      pickers.push(box);
      // [2026-11-28] the Suit box under the player box (opts.suits(key) → [{ id, name, count }])
      let suitBox = null;
      if (typeof opts.suits === "function") {
        suitBox = suitPicker(s, () => opts.suits(key), ev => { onChange(ev); refreshLists(); }, { label: label + " suit", placeholder: "Any suit" });
        pickers.push(suitBox);
      }
      return el("div", { class: "rteam-field" }, el("span", { text: label }), box, suitBox, note);
    };
    const group = (title, a, b) => el("div", { class: "rteam-group" }, el("h3", { text: title }), el("div", { class: "rteam-fields" }, a, b));
    const clear = el("button", { type: "button", class: "ghost rteam-clear", text: "Clear", onclick: () => {
      for (const k of ALL_KEYS) { state[k].name = ""; state[k].exact = false; state[k].suit = ""; }
      onChange({ clear: true });
    } });
    const S1 = "A Suit box under a player box means that player used that suit.", S2 = "A suit with no player is any player who used it, and the same suit in two boxes needs two players who used it.";
    const hint0 = opts.hint || "Type a name (or a player number shown as Pilot #…), or open a box to see players who appear with the other boxes' picks. Empty boxes are ignored. Both Team 1 boxes have to be on your team (in either seat), and both opponent boxes have to be on the other team (in either seat). The same player can't be in two boxes.";
    const hint = hint0 + (typeof opts.suits === "function" ? " " + S1 + " " + S2 : "");
    const root = el("div", { class: "rteam-search" },
      el("div", { class: "rteam-groups" },
        group("Team 1", field(state.you, "you", "Teammate 1", "Teammate 1"), field(state.teammate, "teammate", "Teammate 2", "Teammate 2")),
        group("Opponents", field(state.opponent1, "opponent1", "Opponent 1", "Opponent 1"), field(state.opponent2, "opponent2", "Opponent 2", "Opponent 2"))),
      clear,
      el("p", { class: "hint", text: hint }));
    root.refreshLists = refreshLists;
    return root;
  }

  /// Sorted unique human names (and how many matches each is in) and [suitId, label] pairs from many matches' players
  /// ([{ name, suit, human }]).
  function choices(matches, suitLabel) {
    const counts = new Map();
    for (const ps of matches) for (const n of new Set(ps.filter(p => p.human !== false && p.name).map(p => p.name))) counts.set(n, (counts.get(n) || 0) + 1);
    const names = [...counts.keys()].sort((a, b) => a.localeCompare(b));
    const suits = [...new Map(matches.flatMap(ps => ps.filter(p => Number(p.suit) > 0).map(p => [Number(p.suit), suitLabel(p)]))).entries()]
      .sort((a, b) => String(a[1]).localeCompare(String(b[1])));
    return { names, suits, counts };
  }

  window.exvs2MatchFilter = { norm, dayKey, inDates, matchPlayers, matchTeams, displayName, takenNames, suggestForBox, suggestBox, stageModeBar, suitPicker, dateBar, searchLines, teamSearch, choices, playerPicker };
})();
