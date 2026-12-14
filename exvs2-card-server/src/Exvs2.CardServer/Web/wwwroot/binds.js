"use strict";
// Controls page: keyboard + controller binds per game folder (docs/INPUT-BINDS.md). Loaded after app.js and parity.js.
// Keyboard: "Bind" waits for the next key and writes the hook's key name. Controllers: the browser Gamepad API, only
// when this page is opened on the server PC, mapped to the 1-based button numbers the game stores.
(() => {
  const LABEL = { AB: "A+B", BC: "B+C", AC: "A+C", ABC: "A+B+C", Up: "Up", Down: "Down", Left: "Left", Right: "Right", Start: "Start", Coin: "Coin", Card: "Card", Test: "Test", Service: "Service", Kill: "Kill" };
  const lab = a => LABEL[a] || a;
  const GROUPS = [["Directions", ["Up", "Down", "Left", "Right"]], ["Buttons", ["A", "B", "C", "D"]], ["Cab and menu", ["Start", "Coin", "Card", "Test", "Service", "Kill"]]];
  const COMBOS = ["AB", "BC", "AC", "ABC"];   // [2026-11-19] item 35: their own collapsible group
  let axesOpen = false;                        // "Show axes" stays open across live redraws
  const SYS = { Test: "test menu", Service: "service", Kill: "closes the game", Coin: "insert coin", Card: "card reader" };

  // KeyboardEvent.code → the hook's key name (Windows virtual-key names). Null = the hook has no name for it.
  const CODE = { Enter: "Return", NumpadEnter: "Return", Escape: "Esc", Space: "Space", Backspace: "Backspace", Tab: "Tab", Pause: "Pause", PageUp: "PgUp", PageDown: "PgDown", End: "End", Home: "Home",
    ArrowLeft: "LeftArr", ArrowUp: "UpArr", ArrowRight: "RightArr", ArrowDown: "DownArr", Insert: "Insert", Delete: "Delete",
    NumpadMultiply: "* (NumPad)", NumpadAdd: "+ (NumPad)", NumpadSubtract: "- (NumPad)", NumpadDecimal: ". (NumPad)", NumpadDivide: "/ (NumPad)" };
  const keyName = e => {
    const c = e.code || "";
    if (/^Key[A-Z]$/.test(c)) return c.slice(3);
    if (/^Digit[0-9]$/.test(c)) return c.slice(5);
    if (/^Numpad[0-9]$/.test(c)) return c.slice(6) + " (NumPad)";
    if (/^F([1-9]|1[0-9]|2[0-4])$/.test(c)) return c;
    return CODE[c] || null;
  };

  // BEGIN pad numbering (the block up to END pad numbering is run on its own by the tests)
  // Browser "standard" button index → the game's 1-based button number.
  // xbox: XInput order (1 A, 2 B, 3 X, 4 Y, 5 LB, 6 RB, 7 Back, 8 Start, 9 LS, 10 RS), also what "Controller (XBOX 360 For Windows)" shows in Windows.
  // ps: DirectInput order of a PS4 pad / PS4-mode stick (1 Square, 2 Cross, 3 Circle, 4 Triangle, 5 L1, 6 R1, 7 L2, 8 R2, 9 Share, 10 Options, 11 L3, 12 R3, 13 PS, 14 Touchpad).
  const MAPS = {
    xbox: { 0: 1, 1: 2, 2: 3, 3: 4, 4: 5, 5: 6, 8: 7, 9: 8, 10: 9, 11: 10 },
    ps: { 0: 2, 1: 3, 2: 1, 3: 4, 4: 5, 5: 6, 6: 7, 7: 8, 8: 9, 9: 10, 10: 11, 11: 12, 16: 13, 17: 14 },
  };
  // Firefox on Linux (2026-12-13): it lays a pad out from the kernel's key codes, not from a PS4 table. A stick that fills the codes
  // in order, like a Razer Panthera (HID buttons 1-14 = codes 0x130-0x13d), gets the 17 standard slots by code, then every other code
  // appended: 19 buttons, with index 17 = code 0x132 (Circle) and 18 = 0x135 (R1). So index 0 is Square, not Cross, and the PS4 table
  // above would number every button wrong. Value = the game's PS4-order number for that code. Indexes 12-15 (D-pad) never get here.
  const PS_FIREFOX = { 0: 1, 1: 2, 2: 5, 3: 4, 4: 7, 5: 8, 6: 9, 7: 10, 8: 11, 9: 12, 10: 14, 16: 13, 17: 3, 18: 6 };
  // Firefox ids start with the vendor and product ("1532-0401-Razer Razer Panthera PS4"); Chrome and WebKit never put 19+ buttons on a standard pad.
  const firefoxPsLayout = pad => pad.mapping === "standard" && (pad.buttons?.length || 0) >= 19 && /^[0-9a-f]{4}-[0-9a-f]{4}-/i.test(pad.id || "");
  const SCHEME = { auto: "Automatic", raw: "As the pad reports it (DirectInput order)", xbox: "Xbox / XInput order", ps: "PlayStation 4 order" };
  const schemeFor = (pad, pick) => {
    if (pick && pick !== "auto") return pick;
    const id = (pad.id || "").toLowerCase();
    if (/xinput|xbox/.test(id)) return "xbox";
    if (pad.mapping !== "standard") return "raw";
    if (/054c|playstation|dualshock|wireless controller|panthera|ps4/.test(id)) return "ps";
    return "unknown";
  };
  // → { n: number } or { why: text } for one browser button index.
  const gameButton = (pad, i, scheme) => {
    if (scheme === "raw") return { n: i + 1 };
    if (scheme === "unknown") return { why: "This page can't tell this pad's button numbers. Pick a numbering above, or type the number Windows shows in \"Set up USB game controllers\"." };
    if (pad.mapping === "standard" && i >= 12 && i <= 15) return { why: "D-pad: the game reads directions from the stick and D-pad itself; they aren't in the file, so they can't be rebound here." };
    const n = (scheme === "ps" && firefoxPsLayout(pad) ? PS_FIREFOX : MAPS[scheme])[i];
    if (n) return { n };
    if (scheme === "xbox" && (i === 6 || i === 7)) return { why: "Xbox-style triggers are analog in XInput; this page doesn't know a button number the game would take for them, so it won't guess." };
    if (scheme === "xbox" && i === 16) return { why: "The Xbox Guide button isn't given to games." };
    return { why: `Browser button ${i} has no known game number in this numbering.` };
  };
  // END pad numbering

  let data = null, folder = null, edits = {}, editsByCab = {}, padMoves = [], capture = null, scheme = {}, preview = null, tab = "cab-controller", lastEdit = null;
  // Also true on Setup's Controller step while that step is on screen (same Controls UI, reused).
  const pageOn = () => document.body.dataset.page === "binds" || (document.body.dataset.page === "setup" && !!$("[data-step=controller]") && !$("[data-step=controller]").hidden);
  const split = v => (v || "").split(",").map(s => s.trim()).filter(Boolean);
  const join = l => [...new Set(l)].join(",");

  const sectionById = id => folder?.sections.find(s => s.id === id);
  const current = (s, a) => edits[s.id]?.binds?.[a] ?? join(s.binds[a] || []);
  const orig = (s, a) => join(s.binds[a] || []);
  const sameSet = (x, y, kb) => { const n = v => split(v).map(t => kb ? t.toLowerCase() : t).sort().join(","); return n(x) === n(y); };
  const noteKind = n => / triggers | is stored as /.test(n) ? "info" : / is bound to /.test(n) ? "warn" : "";
  const setBind = (s, a, v) => {
    edits[s.id] ??= {}; edits[s.id].binds ??= {};
    if (sameSet(v, orig(s, a), s.kind === "keyboard")) delete edits[s.id].binds[a]; else edits[s.id].binds[a] = v;
    const tr = $(`tr[data-s="${s.id}"][data-a="${a}"]`);
    if (tr) { $("input", tr).value = v; drawChips($(".chips", tr), v); tr.classList.toggle("dirty", edits[s.id].binds[a] !== undefined); }
    updateComboCount(s);
    vizBinds();
  };

  function stopCapture(msg) {
    if (!capture) return;
    clearTimeout(capture.timer);
    $(`tr[data-s="${capture.s.id}"][data-a="${capture.a}"]`)?.classList.remove("capturing");
    if (capture.btn) capture.btn.textContent = capture.btn.dataset.icon || (capture.add ? "Add" : "Bind");
    capture = null;
    if (msg) banner(msg, "warn");
  }
  function startCapture(s, a, add, btn) {
    stopCapture();
    if (s.kind === "controller" && srv?.available && srv.pads.length) return serverCapture(s, a, add, btn);
    if (s.kind === "controller" && !padsAllowed()) return banner(padWhy(), "warn");
    capture = { s, a, add, btn, timer: setTimeout(() => stopCapture("Nothing pressed in 8 seconds; bind cancelled."), 8000), base: snapshotPads() };
    btn.textContent = "…";
    $(`tr[data-s="${s.id}"][data-a="${a}"]`)?.classList.add("capturing");
    banner(s.kind === "keyboard" ? `Press the key for ${lab(a)} (${s.label}). Wait 8 seconds to cancel.` : `Press the pad button for ${lab(a)} (${s.label}). Sticks and D-pad can't be bound. Wait 8 seconds to cancel.`);
  }
  function finishCapture(token) {
    const { s, a, add } = capture;
    stopCapture();
    const v = add ? join([...split(current(s, a)), token]) : token;
    setBind(s, a, v);
    banner(`${s.label} · ${lab(a)} → ${v}. Not saved yet: Preview Changes and Save, then confirm.`);
  }

  // ---- pads read by this program on the server PC (works from any browser) ----
  let srv = null, srvTimer = null;
  const srvSection = id => srv?.sections.find(x => x.folder === folder?.name && x.id === id);
  async function serverCapture(s, a, add, btn) {
    capture = { s, a, add, btn, timer: 0 };
    btn.textContent = "…";
    $(`tr[data-s="${s.id}"][data-a="${a}"]`)?.classList.add("capturing");
    const want = srvSection(s.id)?.matched;
    banner(`Press the pad button for ${lab(a)} (${s.label}) on the server PC's pad${want ? " (" + padName(want) + ")" : ""}. Sticks, D-pad and analog triggers can't be bound. Wait 8 seconds to cancel.`);
    try {
      const r = await api("/api/op/pads/capture", {});
      if (!capture || capture.s !== s || capture.a !== a) return;
      if (!r.ok) return stopCapture(r.message);
      finishCapture(String(r.button));
      if (want && r.key !== want) banner(`Bound ${lab(a)} → ${r.button}, but that press came from ${padName(r.key)}, not the pad this section uses (${padName(want)}). Use "Use this pad" if that's the one you want.`, "warn");
    } catch (e) { stopCapture(e.message); }
  }
  // A pad can read as XInput (x0) and DirectInput (d1) at once: find it by any of its keys and say which one.
  const padOf = key => srv?.pads.find(x => x.key === key || (x.keys || []).includes(key));
  const where = p => [p.xinputSlot != null ? "XInput slot " + p.xinputSlot : null, p.directInputId != null ? "DirectInput #" + p.directInputId : null].filter(Boolean).join(" · ")
    || (p.api === "xinput" ? "XInput slot " + p.index : "DirectInput #" + p.index);
  const padName = key => { const p = padOf(key); return p ? `${(p.label || p.name)} (${where(p)})` : key; };
  // [2026-12-03 hotplug] A pad plugged in or unplugged while this screen is open shows up at once: the live pad poll
  // carries the server's pad-list revision (listRev), and a new revision reloads the list here. No Refresh needed.
  let padsSeq = 0, padsLoading = false;
  async function loadServerPads({ announce = false } = {}) {
    const seq = ++padsSeq, before = srv?.available ? (srv.pads || []) : null;
    let next;
    padsLoading = true;
    try { next = await api("/api/op/pads", undefined, { timeoutMs: 15000 }); } catch { next = null; }
    finally { if (seq === padsSeq) padsLoading = false; }
    if (seq !== padsSeq) return;   // a newer reload started: never draw an older list over it
    // [2026-12-05 controller freeze] A reload the live view started itself that fails or times out keeps the list on screen:
    // dropping it here used to stop the live pad view until Refresh was pressed. It tries again in a couple of seconds.
    if (!next && announce && srv?.available) { srvListAt = Date.now() + 1700; return; }
    srv = next;
    drawServerPads();
    if (announce && before && srv?.available) padsChanged(before, srv.pads || []);
  }
  // Toast for a plugged / unplugged pad, and the new pad picked for this cab when it has none yet (not saved).
  function padsChanged(before, after) {
    const had = new Set(before.flatMap(padKeys)), has = new Set(after.flatMap(padKeys));
    const added = after.filter(p => !padKeys(p).some(k => had.has(k)));
    const removed = before.filter(p => !padKeys(p).some(k => has.has(k)));
    for (const p of added) padToast(`Controller connected: ${(p.label || p.name)}`);
    for (const p of removed) padToast(`Controller disconnected: ${(p.label || p.name)}`, "warn");
    lastSrvTest = ""; lastPadsHtml = "";
    if (folder) {
      const s = pickSection(), ed = s ? edits[s.id] || {} : {};
      const hasPad = s && (ed.padKey || (srv?.pads || []).some(x => sectionsReading(x).some(r => r.id === s.id)));
      const fresh = added.find(p => !usedElsewhere(p).length);
      if (s && !hasPad && fresh && secEnabled(s) !== false) { pickPad(fresh.key); return; }
      drawPadPicker();
    }
  }
  function padToast(text, kind = "") {
    let host = $("#padtoasts");
    if (!host) { host = el("div", { id: "padtoasts", class: "padtoasts", role: "status", "aria-live": "polite" }); document.body.append(host); }
    const t = el("div", { class: "padtoast" + (kind ? " " + kind : ""), text });
    host.append(t);
    setTimeout(() => t.remove(), 4000);
  }
  window.exvs2PadToast = padToast;
  function drawServerPads() {
    const box = $("#srvpads"); if (!box) return;
    if (!srv) { box.replaceChildren(el("p", { class: "muted", text: "Couldn't ask this program for pads." })); $("#srvsummary").textContent = "Pads on the server PC: couldn't ask"; return; }
    const rows = [];
    if (!srv.available) rows.push(el("p", { class: "muted", text: srv.why }));
    else if (!srv.pads.length) rows.push(el("p", { class: "muted", text: "No pads found on the server PC. Plug one in, then Refresh." }), ...(srv.note ? [el("p", { class: "hint", text: srv.note })] : []));
    else rows.push(el("table", { class: "tbl" }, el("thead", {}, el("tr", {}, ...["Pad", "Type", "Used by", "Live"].map(t => el("th", { text: t })))),
      el("tbody", {}, ...srv.pads.map(p => el("tr", { "data-pad": p.key },
        el("td", { text: (p.label || p.name) }),
        el("td", { text: `${where(p)}${p.api === "xinput" ? "" : " · " + p.buttons + " buttons"}${p.modes?.length > 1 ? " · either mode" : ""}` }),
        el("td", { text: srv.sections.filter(x => x.matched === p.key && x.enabled).map(x => `${x.folder} ${x.label}`).join(", ") || "—" }),
        el("td", { class: "mono live", text: "…" }))))));
    // [2026-12-13 fight sticks] A stick the game numbers in Xbox order gets one plain line under the list.
    if (srv.available) for (const p of srv.pads) if (p.notice) rows.push(el("p", { class: "hint", "data-pad-notice": p.key }, el("span", { text: (p.label || p.name) + ": " }), el("span", { text: p.notice })));
    box.replaceChildren(...rows);
    // [2026-11-19] item 35: one summary line ("3 pads found · Show"), friendly Windows names; conflicts as a one-line banner.
    const names = srv.available ? srv.pads.map(p => p.name) : [];
    $("#srvsummary").textContent = !srv.available ? "Pads on the server PC: not available here" : !names.length ? "No pads found on the server PC" : `${names.length} pad${names.length === 1 ? "" : "s"} found: ${names.join(", ")}`;
    refreshConflicts();
    $$("[data-padadvice]").forEach(n => { const a = srvSection(n.dataset.padadvice)?.advice || []; n.replaceChildren(...a.map(t => el("li", { text: t }))); });
  }
  // Test input (2026-11-19): this program's own pad reader (/api/op/pads/state, the same one bind capture uses) is the
  // main source, so DirectInput-only pads (e.g. a Razer Panthera) and pads the browser hides still show up. The
  // browser Gamepad API is only the fallback when this program can't read pads.
  let srvStates = [], srvLast = null, srvPrev = {}, srvListAt = 0;
  const srvPad = padOf;
  const viaKey = key => key?.[0] === "x" ? "XInput slot " + key.slice(1) : "DirectInput #" + key?.slice(1);
  const padSource = (p, key) => p ? `${(p.label || p.name)} · ${key ? viaKey(key) : where(p)} · read by this program` : "";
  // Which sections of the shown folder read this pad: the one pointed at it, one whose device name is this pad's name, or,
  // in XInput mode, any Xbox-style pad (the game reads every XInput pad there; the number picks nothing).
  const sectionsReading = p => (srv?.sections || []).filter(x => x.folder === folder?.name && x.enabled &&
    (x.matched === p.key || (!x.hasPath && (x.deviceName || "").trim() && [p.name, p.label].some(n => (n || "").trim().toLowerCase() === x.deviceName.trim().toLowerCase()))
      || (x.mode === "XInput" && !x.matched && (p.xinputSlot != null || p.api === "xinput"))));
  // The raw state a section reads from this pad: its XInput state in XInput mode, else its DirectInput state.
  const stateFor = (p, mode) => { const k = mode === "XInput" ? (p.xinputSlot != null ? "x" + p.xinputSlot : p.key) : (p.directInputId != null ? "d" + p.directInputId : p.key); return { key: k, st: srvStates.find(x => x.key === k) }; };
  function noteServerPresses(states) {
    for (const st of states) {
      const before = srvPrev[st.key] || [];
      const n = st.pressed.find(b => !before.includes(b));
      if (n != null) { srvLast = { key: st.key, n, at: Date.now() }; autoPick(st.key); }
      srvPrev[st.key] = st.pressed;
    }
  }
  // [2026-12-02 items 22 and 23] The pad you press is the pad this cab uses: when this cab's controller section doesn't
  // match any pad yet, the first press picks that pad (same path as "Use this pad", not saved until Preview and Save).
  // Once per section per page, never over a pad another cab already uses, never during a Bind capture.
  const autoPicked = new Set();
  function autoPick(key) {
    if (capture) return;
    const s = pickSection(); if (!s || autoPicked.has(s.id)) return;
    const p = padOf(key); if (!p) return;
    if ((srv?.pads || []).some(x => sectionsReading(x).some(r => r.id === s.id))) return;   // already matched
    if (usedElsewhere(p).length) return;
    autoPicked.add(s.id);
    pickPad(p.key);
    banner(`Using the pad you just pressed (${(p.label || p.name)}). Press Preview Changes and Save to keep it.`);
  }
  let lastSrvTest = "";
  function drawServerTest() {
    const box = $("#tpads"); if (!box) return false;
    if (!srv?.available || !srv.pads.length) return false;
    const key = JSON.stringify([srvStates.map(p => [p.key, p.pressed, p.dpad, Object.values(p.axes).map(v => Math.round(v * 10))]), srvLast?.at, folder?.name, tab, axesOpen]);
    if (key === lastSrvTest) return true;
    lastSrvTest = key;
    $("#padhint").hidden = true;   // this program reads every pad; no browser button press needed
    const hits = new Set();
    const ctl = folder ? folder.sections.filter(s => s.kind === "controller") : [];
    const last = srvLast && srvPad(srvLast.key);
    const shown = new Set();
    // Test input lists every pad this program can read, so a press is visible even when another tab is selected.
    const cur = sectionById(tab), curCtl = cur?.kind === "controller" ? cur : null;
    const list = srv.pads;
    box.replaceChildren(...[
      el("p", { class: "mono", text: last ? `Last press: #${srvLast.n} on ${padSource(last, srvLast.key)}` : "Press a button on the pad this cab should use." }),
      curCtl && !list.some(p => sectionsReading(p).some(x => x.id === curCtl.id)) ? el("p", { class: "hint", text: `Press a button on the pad ${curCtl.label} should use.` }) : null,
      ...list.map(p => {
        if (shown.has(p.key)) return null; shown.add(p.key);
        const keys = p.keys?.length ? p.keys : [p.key];
        const states = keys.map(k => ({ k, st: srvStates.find(x => x.key === k) })).filter(x => x.st);
        if (!states.length) return null;
        const st = states[0].st;
        const lines = sectionsReading(p).filter(x => !curCtl || x.id === curCtl.id).map(x => {
          const s = ctl.find(c => c.id === x.id); if (!s) return null;
          const src = stateFor(p, x.mode); if (!src.st) return null;
          const parts = src.st.pressed.map(n => { const acts = actionsFor(s, String(n)); acts.forEach(a => hits.add(s.id + "|" + a)); return `#${n}${acts.length ? " → " + acts.map(lab).join(", ") : ""}`; });
          return el("div", { class: "mono", text: `${s.label} (${viaKey(src.key)}): ${parts.join(" · ") || "—"}` });
        }).filter(Boolean);
        const axes = Object.entries(st.axes).map(([k, v]) => `${k} ${v >= 0 ? "+" : ""}${v.toFixed(2)}`).join(" · ");
        return el("div", { class: "pad", "data-src": "server", "data-pad": p.key }, el("b", { text: (p.label || p.name) }),
          el("span", { class: "muted", text: `${where(p)} · read by this program · ${p.buttons} buttons` }),
          ...states.map(({ k, st: x }) => el("div", { class: "mono", text: `${viaKey(k)}: buttons ${x.pressed.map(n => "#" + n).join(", ") || "—"} · D-pad: ${x.dpad || "—"}` })),
          ...(lines.length ? lines : [el("div", { class: "muted", text: "No enabled section in this folder reads this pad (use \"Use this pad\" to pick it)." })]),
          axesBox(el("div", { class: "mono muted", text: axes })));
      })].filter(Boolean));
    $$("tr[data-s]").forEach(tr => { if (tr.dataset.kind === "controller") tr.classList.toggle("hit", hits.has(tr.dataset.s + "|" + tr.dataset.a)); });
    vizPads(hits, srvStates.map(x => ({ dpad: x.dpad, axes: x.axes, pressed: x.pressed.length, gamepad: x.key?.[0] === "x" })));
    return true;
  }
  let srvFails = 0;
  async function pollServerPads() {
    if (!pageOn()) { srvTimer = null; return; }
    // [2026-12-03 hotplug] The live poll runs whenever this program can read pads (even with none plugged in), so a
    // pad plugged in later is seen within about a second; listRev tells when the list changed.
    // [2026-12-05 controller freeze] Each ask gives up after 4 s (a request nobody answers used to end this loop for good), a
    // pad list reload no longer holds the live view up while it runs, only one reload runs at a time, and a failing Client is
    // asked less often until it answers again.
    if (srv?.available && !document.hidden) {
      try {
        const st = await api("/api/op/pads/state", undefined, { timeoutMs: 4000 });
        srvFails = 0;
        if (st.listRev != null && srv?.listRev != null && st.listRev !== srv.listRev && !padsLoading && Date.now() - srvListAt > 300) { srvListAt = Date.now(); loadServerPads({ announce: true }); }
        srvStates = st.pads; noteServerPresses(st.pads); drawServerTest(); drawPadLive();
        for (const p of st.pads) {
          const dev = padOf(p.key); if (dev && dev.keys?.length > 1 && p.key !== dev.keys[0]) continue;   // one live line per pad
          const td = $(`tr[data-pad="${dev ? dev.key : p.key}"] .live`); if (!td) continue;
          const axes = Object.entries(p.axes).map(([k, v]) => `${k} ${v >= 0 ? "+" : ""}${v.toFixed(2)}`).join(" · ");
          const text = `Buttons: ${p.pressed.join(", ") || "—"} · D-pad: ${p.dpad || "—"} · ${axes}`;
          if (td.textContent !== text) td.textContent = text;   // no DOM write (and no observer pass) when nothing moved
        }
      } catch { srvFails++; }
    }
    srvTimer = setTimeout(pollServerPads, (srv?.pads?.length ? 120 : 1000) * (1 + Math.min(srvFails, 8)));
  }
  // [2026-11-20 item 15] A section on XInput (Mode xinput-native) only leaves it when the person says so: a Controls save at
  // 11:38 dropped cab 2's XInput mode by accident. The server keeps the Mode line too unless modeChangeConfirmed is sent.
  const isXi = m => (m || "").trim().toLowerCase() === "xinput-native";
  function okToLeaveXInput(s, newMode, what) {
    if (!isXi(s.mode) || isXi(newMode)) return true;
    if (!confirm(`${folder?.name || "This cab"} ${s.label} uses XInput now (Mode xinput-native). Switch it to ${what}? Xbox-style pads keep fixed button numbers in XInput.`)) return false;
    (edits[s.id] ??= {}).modeConfirmed = true;
    return true;
  }
  // ---- easy pad picker (one pad per cab) ----
  // The yellow "shared between sections" banner follows unsaved picks and "Use it here instead", so it is not left
  // up after a switch that would already separate the pad.
  const pendingOff = (folderName, sectionId) => padMoves.some(m => m.fromFolder === folderName && m.fromSection === sectionId);
  function pendingSections() {
    return (srv?.sections || []).map(x => {
      if (pendingOff(x.folder, x.id)) return { ...x, enabled: false, matched: "" };
      if (x.folder !== folder?.name) return x;
      const ed = edits[x.id] || {};
      const enabled = ed.enabled ?? x.enabled;
      const matched = ed.padKey || x.matched;
      return { ...x, enabled, matched };
    }).filter(x => x.enabled);
  }
  // [2026-12-10 two cabs] Mirrors the game's input hook: a DirectInput section reads a pad by its device path, its name, or a
  // device number 0-15. Blank / 16 adds no match, so with no name and no path it reads no pad. XInput sections aren't
  // matched this way (every cab reads every Xbox-style pad), so they never count as "the same slot"; see xinputCabs().
  const xiSec = x => /xinput/i.test((x.folder === folder?.name && edits[x.id]?.mode !== undefined ? edits[x.id].mode : x.mode) || "");
  const numOf = x => { const d = (x.deviceId ?? "").trim(); return /^\d+$/.test(d) && +d <= 15 ? String(+d) : null; };
  const nameOf = x => ((x.folder === folder?.name && edits[x.id]?.deviceName !== undefined ? edits[x.id].deviceName : x.deviceName) || "").trim().toLowerCase();
  function samePhysicalPad(a, b) {
    if (xiSec(a) || xiSec(b)) return false;
    if (a.matched && b.matched) {
      const pa = padOf(a.matched), pb = padOf(b.matched);
      if (pa && pb) return pa.key === pb.key || padKeys(pa).includes(pb.key) || padKeys(pb).includes(pa.key);
      return a.matched === b.matched;
    }
    const na = nameOf(a), nb = nameOf(b);
    if (na && nb && na === nb) return true;
    const ia = numOf(a), ib = numOf(b);
    if (ia !== null && ia === ib) return true;
    const reads = (x, n, no) => !!n || !!x.hasPath || no !== null;
    if (na && !nb && reads(b, nb, ib)) return true;
    if (nb && !na && reads(a, na, ia)) return true;
    return false;
  }
  // Cabs (folders) with an enabled XInput controller section.
  const xinputCabs = secs => new Set(secs.filter(xiSec).map(x => x.folder));
  function refreshConflicts() {
    const cf = $("#padconflicts"); if (!cf) return;
    const secs = pendingSections();
    const lines = [];
    for (let i = 0; i < secs.length; i++)
      for (let j = i + 1; j < secs.length; j++) {
        if (!samePhysicalPad(secs[i], secs[j])) continue;
        const a = secs[i], b = secs[j];
        const p = padOf(a.matched) || padOf(b.matched);
        const what = p ? (p.label || p.name) : (a.matched || b.matched || "the same pad");
        lines.push(`${a.folder} ${a.label} and ${b.folder} ${b.label} both read ${what}: one pad would move both.`);
      }
    const xi = xinputCabs(secs).size >= 2;
    const xiText = "XInput can't be split per cab; both cabs read every Xbox-style pad. Use DirectInput with \"Use this pad\" for each cab.";
    cf.hidden = !lines.length && !xi;
    cf.replaceChildren(...(xi ? [el("div", { text: "⚠ " + xiText })] : []), ...(lines.length ? [el("details", {}, el("summary", { text: `⚠ ${lines.length === 1 ? "A pad is" : lines.length + " pads are"} shared between sections: one pad would move both. Details` }),
      el("ul", { class: "plain" }, ...lines.map(c => el("li", { text: c }))))] : []));
  }
  const KEYBOARD_ONLY = "15";
  const pickSection = () => { const t = sectionById(tab); return t?.kind === "controller" ? t : sectionById("cab-controller"); };
  const padKeys = p => p.keys?.length ? p.keys : [p.key];
  // Other cab folders' enabled controller sections reading this pad (any of its XInput / DirectInput keys).
  const usedElsewhere = p => (srv?.sections || []).filter(x => x.folder !== folder?.name && x.enabled && !pendingOff(x.folder, x.id) && x.matched && (x.matched === p.key || padKeys(p).includes(x.matched)));
  const recommended = p => p.xinputSlot != null ? "xinput" : "directinput";
  function drawPadPicker() {
    const sel = $("#padpick"); if (!sel) return;
    const s = pickSection();
    $("#padpickfor").textContent = s ? `${folder?.name || "this cab"} (${s.label})` : "this cab";
    if (!s || !srv?.available) { sel.replaceChildren(el("option", { value: "", text: srv?.available === false ? "Pads can only be listed on Windows" : "Looking for pads…" })); sel.disabled = true; drawPadChoices(sel); return; }
    const ed = edits[s.id] || {};
    const dev = String(ed.deviceId ?? s.deviceId ?? "").trim();
    const matched = srvSection(s.id)?.matched;
    const kbOnly = !secEnabled(s);
    // [2026-12-03] An unsaved pick (ed.padKey) wins over what the file points at. Before, the redraw after a click put
    // the highlight back on the saved pad (e.g. the Razer), so clicking another pad looked like it did nothing.
    const pending = ed.padKey && srv.pads.some(p => p.key === ed.padKey) ? ed.padKey : "";
    const cur = kbOnly ? "kb" : pending || (srv.pads.find(p => matched && padKeys(p).includes(matched))?.key || "");
    const opts = [el("option", { value: "", text: dev === "" || dev === "16" ? "No pad picked (device blank / 16) — pick one" : cur ? "" : `Device ${dev} (not plugged in) — pick one`, selected: !cur && !kbOnly, hidden: !!cur || kbOnly })];
    for (const p of srv.pads) {
      const api = recommended(p), others = usedElsewhere(p);
      const where = api === "xinput" ? "XInput slot " + p.xinputSlot : "DirectInput #" + (p.directInputId ?? p.index);
      const usedBy = [...new Set(others.map(x => x.folder))].join(", ");
      const o = el("option", { value: p.key, disabled: others.length > 0 && cur !== p.key, selected: cur === p.key,
        text: `${(p.label || p.name)} · ${where}${others.length ? " — used by " + usedBy : ""}` });
      if (others.length && cur !== p.key) o.dataset.why = `${(p.label || p.name)} is used by ${usedBy}.`;
      opts.push(o);
    }
    opts.push(el("option", { value: "kb", text: "Keyboard only (no pad)", selected: cur === "kb" }));
    sel.replaceChildren(...opts); sel.disabled = false;
    drawPadChoices(sel);
  }
  // [2026-11-23] Controller picker: the pads the server PC sees, one click assigns one to the selected cab's section.
  // The hidden #padpick select stays the single source of the choice (same values, same pickPad path).
  function drawPadChoices(sel) {
    const box = $("#padchoices"); if (!box) return;
    const items = [...sel.options].filter(o => o.value);
    if (!items.length) { box.replaceChildren(el("p", { class: "muted", text: sel.options[0]?.text || "Looking for pads…" })); return; }
    // [2026-12-03] Every listed pad can be clicked. [2026-12-04] A pad another cab uses stays clickable and offers
    // "Use it here instead" (which moves it here) instead of a dead button or a note with no action.
    const why = $("#padwhy") || (() => { const p = el("p", { id: "padwhy", class: "hint warn", role: "status", hidden: true }); box.after(p); return p; })();
    const showWhy = (nodes, on = true) => { why.hidden = !on; why.replaceChildren(...(on ? nodes.map(n => typeof n === "string" ? document.createTextNode(n) : n) : [])); };
    showWhy([], false);
    // Identical pads show as "Name (1)", "Name (2)": say how to tell them apart.
    const twinHint = $("#padtwin") || (() => { const n = el("p", { id: "padtwin", class: "hint", hidden: true }); box.after(n); return n; })();
    const twins = (srv?.pads || []).some(x => x.twin);
    twinHint.hidden = !twins;
    twinHint.textContent = twins ? "Two pads of the same model are plugged in. Press a button on one and see which one lights up in Test input, then pick it for this cab. Each cab keeps its own pad." : "";
    const markPick = key => {
      // The highlight must follow the click at once, even before the list is rebuilt.
      box.querySelectorAll(".padchoice").forEach(n => { const on = n.dataset.pad === key; n.classList.toggle("on", on); n.setAttribute("aria-selected", String(on)); });
    };
    box.replaceChildren(...items.map(o => {
      const [name, ...rest] = o.text.split(" · ");
      const blocked = !!o.dataset.why;
      const b = el("button", { type: "button", class: "padchoice" + (sel.value === o.value ? " on" : "") + (blocked ? " blocked" : ""), role: "option",
        "aria-selected": String(sel.value === o.value), "aria-disabled": String(!!sel.disabled), "data-pad": o.value, title: o.dataset.why || o.text,
        onclick: () => {
          if (sel.disabled) { showWhy([sel.options[0]?.text || "Pads can't be picked here."]); return; }
          if (blocked) {
            const usedBy = (o.dataset.why || "").replace(/^.+ is used by /, "").replace(/\.$/, "");
            showWhy([
              el("span", { text: o.dataset.why + " " }),
              el("button", { type: "button", class: "linkish", text: "Use it here instead", onclick: ev => { ev.preventDefault(); ev.stopPropagation(); takePadHere(o.value, usedBy); } }),
            ]);
            return;
          }
          showWhy([], false);
          if (sel.value === o.value) return;
          markPick(o.value);
          sel.value = o.value; pickPad(o.value); drawPadLive();
        } },
        el("span", { class: "padname", text: name }), rest.length ? el("span", { class: "padapi muted", text: rest.join(" · ") }) : "");
      return b;
    }));
  }
  function pickPad(v, opts = {}) {
    const s = pickSection(); if (!s) return;
    if (!opts.take && folder?.name) padMoves = padMoves.filter(m => m.toFolder !== folder.name);
    const ed = edits[s.id] ??= {};
    const set = (k, val, orig) => { if ((val ?? "") === (orig ?? "")) delete ed[k]; else ed[k] = val; };
    if (v === "kb") {
      // Keyboard only: turn the section off and leave Mode/Name off the write (the server comments them out).
      // Never write Name=Keyboard only or leave a Mode line on a disabled section — that can stop the keyboard working.
      ed.enabled = false;
      delete ed.deviceId; delete ed.deviceName; delete ed.mode; delete ed.padKey; delete ed.padPath;
      if (sectionById(tab) === s && $("#secenabled")) $("#secenabled").checked = false;
      banner(`${s.label} will be keyboard only: the controller section is turned off, and Mode and Name are commented out so they can't stop the keyboard working. Not saved yet: Preview Changes and Save, then confirm.`);
    } else {
      const p = padOf(v); if (!p) return;
      if (!opts.take && usedElsewhere(p).length) { showPadTaken(p); return; }
      const api = recommended(p), as = (p.modes || []).find(m => m.api === api) || p.assign;
      // a DirectInput-only pad (e.g. Razer Panthera) is an explicit choice, so leaving XInput is confirmed by picking it
      if (isXi(s.mode) && !isXi(as.mode)) ed.modeConfirmed = true;
      set("mode", as.mode, (s.mode || "").toLowerCase()); set("deviceId", as.deviceId, s.deviceId); set("deviceName", as.name, s.deviceName);
      if (!secEnabled(s)) { ed.enabled = true; if (sectionById(tab) === s) $("#secenabled").checked = true; }
      ed.exclusive = true;
      ed.padKey = p.key;   // which pad the unsaved choice is; sent as padKey so the server can add or clear Path (the page never sees a path)
      ed.padPath = !!as.usePath;
      const card = $(`[data-sec="${s.id}"]`);
      if (card) { $("[data-f=mode]", card).value = as.mode; $("[data-f=dev]", card).value = as.deviceId; $("[data-f=name]", card).value = as.name; }
      banner(`${s.label} will use ${(p.label || p.name)} (${isXi(as.mode) ? "XInput slot " + as.deviceId : "DirectInput #" + as.deviceId}). Press its buttons to test it next to the picker. Not saved yet: Preview Changes and Save, then confirm.`);
    }
    drawPadPicker();
    refreshConflicts();
  }
  function showPadTaken(p) {
    const others = usedElsewhere(p), usedBy = [...new Set(others.map(x => x.folder))].join(", ");
    drawPadPicker();
    const why = $("#padwhy") || (() => { const n = el("p", { id: "padwhy", class: "hint warn", role: "status" }); $("#padchoices")?.after(n); return n; })();
    why.hidden = false;
    why.replaceChildren(
      el("span", { text: `${(p.label || p.name)} is used by ${usedBy}. ` }),
      el("button", { type: "button", class: "linkish", text: "Use it here instead", onclick: ev => { ev.preventDefault(); takePadHere(p.key, usedBy); } }),
    );
  }
  function takePadHere(key, usedBy) {
    const p = padOf(key); if (!p) return;
    const others = usedElsewhere(p);
    const names = usedBy || [...new Set(others.map(x => x.folder))].join(", ");
    const here = folder?.name || "this cab";
    for (const x of others) padMoves.push({ fromFolder: x.folder, fromSection: x.id, toFolder: here, padKey: p.key });
    const sel = $("#padpick"); if (sel) sel.value = p.key;
    pickPad(p.key, { take: true });
    drawPadLive();
    banner(`${(p.label || p.name)} will be used here instead of on ${names}. That other cab will be keyboard only. Not saved yet: Preview Changes and Save, then confirm.`);
  }
  function drawPadLive() {
    const out = $("#padlive"); if (!out) return;
    const v = $("#padpick")?.value;
    if (!v || v === "kb") { out.textContent = v === "kb" ? "Keyboard only" : ""; return; }
    const p = padOf(v); if (!p) { out.textContent = ""; return; }
    const st = padKeys(p).map(k => srvStates.find(x => x.key === k)).find(Boolean);
    out.textContent = st ? `Live: ${st.pressed.length ? st.pressed.map(n => "#" + n).join(" ") : "no button"} · D-pad ${st.dpad || "—"}` : "Live: waiting for the pad…";
  }
  function usePad(s, key, api) {
    const p = padOf(key); if (!p) return;
    const as = (p.modes || []).find(m => m.api === api) || p.assign;
    const ed = edits[s.id] ??= {};
    if (!okToLeaveXInput(s, as.mode, `${(p.label || p.name)} as DirectInput`)) return;
    const set = (k, v, orig) => { if ((v ?? "") === (orig ?? "")) delete ed[k]; else ed[k] = v; };
    set("mode", as.mode, (s.mode || "").toLowerCase()); set("deviceId", as.deviceId, s.deviceId); set("deviceName", as.name, s.deviceName);
    ed.padKey = p.key; ed.padPath = !!as.usePath;
    const card = $(`[data-sec="${s.id}"]`);
    if (card) { $("[data-f=mode]", card).value = as.mode; $("[data-f=dev]", card).value = as.deviceId; $("[data-f=name]", card).value = as.name; }
    drawPadPicker();
    banner(`${s.label} will use ${(p.label || p.name)} as ${as.mode === "xinput-native" ? "XInput slot " + as.deviceId : "DirectInput #" + as.deviceId}: Mode ${as.mode || "blank (DirectInput)"}, device ${as.deviceId}. Not saved yet: Preview Changes and Save, then confirm.`);
  }


  // ---- gamepads (browser) ----
  const padsAllowed = () => !!navigator.getGamepads && data?.thisPc && window.isSecureContext;
  const padWhy = () => !navigator.getGamepads ? "This browser has no Gamepad API, so controller buttons can't be captured here. Type the button numbers instead."
    : !data?.thisPc ? "Controller capture only works when this page is opened on the server PC (where the pads are plugged in). From here, type the button numbers."
    : "The browser only allows controllers on a secure page; open the web UI as http://127.0.0.1 on the server PC.";
  const pads = () => (navigator.getGamepads ? [...navigator.getGamepads()] : []).filter(Boolean);
  const snapshotPads = () => Object.fromEntries(pads().map(p => [p.index, p.buttons.map(b => b.pressed)]));

  function pollPads() {
    if (padsAllowed()) {
      const list = pads();
      if (capture && capture.s.kind === "controller") {
        for (const p of list) {
          const before = capture.base[p.index] || [];
          // Buttons newly down since Bind started (or since the last refused press). One that has no game number never
          // blocks another pressed with it, and one already held when Bind started is not new at all.
          const fresh = p.buttons.map((b, k) => b.pressed && !before[k] ? k : -1).filter(k => k >= 0);
          if (fresh.length) {
            const sch = schemeFor(p, scheme[capture.s.id]);
            const tries = fresh.map(i => gameButton(p, i, sch));
            const ok = tries.find(g => g.n);
            if (ok) { finishCapture(String(ok.n)); break; }
            banner(tries[0].why, "warn"); capture.base[p.index] = p.buttons.map(b => b.pressed); break;
          }
          if (p.axes.some(x => Math.abs(x) > 0.7)) banner("Sticks can't be bound: the game reads directions itself and the file only takes button numbers. Press a button.", "warn");
        }
      }
      if (!(srv?.available && srv.pads.length)) drawPads(list);   // fallback only: this program's reader comes first
    }
    if (pageOn()) requestAnimationFrame(pollPads);
  }

  // [2026-11-19] item 14: browsers put VID/PID in the id ("1532-0401-Razer Panthera PS4", "Xbox 360 Controller (… Vendor: 045e Product: 028e)").
  const vidPidOf = id => { const s = (id || "").toLowerCase(); const m = s.match(/^([0-9a-f]{4})-([0-9a-f]{4})-/) || s.match(/vendor:\s*([0-9a-f]{4})\s*product:\s*([0-9a-f]{4})/); return m ? m[1] + "-" + m[2] : null; };
  const friendly = p => { const vp = vidPidOf(p.id); const sp = vp && srv?.pads?.find(x => x.vidPid === vp); return sp ? sp.name : (p.id || "Controller").replace(/^[0-9a-f]{4}-[0-9a-f]{4}-/i, ""); };
  const axesBox = inner => { const d = el("details", { class: "axesfold", open: axesOpen }, el("summary", { text: "Show axes" }), inner); d.addEventListener("toggle", () => { axesOpen = d.open; }); return d; };
  let lastPadsHtml = "";
  function drawPads(list) {
    const box = $("#tpads");
    // Browsers hide a pad until a button is pressed on it while the page is open (Gamepad API gesture rule).
    const known = srv?.pads?.length || 0;
    $("#padhint").hidden = list.length > 0 && list.length >= known;
    const exposed = new Set(list.map(p => vidPidOf(p.id)).filter(Boolean));
    const waiting = (srv?.pads || []).filter(x => !x.vidPid || !exposed.has(x.vidPid));
    const waitRows = list.length < known ? waiting.map(x => el("div", { class: "pad waiting" }, el("b", { text: (x.label || x.name) }), el("span", { class: "muted", text: "Press a button to test" }))) : [];
    if (!list.length) { const k = "none" + waitRows.length; if (lastPadsHtml !== k) { box.replaceChildren(el("p", { class: "muted", text: "No controller seen yet. Press a button on it." }), ...waitRows); lastPadsHtml = k; } return; }
    const cur = sectionById(tab);
    const ctlSections = folder ? folder.sections.filter(s => s.kind === "controller" && (cur?.kind !== "controller" || s.id === cur.id)) : [];
    const key = JSON.stringify([list.map(p => [p.id, p.buttons.map(b => b.pressed ? 1 : 0), p.axes.map(x => Math.round(x * 10))]), tab, axesOpen, waitRows.length]);
    if (key === lastPadsHtml) return;
    lastPadsHtml = key;
    const hits = new Set();
    box.replaceChildren(...waitRows, ...list.map(p => {
      const pressed = p.buttons.map((b, i) => b.pressed ? i : -1).filter(i => i >= 0);
      const lines = ctlSections.map(s => {
        const sch = schemeFor(p, scheme[s.id]);
        const parts = pressed.map(i => { const g = gameButton(p, i, sch); if (!g.n) return `browser ${i}: not bindable`; const acts = actionsFor(s, String(g.n)); acts.forEach(a => hits.add(s.id + "|" + a)); return `#${g.n}${acts.length ? " → " + acts.map(lab).join(", ") : ""}`; });
        return el("div", { class: "mono", text: `${s.label} (${SCHEME[sch] || "numbering unknown"}): ${parts.join(" · ") || "—"}` });
      });
      const axes = el("div", { class: "axes" }, ...p.axes.map((x, i) => { const bar = el("s"); bar.style.left = (x < 0 ? 50 + x * 50 : 50) + "%"; bar.style.width = Math.abs(x) * 50 + "%"; return el("span", { class: "axis", text: `Axis ${i} ${x.toFixed(2)}` }, el("i", {}, bar)); }));
      return el("div", { class: "pad", "data-src": "browser" }, el("b", { text: friendly(p), title: p.id || "" }), el("span", { class: "muted", text: `Read by the browser · Mapping: ${p.mapping || "none (raw order)"} · ${p.buttons.length} buttons · ${p.axes.length} axes` }), ...lines,
        axesBox(el("div", {}, axes, el("p", { class: "hint", text: "Axes and the D-pad are for the stick test only: the game reads directions itself." }))));
    }));
    $$("tr[data-s]").forEach(tr => { if (tr.dataset.kind === "controller") tr.classList.toggle("hit", hits.has(tr.dataset.s + "|" + tr.dataset.a)); });
    vizPads(hits, list.map(p => {
      const b = i => p.mapping === "standard" && p.buttons[i]?.pressed;
      const dpad = [b(12) ? "Up" : b(13) ? "Down" : "", b(14) ? "Left" : b(15) ? "Right" : ""].filter(Boolean).join("-");
      return { dpad, axes: p.axes.slice(0, 2), pressed: p.buttons.filter(x => x.pressed).length, gamepad: schemeFor(p, "auto") === "xbox" };
    }));
  }
  // Picture labels follow the chosen controller section's binds as edited (1-based hook button numbers).
  // Keyboard tabs use the cab controller (or the first controller section); no button numbers → the picture's fallback.
  function vizBinds() {
    const V = window.exvs2CtlViz; if (!V) return;
    const s = pickSection();
    if (!s || s.kind !== "controller" || !data) { V.setBinds(null); return; }
    const binds = {};
    for (const a of data.controllerActions) binds[a] = current(s, a);
    // XInput sections (Mode xinput-native) number the pad the XInput way; the picture follows the mode as edited.
    V.setBinds(binds, { xinput: isXi(edits[s.id]?.mode ?? s.mode) });
  }
  // [2026-11-23] Test input's live controller picture (ctlviz.js): the game actions the pads press (same hits as the
  // bind rows above) and the stick / D-pad of the pad being used.
  function vizPads(hits, pads) {
    const V = window.exvs2CtlViz; if (!V) return;
    const moving = x => { const s = V.stickFrom({ dpad: x.dpad, axes: x.axes }); return s.x || s.y; };
    const act = pads.find(x => x.pressed || moving(x)) || pads[0] || {};
    V.update("pad", { actions: [...new Set([...hits].map(h => h.split("|")[1]))], dpad: act.dpad || "", axes: act.axes || null, gamepad: !!act.gamepad });
  }
  // Keys held down right now (code → the hook's key name), for the picture: the bind rows only show the last press.
  const kbHeld = new Map();
  function vizKeys(e) {
    if (e && (e.type === "keydown" || e.type === "keyup")) {
      if (!pageOn() || !folder || capture) return;
      if (e.target.matches?.("input,select,textarea")) return;
      const name = keyName(e), code = e.code || e.key;
      if (e.type === "keydown" && name) kbHeld.set(code, name); else kbHeld.delete(code);
    } else kbHeld.clear();
    const V = window.exvs2CtlViz; if (!V || !folder) return;
    const cur = sectionById(tab);
    const kbs = folder.sections.filter(s => s.kind === "keyboard" && (cur?.kind !== "keyboard" || s.id === cur.id));
    const acts = new Set();
    for (const n of kbHeld.values()) for (const s of kbs) actionsFor(s, n).forEach(a => acts.add(a));
    const DIRS = ["Up", "Down", "Left", "Right"];
    V.update("keyboard", { actions: [...acts].filter(a => !DIRS.includes(a)), dirs: [...acts].filter(a => DIRS.includes(a)) });
  }

  // Which actions a key / button number triggers in a section, with the binds as edited.
  const actionsFor = (s, token) => {
    const kb = s.kind === "keyboard", t = kb ? token.toLowerCase() : token;
    return (kb ? data.keyboardActions : data.controllerActions).filter(a => split(current(s, a)).some(x => (kb ? x.toLowerCase() : x) === t));
  };

  function onKey(e) {
    if (!pageOn() || !folder) return;
    if (e.target.matches?.("input,select,textarea") && !capture) return;
    const name = keyName(e);
    if (capture && capture.s.kind === "keyboard") {
      e.preventDefault(); e.stopPropagation();
      if (!name) { banner(`That key (${e.key}) isn't one the game knows. Shift, Ctrl, Alt, Windows and punctuation keys can't be used; pick another.`, "warn"); return; }
      return finishCapture(name);
    }
    if (e.type !== "keydown") return;
    const kbs = folder.sections.filter(s => s.kind === "keyboard");
    const hits = [];
    $$("tr[data-kind=keyboard]").forEach(tr => tr.classList.remove("hit"));
    if (name) for (const s of kbs) for (const a of actionsFor(s, name)) { hits.push(`${s.label}: ${lab(a)}`); $(`tr[data-s="${s.id}"][data-a="${a}"]`)?.classList.add("hit"); }
    $("#tkey").textContent = name ? `${name} → ${hits.join(" · ") || "not bound"}` : `${e.key || e.code}: not a key the game knows`;
  }

  // ---- drawing ----
  // [2026-11-19] item 35: one row per action with its binds as chips and compact icon buttons (Bind ⦿, Add +, Edit ✎,
  // Clear ×). The text box (type a key name or button number) is still there, behind ✎. Combos and "other keys" fold.
  function drawChips(box, v) {
    if (!box) return;
    const l = split(v);
    box.replaceChildren(...(l.length ? l.map(t => el("span", { class: "chip", text: t })) : [el("span", { class: "chip empty", text: "not bound" })]));
  }
  function updateComboCount(s) {
    const sum = $(`[data-sec="${s.id}"] .combosum`); if (!sum) return;
    const n = COMBOS.filter(a => split(current(s, a)).length).length;
    sum.textContent = `Combo buttons (one key presses several) · ${n ? n + " bound" : "none bound"}`;
  }
  function bindRow(s, a, kb, ed) {
    const inp = el("input", { value: current(s, a), placeholder: kb ? "key name, e.g. J" : "button number, e.g. 1", "aria-label": `${s.label} ${lab(a)}`, list: kb ? "keynames" : null, hidden: true });
    inp.addEventListener("change", () => setBind(s, a, join(split(inp.value))));
    const chips = el("span", { class: "chips" });
    drawChips(chips, current(s, a));
    const icon = (glyph, title, onclick) => { const b = el("button", { type: "button", class: "ghost icon", text: glyph, title, "aria-label": `${title}: ${lab(a)}`, onclick }); b.dataset.icon = glyph; return b; };
    const bind = icon("⦿", kb ? "Bind (press a key)" : "Bind (press a pad button)", e => startCapture(s, a, false, e.currentTarget));
    const add = icon("+", "Add another key for this action", e => startCapture(s, a, true, e.currentTarget));
    const edit = icon("✎", "Type it instead", () => { inp.hidden = !inp.hidden; chips.hidden = !inp.hidden; if (!inp.hidden) inp.focus(); });
    const clr = icon("×", "Clear", () => setBind(s, a, ""));
    return el("tr", { "data-s": s.id, "data-a": a, "data-kind": s.kind, class: ed.binds?.[a] !== undefined ? "dirty" : null },
      el("td", { class: "act", text: lab(a), title: SYS[a] || "" }), el("td", {}, chips, inp), el("td", {}, el("div", { class: "btns" }, bind, add, edit, clr)));
  }
  function sectionCard(s) {
    const kb = s.kind === "keyboard";
    const ed = edits[s.id] ??= {};
    const acts = kb ? data.keyboardActions : data.controllerActions;
    const rows = [];
    for (const [title, group] of GROUPS) {
      const list = group.filter(a => acts.includes(a));
      if (!list.length) continue;
      rows.push(el("tr", { class: "sub" }, el("td", { colspan: 3, text: title })));
      for (const a of list) rows.push(bindRow(s, a, kb, ed));
    }
    const comboActs = COMBOS.filter(a => acts.includes(a));
    const combos = comboActs.length ? el("details", { class: "fold combos" }, el("summary", { class: "combosum" }),
      el("table", { class: "tbl bindtbl" }, el("tbody", {}, ...comboActs.map(a => bindRow(s, a, kb, ed)))),
      el("p", { class: "hint", text: "Stored the way the game reads them: a combo key is listed under each of its buttons (A+B puts the key under A and B)." })) : null;
    let device = null;
    if (!kb) {
      const pick = el("select", {}, ...Object.entries(SCHEME).map(([k, v]) => el("option", { value: k, text: v, selected: (scheme[s.id] || "auto") === k })));
      const dev = el("input", { type: "number", min: 0, max: 16, value: ed.deviceId ?? s.deviceId ?? "", placeholder: "default", "data-f": "dev" });
      const mode = el("select", {}, ...data.modes.map(m => el("option", { value: m, text: m || "default (DirectInput)", selected: (ed.mode ?? s.mode ?? "").toLowerCase() === m })));
      mode.dataset.f = "mode";
      const name = el("input", { value: ed.deviceName ?? s.deviceName ?? "", maxlength: 80, placeholder: "e.g. Razer Panthera PS4", "data-f": "name" });
      const summary = el("span", { class: "devsum" });
      const sum = () => {
        const m = (ed.mode ?? s.mode ?? "") || "DirectInput";
        const d = ed.deviceId ?? s.deviceId ?? "";
        const matched = srvSection(s.id)?.matched;
        const exact = ed.padPath ?? srvSection(s.id)?.hasPath;   // identical pads: the game follows this one pad by its device path
        summary.textContent = `${(ed.deviceName ?? s.deviceName) || (matched ? padName(matched) : "no device name")} · ${exact ? "this exact pad" : d === "" ? "default device" : d === "16" ? "no pad by number" : "#" + d} · ${m} · numbering: ${SCHEME[scheme[s.id] || "auto"]}`;
      };
      pick.addEventListener("change", () => { scheme[s.id] = pick.value; lastPadsHtml = ""; sum(); });
      dev.addEventListener("change", () => { if (dev.value === (s.deviceId ?? "")) delete ed.deviceId; else ed.deviceId = dev.value; sum(); });
      mode.addEventListener("change", () => {
        if (!okToLeaveXInput(s, mode.value, mode.value || "DirectInput")) { mode.value = (ed.mode ?? s.mode ?? "").toLowerCase(); return; }
        if (mode.value === (s.mode ?? "").toLowerCase()) delete ed.mode; else ed.mode = mode.value; sum(); vizBinds();
      });
      name.addEventListener("change", () => { if (name.value.trim() === (s.deviceName ?? "")) delete ed.deviceName; else ed.deviceName = name.value.trim(); sum(); });
      const use = el("select", { "aria-label": "Use this pad" }, el("option", { value: "", text: srv?.pads?.length ? "Pick a pad on the server PC…" : "No pads listed (see Pads on the server PC)" }),
        ...(srv?.pads || []).flatMap(p => (p.modes?.length ? p.modes : [{ api: p.api }]).map(m => el("option", { value: p.key + "|" + m.api,
          text: `${(p.label || p.name)} · ${m.api === "xinput" ? "XInput slot " + (p.xinputSlot ?? p.index) : "DirectInput #" + (p.directInputId ?? p.index)}${p.modes?.length > 1 ? (m.api === "xinput" ? " (XInput mode)" : " (DirectInput mode)") : ""}` }))));
      use.disabled = !srv?.pads?.length;
      use.addEventListener("change", () => { if (use.value) { const [k, api] = use.value.split("|"); usePad(s, k, api); sum(); } use.value = ""; });
      sum();
      device = el("details", { class: "fold device" }, el("summary", {}, el("b", { text: "Advanced: device " }), summary, el("span", { class: "muted showlabel", text: " Edit" })),
        el("div", { class: "row" }, el("label", { class: "grow" }, "Use this pad (sets device name, number and mode)", use)),
        el("ul", { class: "plain hint", "data-padadvice": s.id }, ...(srvSection(s.id)?.advice || []).map(t => el("li", { text: t }))),
        el("div", { class: "grid2" },
          el("label", {}, "Device name (as Windows names it)", name),
          el("label", {}, "Device number (0-15, 16 = no pad by number)", dev),
          el("label", {}, "Mode", mode),
          el("label", {}, "Button numbering for Bind", pick)),
        el("p", { class: "hint", text: "Values are the game's 1-based button numbers (the numbers in Windows' \"Set up USB game controllers\"). Directions come from the stick and D-pad; the game reads them itself, so they aren't in the file." }));
    }
    const notes = [];
    if (!s.filePresent) notes.push(`${s.file} isn't in this folder.`);
    else if (!s.present) notes.push(`${s.file} has no [${s.section}] section yet; saving a bind adds it.`);
    if (s.notUnderstood.length) notes.push(`Values the game may not understand: ${s.notUnderstood.join(", ")}. They are kept unless you change that action.`);
    if (folder.hasSnowLauncher && !s.snowPresent) notes.push("SnowLauncher.ini has no matching section for this one.");
    const other = s.otherKeys.length ? el("details", { class: "fold" }, el("summary", { text: `Other keys in [${s.section}] (${s.otherKeys.length}, left as they are)` }), el("p", { class: "hint", text: s.otherKeys.join(", ") })) : null;
    const card = el("section", { class: "card", "data-sec": s.id, hidden: s.id !== tab },
      el("div", { class: "sechead" }, el("h2", { text: s.label }), el("span", { class: "muted", text: `${s.file} [${s.section}]` })),
      device,
      el("table", { class: "tbl bindtbl" }, el("tbody", {}, ...rows)),
      combos, other,
      notes.length ? el("ul", { class: "plain hint" }, ...notes.map(n => el("li", { text: n }))) : null);
    return card;
  }

  // Enabled sits in the top bar for the selected tab's section.
  const secEnabled = s => edits[s.id]?.enabled ?? (s.enabled || "").toLowerCase() === "true";
  function syncTopBar() {
    const s = sectionById(tab), box = $("#secenabled");
    if (!box) return;
    box.disabled = !s; box.checked = !!s && secEnabled(s);
    $("#secenabledlabel").textContent = s ? `${s.label} enabled` : "Enabled";
    const kb = s?.kind === "keyboard";
    // Test input always shows both live views: a pad press must appear even on a keyboard tab, and a key press even on a controller tab.
    $("#tkeywrap").hidden = false; $("#tpadswrap").hidden = false;
    $("#tkeywrap").classList.toggle("on", !!kb);
    $("#tpadswrap").classList.toggle("on", !!s && !kb);
    lastPadsHtml = ""; lastSrvTest = "";
  }

  function drawFolder() {
    stopCapture();
    folder = data.folders.find(f => (f.id || f.name) === $("#cab").value) || null;
    // Keep unsaved pad/keyboard picks per cab so switching the dropdown never applies a pick to the wrong cab or loses the highlight.
    edits = folder ? (editsByCab[folder.id || folder.name] ??= {}) : {};
    $("#sections").replaceChildren();
    if (!folder) { $("#cabpath").textContent = ""; $("#cabstate").textContent = ""; return; }
    if (folder.error) { $("#sections").append(el("section", { class: "card", text: folder.error })); return; }
    $("#cabpath").textContent = folder.path;
    $("#cabstate").textContent = folder.running ? "Cab is running: changes apply after the cab restarts" : "Closed";
    $("#cabstate").className = "pill " + (folder.running ? "warn" : "ok");
    if ($("#padchoices")) $("#cabstate").hidden = !folder.running;   // Controls: only say something when the cab is running
    const kind = $("#cabkind");
    if (kind) {
      kind.hidden = !folder.keyboardOnly;
      kind.textContent = folder.keyboardOnly ? "Keyboard only" : "";
      kind.className = "pill";
      kind.title = folder.keyboardOnly ? "Every cab controller section is off, so this cab uses the keyboard." : "";
    }
    const gp = $("#gamepadplay");
    if (gp) {
      const known = folder.useGamePad === 0 || folder.useGamePad === 1;
      if ($("#gamepadplaywrap")) $("#gamepadplaywrap").hidden = !known;
      gp.disabled = !known;
      gp.checked = folder.useGamePad === 1;
    }
    $("#snowwrap").hidden = !folder.hasSnowLauncher;
    $("#xinput").checked = (folder.xInputEmulated || "").toLowerCase() === "true";
    if ($("#sharekeys")) $("#sharekeys").checked = !!folder.allowSharedKeyboardKeys;
    $("#undo").disabled = !folder.canUndo || !!folder.running;
    $("#undo").title = folder.running ? "Undo is blocked while the cab is running: it moves files the game may have open." : "";
    if (!folder.sections.some(s => s.id === tab)) tab = folder.sections.find(s => s.kind === "controller")?.id || folder.sections[0]?.id || tab;
    const tabs = el("div", { class: "tabs", role: "tablist" }, ...folder.sections.map(s => el("button", { class: "tab" + (s.id === tab ? " on" : ""), role: "tab", "aria-selected": String(s.id === tab), "data-tab": s.id, text: s.label + (s.present ? "" : " (not set up)"),
      onclick: () => { tab = s.id; $$(".tab").forEach(b => { b.classList.toggle("on", b.dataset.tab === tab); b.setAttribute("aria-selected", String(b.dataset.tab === tab)); }); $$("[data-sec]").forEach(c => c.hidden = c.dataset.sec !== tab); syncTopBar(); drawPadPicker(); vizBinds(); } })));
    $("#sections").append(tabs, ...folder.sections.map(sectionCard));
    folder.sections.forEach(updateComboCount);
    syncTopBar();
    drawPadPicker();
    vizBinds();
    // [2026-11-20 item 10] the game ignores every pad while the test menu's Gamepad (useGamePad) is off
    const off = $("#padoff");
    if (off) {
      off.hidden = folder.useGamePad !== 0;
      off.replaceChildren(...(folder.useGamePad === 0 ? [el("span", { text: `⚠ ${folder.name}: Gamepad play is off in its test menu (useGamePad = 0), so pads do nothing in game, whatever the binds say. ` }),
        el("button", { type: "button", class: "ghost", text: "Turn Gamepad on", onclick: e => busy(e.target, () => previewGamepad(true)) })] : []));
    }
    const kbmode = $("#kbmode");
    if (kbmode) {
      const blocked = (folder.sections || []).filter(s => s.kind === "controller" && s.disabledModePresent);
      kbmode.hidden = !blocked.length;
      kbmode.replaceChildren(...(blocked.length ? [el("span", { text: `⚠ ${folder.name}: ${blocked.map(s => s.label).join(", ")} is off but still has a Mode line. This can stop the keyboard working. ` }),
        el("button", { type: "button", class: "ghost", text: "Fix this", onclick: e => busy(e.target, async () => {
          lastEdit = { sections: {}, alsoSnowLauncher: !folder.hasSnowLauncher || $("#alsosnow")?.checked, exclusivePad: false, fixDisabledControllers: true };
          const p = await api("/api/op/binds/preview", { name: folder.id || folder.name, edit: lastEdit });
          showPreview(p, "binds");
        }) })] : []));
    }
    const sup = [
      "Keyboard: any letter, digit, arrow, F1-F24, Enter, Esc, Space, Tab, Backspace, Insert/Delete, Home/End, PgUp/PgDown, Pause and NumPad keys. Shift, Ctrl, Alt, Windows and punctuation keys aren't in the game's key table, so they can't be bound.",
      srv?.available && srv.pads.length ? "Controllers: Bind listens to the pads on the server PC (read by this program, so it works from any browser) and writes the number the game uses for that pad type. Buttons only; the game takes no stick, D-pad or analog-trigger binds."
        : padsAllowed() ? "Controllers: press a pad button to bind it. Buttons only; the game takes no stick, D-pad or analog-trigger binds." : "Controllers: " + padWhy(),
      "XInput vs DirectInput: Xbox-style pads are XInput (Mode xinput-native, device = slot 0-3, buttons 1 A … 10 RS). Fight sticks and PS4-mode pads are DirectInput (Mode blank, device = joystick number, buttons as Windows numbers them).",
      "Combo buttons are stored the way the game reads them: a combo key is listed under each of its buttons (A+B puts the key under A and B).",
      "Allow one key for several buttons (per cab): one keyboard key can be listed under several actions, for example Start, Coin and Card. A key listed under both A and A+B is stored as A+B.",
      "Lite Type: a card whose Operation Mode is Lite Type uses the game's fixed Lite layout, so the binds here don't change it in game. Use Normal Type (Custom) on My card → Card settings to use your own layout.",
      "Gamepad play must be on in each cab's test menu (Game settings → Gamepad, useGamePad = 1), or the game ignores every pad.",
    ];
    if (/linux/i.test(navigator.userAgent)) sup.push("On Linux the button numbers Wine gives the game can differ from what the browser sees. Check them in the game's test menu.");
    $("#support").replaceChildren(...sup.map(t => el("li", { text: t })));
  }

  function drawCabList() {
    const box = $("#cablist"); if (!box || !data) return;
    const cur = $("#cab") && $("#cab").value;
    box.replaceChildren(...(data.folders || []).map(f => {
      const id = f.id || f.name;
      return el("li", {}, el("button", { type: "button", class: "cabitem" + (id === cur || f.name === cur ? " on" : "") + (f.running ? " run" : ""),
        "aria-current": (id === cur || f.name === cur) ? "true" : "false",
        onclick: () => { const sel = $("#cab"); if (!sel) return; sel.value = id; sel.dispatchEvent(new Event("change")); },   // change redraws this list at once
        text: cabOptionText(f) + (f.running ? " (running)" : "") }));
    }));
  }

  // [2026-12-03] Each load gets a number; an older answer that arrives after a newer one is dropped, so the cab list
  // highlight and the panel below never show two different cabs.
  let loadSeq = 0, cabPicks = 0;
  function forgetPending(cab) {
    const id = cab || (folder && (folder.id || folder.name));
    if (id) delete editsByCab[id];
    const name = folder?.name;
    if (name) padMoves = padMoves.filter(m => m.toFolder !== name && m.fromFolder !== name);
    edits = folder && editsByCab[folder.id || folder.name] || {};
  }
  async function load(keep) {
    const seq = ++loadSeq, picks = cabPicks;
    const d = await api("/api/op/binds");
    if (seq !== loadSeq) return;   // a newer load is on its way
    data = d;
    if (picks !== cabPicks) keep = null;   // a cab was clicked while this loaded: keep that one, not the older choice
    const sel = $("#cab"), want = keep || sel.value || new URLSearchParams(location.search).get("cab");
    // value = the folder's stable id (a rename keeps ?cab= links working); an old ?cab=<name> link still selects it
    sel.replaceChildren(...data.folders.map(f => el("option", { value: f.id || f.name, text: f.name + (f.running ? " (running)" : ""), selected: (f.id || f.name) === want || f.name === want })));
    drawCabList();
    if (!$("#keynames")) document.body.append(el("datalist", { id: "keynames" }, ...data.keyNames.map(k => el("option", { value: k }))));
    if (!data.folders.length) $("#sections").replaceChildren(el("p", { class: "muted" }, "No game folders yet. Add them on ", el("a", { href: "/cabs", text: "Game folders" }), "."));
    else drawFolder();
  }

  function buildEdit() {
    const sections = {};
    for (const [id, e] of Object.entries(edits)) {
      const o = {};
      if (e.enabled !== undefined) o.enabled = e.enabled;
      if (e.binds && Object.keys(e.binds).length) o.binds = e.binds;
      if (e.padKey) o.padKey = e.padKey;
      for (const k of ["deviceId", "mode", "deviceName"]) if (e[k] !== undefined) o[k] = e[k];
      if (Object.keys(o).length) { if (e.modeConfirmed) o.modeChangeConfirmed = true; sections[id] = o; }
    }
    const xi = (folder.xInputEmulated || "").toLowerCase() === "true";
    const exclusivePad = Object.values(edits).some(e => e.exclusive);
    const here = folder?.name;
    const takePadFrom = [...new Set(padMoves.filter(m => m.toFolder === here).map(m => m.fromFolder))];
    return { sections, xInputEmulated: $("#xinput").checked !== xi ? $("#xinput").checked : null, alsoSnowLauncher: !folder.hasSnowLauncher || $("#alsosnow").checked, exclusivePad: exclusivePad && !takePadFrom.length, takePadFrom };
  }

  let previewKind = "binds";
  let previewCancel = null;
  function showPreview(p, kind) {
    preview = p;
    previewKind = kind || "binds";
    $("#pvrows").replaceChildren(...p.rows.map(r => el("tr", {}, el("td", { text: r.file }), el("td", { text: r.setting }), el("td", { text: r.before }), el("td", { text: r.after }))));
    $("#pvnotes").replaceChildren(...(p.notes || []).map((n, i) => el("li", { class: (p.noteKinds && p.noteKinds[i]) || noteKind(n), text: n })));
    $("#pvwarn").hidden = !p.running; $("#pvwarn").textContent = p.running ? "This cab is running: changes apply after the cab restarts." : "";
    if ($("#pvwarn")) $("#pvwarn").className = p.running ? "banner warn" : "banner";
    $("#pvok").disabled = !p.rows.length;
    // [2026-11-24] Plain Save is allowed while the cab is running (changes apply after a restart). Save and restart still closes, saves, and starts it again.
    // Setup's Controller step never restarts a cab.
    // Gamepad play uses the folder preview, so it has no Save and restart.
    const setup = document.body.dataset.page === "setup";
    const binds = previewKind === "binds";
    $("#pvrestart").disabled = setup || !binds || !p.rows.length;
    $("#pvrestart").textContent = p.running ? "Save and restart this cab" : "Save (cab is closed)";
    $("#pvrestart").hidden = setup || !binds || !p.running;
    $("#pvrestarthint").hidden = setup || !binds || !p.running;
    $("#pvrestarthint").textContent = (!setup && binds && p.running) ? "Save and restart closes this cab only if no card is in a match, saves these changes (backed up first) and starts it again. The other cabs keep running." : "";
    $("#preview").showModal();
  }
  async function previewGamepad(on) {
    if (!folder) return;
    const p = await api("/api/op/games/preview", { name: folder.id || folder.name, edit: { useGamePad: on, battleModeOnline: false } });
        if (!p.id) { banner(p.notes.join(" ") || "Nothing to change.", "warn"); return; }
    previewCancel = () => { const gp = $("#gamepadplay"); if (gp) gp.checked = folder.useGamePad === 1; };
    showPreview(p, "games");
  }

  pages.binds = async () => {
    if (!status.operatorAccess) return banner("Operator only: open this on the server PC, or sign in as the operator in Settings.", "warn");
    $("#secenabled").addEventListener("change", () => {
      const s = sectionById(tab); if (!s) return;
      const ed = edits[s.id] ??= {}, o = (s.enabled || "").toLowerCase() === "true";
      if ($("#secenabled").checked === o) delete ed.enabled; else ed.enabled = $("#secenabled").checked;
    });
    // Test input drawer (side panel on wide screens); remembered in this browser.
    const drawer = open => {
      $("#testcard").hidden = !open; $("#bindlayout").classList.toggle("withtest", open);
      $("#testtoggle").setAttribute("aria-expanded", String(open)); $("#testtoggle").classList.toggle("on", open);
      try { localStorage.setItem("exvs2.bindsTest", open ? "1" : "0"); } catch { }
      lastPadsHtml = ""; lastSrvTest = "";
    };
    $("#testtoggle").addEventListener("click", () => drawer($("#testcard").hidden));
    $("#testclose").addEventListener("click", () => drawer(false));
    let wantTest = null; try { const v = localStorage.getItem("exvs2.bindsTest"); if (v === "1") wantTest = true; else if (v === "0") wantTest = false; } catch { }
    if (document.body.dataset.page === "setup" || $("#padchoices")) wantTest = true;   // Setup's Controller step and Controls always show Test input
    if (wantTest == null) wantTest = document.body.dataset.page === "binds" && !!(window.matchMedia && window.matchMedia("(min-width: 1280px)").matches);
    drawer(!!wantTest);
    // [2026-12-03] The cab list highlight follows the click at once (it used to wait for the 5-second status refresh,
    // so Cab 3 could stay highlighted while the panel already showed Cab 4).
    $("#cab").addEventListener("change", () => { cabPicks++; if (document.body.dataset.page === "binds") history.replaceState(null, "", "?cab=" + encodeURIComponent($("#cab").value)); drawCabList(); drawFolder(); });
    $("#reset").addEventListener("click", () => { drawFolder(); banner("Changes reset to what the files have."); });
    $("#sharekeys")?.addEventListener("change", e => busy(e.target, async () => {
      if (!folder) return;
      const on = $("#sharekeys").checked;
      const r = await api("/api/op/binds/shared-keys", { name: folder.id || folder.name, allow: on });
      folder.allowSharedKeyboardKeys = !!r.allow;
      banner(on
        ? "This cab will allow one key for several keyboard buttons. Shared keys are shown as info in Preview Changes and Save, and are saved as the same key on each action's line."
        : "This cab will warn when one keyboard key is listed under several buttons. Shared keys can still be saved.");
    }));
    $("#previewbtn").addEventListener("click", e => busy(e.target, async () => { if (!folder) return; lastEdit = buildEdit(); showPreview(await api("/api/op/binds/preview", { name: folder.id || folder.name, edit: lastEdit }), "binds"); }));
    $("#pvcancel").addEventListener("click", () => $("#preview").close());
    $("#preview").addEventListener("close", () => { if (previewCancel) { const fn = previewCancel; previewCancel = null; fn(); } previewKind = "binds"; });
    $("#gamepadplay")?.addEventListener("change", e => busy(e.target, async () => {
      if (!folder) return;
      const on = $("#gamepadplay").checked;
      await previewGamepad(on);
      if (previewKind !== "games") $("#gamepadplay").checked = folder.useGamePad === 1;
    }));
    $("#pvrestart").addEventListener("click", e => busy(e.target, async () => {
      if (!folder || !lastEdit) return;
      banner(`${folder.name}: closing (only if idle), saving, starting again…`);
      const r = await api("/api/op/binds/apply-restart", { name: folder.id || folder.name, edit: lastEdit });
      $("#preview").close(); banner(r.message, r.ok ? "" : "bad"); if (r.ok) forgetPending(); await load(folder.id || folder.name);
    }));
    $("#padpick").addEventListener("change", () => { const v = $("#padpick").value; if (v) pickPad(v); });
    $("#pvok").addEventListener("click", e => busy(e.target, async () => {
      const games = previewKind === "games";
      previewCancel = null;
      const r = await api(games ? "/api/op/games/apply" : "/api/op/binds/apply", { id: preview.id });
      $("#preview").close(); banner(r.message, r.ok ? "" : "bad"); if (r.ok) forgetPending(); await load(folder.id || folder.name);
    }));
    $("#undo").addEventListener("click", e => busy(e.target, async () => { if (!folder || !confirm(`Put ${folder.name}'s binds back to how they were before the last binds save?`)) return; const r = await api("/api/op/binds/undo", { name: folder.id || folder.name }); banner(r.message, r.ok ? "" : "bad"); if (r.ok) forgetPending(); await load(folder.id || folder.name); }));
    document.addEventListener("keydown", onKey, true);
    document.addEventListener("keydown", vizKeys, true);
    document.addEventListener("keyup", vizKeys, true);
    window.addEventListener("blur", () => vizKeys(null));
    window.exvs2CtlViz?.mount($("#ctlvizhost"));
    // Browser Gamepad API (Linux, or when this program can't read pads): toast on plug / unplug and redraw the test view.
    window.addEventListener("gamepadconnected", e => { lastPadsHtml = ""; if (!srv?.available) padToast(`Controller connected: ${friendly(e.gamepad)}`); });
    window.addEventListener("gamepaddisconnected", e => { lastPadsHtml = ""; if (!srv?.available) padToast(`Controller disconnected: ${friendly(e.gamepad)}`, "warn"); });
    let statusSeq = 0, binsQuiet = 0, binsTimer = 0, binsBusy = false, binsLast = 0;
    // [2026-12-06 perf] The cab list is redrawn only when a cab's running or undo state really changed, and an idle page asks
    // every 5 s at first, then every 10 s once nothing has changed for a while. Any click, key press, focus, controller change
    // or coming back to the tab asks again at once and goes back to 5 s. A hidden tab doesn't ask.
    const pollBinds = async () => {
      clearTimeout(binsTimer);
      if (!document.hidden && !binsBusy) {
        binsBusy = true; binsLast = Date.now();
        try {
          const seq = ++statusSeq, picks = cabPicks; const d = await api("/api/op/binds"); if (seq !== statusSeq || picks !== cabPicks || !data) return;
          let changed = false;
          for (const f of d.folders) { const o = data.folders.find(x => (x.id || x.name) === (f.id || f.name)); if (o && (o.running !== f.running || o.canUndo !== f.canUndo)) { o.running = f.running; o.canUndo = f.canUndo; changed = true; } }
          if (changed) {
            binsQuiet = 0;
            if (folder) { $("#cabstate").textContent = folder.running ? "Cab is running: changes apply after the cab restarts" : "Closed"; $("#cabstate").className = "pill " + (folder.running ? "warn" : "ok"); $("#undo").disabled = !folder.canUndo || !!folder.running;
              $("#undo").title = folder.running ? "Undo is blocked while the cab is running: it moves files the game may have open." : ""; }
            drawCabList();
          } else binsQuiet++;
        } catch { } finally { binsBusy = false; }
      }
      binsTimer = setTimeout(pollBinds, binsQuiet >= 3 ? 10000 : 5000);
    };
    const kickBinds = () => { binsQuiet = 0; if (Date.now() - binsLast > 1000) pollBinds(); else { clearTimeout(binsTimer); binsTimer = setTimeout(pollBinds, 5000); } };
    ["pointerdown", "keydown"].forEach(ev => document.addEventListener(ev, kickBinds, true));
    document.addEventListener("visibilitychange", () => { if (!document.hidden) kickBinds(); });
    window.addEventListener("focus", kickBinds);
    window.addEventListener("gamepadconnected", kickBinds); window.addEventListener("gamepaddisconnected", kickBinds);
    binsTimer = setTimeout(pollBinds, 5000);
    $("#srvrefresh")?.addEventListener("click", e => busy(e.target, async () => { await loadServerPads(); drawFolder(); }));
    await loadServerPads();
    await load();
    requestAnimationFrame(pollPads);
    pollServerPads();
  };

  // [2026-11-21] Setup reuses this page's UI on the Controller step. startSetupBinds mounts once; later visits
  // only reload folders and restart the pad loops (pageOn is false on other wizard steps, which stops them).
  let setupBound = false;
  window.startSetupBinds = async () => {
    if (!setupBound) { setupBound = true; await pages.binds(); return; }
    await load();
    if (!srvTimer) pollServerPads();
    requestAnimationFrame(pollPads);
  };
  window.exvs2BindsDirty = () => {
    if (!folder) return false;
    const e = buildEdit();
    return e.xInputEmulated != null || Object.keys(e.sections || {}).length > 0;
  };
  window.exvs2BindsSummary = () => {
    const folders = data?.folders || [];
    if (!folders.length) return "No folders yet.";
    return folders.map(f => {
      const ctl = (f.sections || []).find(s => s.id === "cab-controller") || (f.sections || []).find(s => s.kind === "controller");
      if (!ctl) return f.name + ": no controller section";
      const on = (ctl.enabled || "").toLowerCase() === "true";
      const mode = /xinput/i.test(ctl.mode || "") ? "XInput" : "DirectInput";
      const pad = (ctl.deviceName || "").trim();
      return f.name + ": " + (on ? (pad ? pad + " (" + mode + ")" : "Cab controller (" + mode + ")") : "Cab controller off");
    }).join(" · ");
  };
})();
