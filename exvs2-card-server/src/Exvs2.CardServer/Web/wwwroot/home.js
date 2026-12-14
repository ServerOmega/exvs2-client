"use strict";
// [2026-12-04] Home is the start page: the old Client window (lights, Play, cabs, log) plus the retired Status cards
// (Versions, Stand-in LM seats and health, Help, Operator) below the cabs and above the log. The players summary sits
// above the master list. Cab controls and the log are for the operator on this PC; the Status cards stay visible to
// everyone. Uses app.js helpers (api, el, $, banner, busy, setText, playBanner, lmToggleView, lmModeTitle,
// mountPortEditor, bindStatusOperator, drawStatusCards, SHELL). Plain JS, textContent only.
pages.home = async () => {
  const localOp = !!(status?.operatorAccess && status.local);
  if (!localOp) $("#h-only").hidden = false;
  else document.querySelectorAll(".h-local").forEach(n => {
    if (n.id === "h-note" || n.id === "h-arrangemsg" || n.id === "h-master") return;
    n.hidden = false;
  });
  bindStatusOperator();
  if (status?.operatorAccess) window.exvs2MountPlayerCounts($("#srvsum"));
  if (status?.operatorAccess) window.exvs2MountSearchLine($("#h-searching"));
  if (!localOp) {
    pollVisible(async () => { bindStatusOperator.refresh ? await bindStatusOperator.refresh() : drawStatusCards(await loadStatus()); }, 3000);
    return;
  }
  let data = null, cabBusy = new Set(), drawing = false, lmPending = null;
  const DOT = { running: "ok", checking: "warn", blocked: "warn", error: "bad" };
  const MMDOT = { online: "ok", checking: "warn", unreachable: "bad" };
  const light = (dot, title, ...lines) => el("div", { class: "light" }, el("i", { class: "dot " + dot, "aria-hidden": "true" }),
    el("div", {}, el("b", { text: title }), ...lines.filter(Boolean).map(t => el("span", { class: t.cls || "", text: t.text ?? t }))));

  const drawLights = d => {
    const lm = d.lm, mm = d.matchmaking;
    let lmDot = DOT[lm.state] || "off", lmLine = lmModeTitle(lm.mode) + " · " + (lm.message || lm.state);
    if (lm.seats && lm.seats.length) lmLine += " · " + lm.seats.join(", ");
    const lines = [lmLine];
    // [2026-11-19] item 34: a running cab whose lmnfig.ini names another address won't find this LM.
    if (lm.mismatch && lm.mismatch.length) {
      lmDot = "bad";
      lines.unshift({ cls: "bad", text: `⚠ LM address mismatch: ${lm.mismatch.join(", ")} (lmnfig.ini), but the LM is on ${lm.lanIp}. Use LM IP… to fix it.` });
    }
    const mmLine = mm.state === "notSet" ? mm.message : mm.state === "online" ? `${mm.label ? mm.label + " · " : ""}${mm.counts}${mm.version ? " · v" + mm.version : ""}` : mm.message;
    if (!drawKeyChanged($("#h-lights"), JSON.stringify([d.cardServer, lmDot, lines, mm.state, mmLine]))) return;   // [2026-12-06 perf] unchanged
    $("#h-lights").replaceChildren(
      light(d.cardServer.running ? "ok" : "bad", "Card server", d.cardServer.running ? `Running · ${d.cardServer.url}` : "Not running"),
      light(lmDot, "Live Monitor", ...lines),
      light(mm.state === "notSet" ? "off" : (MMDOT[mm.state] || "off"), "Matchmaking", mmLine));
  };

  const drawMaster = m => {
    $("#h-master").hidden = !m.configured;
    if (!m.configured) return;
    setText($("#h-masterevery"), `every ${m.refreshSeconds} s`);
    $("#h-mlrows").replaceChildren(...(m.lines || []).map(l => el("li", { "aria-label": `${l.name}: ${l.counts}` },
      el("i", { class: "dot " + (l.state === "online" ? "ok" : l.state === "unreachable" ? "bad" : "off"), "aria-hidden": "true" }),
      el("span", { class: "nm" + (l.current ? " cur" : ""), translate: "no", text: l.name + (l.region ? ` (${l.region})` : "") }),
      l.current ? el("span", { class: "pill", text: "Current" }) : null,
      el("span", { class: "ct", title: l.state === "unreachable" ? "Not answering right now" : null, text: l.counts }))));
    $("#h-mlmsg").hidden = !m.message; setText($("#h-mlmsg"), m.message || "");
  };

  const drawNote = d => {
    let msg = null;
    if (d.noCard) msg = "⚠ " + d.noCard;
    else if (d.restartNeeded) msg = "Some changes need the card server to restart (Settings or Servers).";
    else if (d.update) msg = d.update.auto ? `Update available: ${d.update.available}${d.update.prerelease ? " (Beta)" : ""}. It installs when no cab is running.`
      : `Update available: ${d.update.available}${d.update.prerelease ? " (Beta)" : ""}. Settings › Updates shows what's new.`;
    else if (d.setupNeeded) msg = "Setup isn't finished, or this PC has no game folder yet.";
    $("#h-note").hidden = !msg; setText($("#h-notetext"), msg || "");
    $("#h-install").hidden = !(d.update && !d.noCard && !d.restartNeeded);
    $("#h-setup").hidden = !d.setupNeeded;
  };

  const drawButtons = d => {
    const play = $("#h-play"), hdr = $("#play");
    if (!(hdr && hdr.dataset.busy)) {
      const stop = d.play === "playing";
      setText(play, d.play === "starting" ? "Starting…" : stop ? "Stop" : "Play");
      play.disabled = d.play === "starting";
      play.classList.toggle("danger", stop);
    } else { setText(play, hdr.textContent); play.disabled = hdr.disabled; }
    const v = lmToggleView(d.lm.state, lmPending), start = $("#h-lm-start"), stop = $("#h-lm-stop");
    if (start && stop) {
      const stopping = v.action === "stop" || v.label === "Stopping…";
      start.hidden = stopping; stop.hidden = !stopping;
      start.disabled = v.disabled; stop.disabled = v.disabled;
      setText(start, v.label === "Starting…" ? "Starting…" : "Start LM");
      setText(stop, v.label === "Stopping…" ? "Stopping…" : "Stop LM");
      start.dataset.action = v.action || ""; stop.dataset.action = v.action || "";
    }
    const a = $("#h-arrange"); a.disabled = !d.arrange.enabled; a.title = d.arrange.help || "";
    // [2026-12-13 Home facelift] Arrange game windows only means something with two or more cabs
    const many = (d.cabs || []).length >= 2;
    a.hidden = !many;
    const last = d.arrange.last;
    if (last && last.lines && last.lines.length) {
      $("#h-arrangemsg").hidden = false; setText($("#h-arrangemsg"), last.lines[0]);
      $("#h-arrangemsg").title = last.lines.slice(1).join("\n");
    } else if (!d.arrange.enabled && d.arrange.help) { $("#h-arrangemsg").hidden = false; setText($("#h-arrangemsg"), d.arrange.help); }
    if (!many) $("#h-arrangemsg").hidden = true;
    $("#h-browser").hidden = !SHELL;
  };

  const drawOptions = o => {
    const set = (id, v) => { const c = $(id); if (document.activeElement !== c && c.checked !== v) c.checked = v; };
    set("#h-openweb", o.openWebOnStart !== false);
    set("#h-startlm", o.startLmOnStart !== false);
    $("#h-webwindow-row").hidden = !o.webWindow; set("#h-webwindow", o.webUiMode !== "browser");
    $("#h-closetray-row").hidden = !o.webWindow; set("#h-closetray", o.closeToTray !== false);
  };

  const homeLayout = window.exvs2HomeLayout($("#h-grid"));
  // ··· menus: one open at a time, closed by a click elsewhere or Esc
  document.addEventListener("click", e => { document.querySelectorAll(".home details.h-more[open]").forEach(d => { if (!d.contains(e.target)) d.open = false; }); });
  document.addEventListener("keydown", e => { if (e.key === "Escape") document.querySelectorAll(".home details.h-more[open]").forEach(d => { d.open = false; }); });

  // ---- cab rows: updated in place while the same cabs are listed (a rebuild mid-click swallowed the click) ----
  const rows = new Map();
  const seatLabels = c => Array.from({ length: 16 }, (_, i) => i + 1).map(n => [n, n === c.seat ? `Seat ${n} (now)` : (c.taken || []).includes(n) ? `Seat ${n} (taken)` : `Seat ${n}`]);
  const makeRow = c => {
    const launch = el("input", { type: "checkbox", "aria-label": `Start ${c.name} with Play` });
    launch.addEventListener("change", () => busy(null, async () => { await api("/api/op/cabs/launch-with-play", { name: c.id, on: launch.checked }); }));
    const name = el("div", { class: "nmt", translate: "no" });
    const cardLine = el("div", { class: "cabcard", role: "status", hidden: true });
    const hashBox = el("div", { class: "cab-hashes", hidden: true });
    const readerActs = el("div", { class: "row cab-reader-acts", hidden: true });
    // [2026-12-05] a closed cab whose Server= is on this PC but on a port the Client doesn't open: one line and a Fix button
    const portText = el("span", {});
    const portFix = el("button", { type: "button", class: "ghost", text: "Fix", title: "Point this cab at the port the Client listens on" });
    const portLine = el("div", { class: "cabcard", role: "status", hidden: true }, portText, " ", portFix);
    portFix.addEventListener("click", () => busy(portFix, async () => { const x = await api("/api/op/cabs/fix-port", { name: c.id }); banner(x.message || "Fixed."); await refresh(); }));
    const state = el("span", { class: "st" });
    // [2026-12-13 Home facelift] compact row: dot + name, one meta line (state · seat), then Play/Stop, Settings and ···
    const dot = el("i", { class: "dot off", "aria-hidden": "true" });
    const seatTxt = el("span", { class: "h-seat" });
    const toggle = el("button", { type: "button", class: "cabtoggle", "aria-label": "Play or stop " + c.name });
    const pick = el("select", { "aria-label": "New seat for " + c.name, "data-nodirty": "" });
    const change = el("button", { type: "button", class: "ghost", text: "Change seat", title: "Change this cab's seat and restart it" });
    const undo = el("button", { type: "button", class: "ghost", text: "Undo" });
    const settings = el("a", { class: "btn ghost", href: c.settings, "aria-label": "Open settings for " + c.name, text: "Settings" });
    toggle.addEventListener("click", () => cabPlay(c.id));
    change.addEventListener("click", () => { more.open = false; seat(c.id, +pick.value || null); });
    undo.addEventListener("click", () => { more.open = false; seat(c.id, null); });
    // [2026-12-02 item 18] One actions cell that wraps, so every button stays visible without a sideways scrollbar.
    const autoInp = el("input", { type: "checkbox" });
    const autoLab = el("label", { class: "cab-card-opts check" }, autoInp, " Tap my card automatically");
    autoInp.addEventListener("change", () => busy(null, async () => {
      const x = await api("/api/op/vault/autotap", { folder: c.id, on: autoInp.checked });
      if (x && x.message) banner(x.message);
    }));
    // Seat picking, Undo and auto-tap live under ··· (and on Cabs), so the row stays one clean line.
    const seatLab = el("label", { class: "h-menu-seat" }, el("span", { text: "Seat" }), pick);
    const menu = el("div", { class: "h-menu" }, seatLab, change, undo, autoLab);
    const more = el("details", { class: "h-more" }, el("summary", { class: "btn ghost", title: "Seat and card options", "aria-label": "More for " + c.name, text: "···" }), menu);
    const nameCell = el("td", { class: "nm" }, el("div", { class: "h-nmrow" }, dot, name), el("div", { class: "h-meta" }, state, seatTxt), cardLine, hashBox, readerActs, portLine);
    launch.title = "Start this cab with Play";
    const tr = el("tr", {}, el("td", { class: "wp" }, launch), nameCell, el("td", { class: "acts" }, toggle, settings, more));
    return { tr, launch, name, dot, seatTxt, more, cardLine, hashBox, readerActs, portLine, portText, autoInp, autoLab, state, toggle, pick, change, cab: c };
  };
  const updateRow = (r, c) => {
    r.cab = c;
    if (document.activeElement !== r.launch && r.launch.checked !== !!c.launchWithPlay) r.launch.checked = !!c.launchWithPlay;
    setText(r.name, c.title); r.name.title = c.title;
    setText(r.cardLine, c.cardLine || ""); r.cardLine.hidden = !c.cardLine;   // [2026-12-05] plain card line from the Client
    r.cardLine.classList.toggle("integrity-bad", !!(c.cardLine && c.cardLineBad));   // [2026-12-06] red: online play is off for this cab
    fillIntegrityHashes(r.hashBox, c.integrityHashes || []);   // [2026-12-07] found vs approved SHA-256, failing files only
    fillCardReaderActions(r.readerActs, c.id, c.cardReader, refresh);
    r.autoLab.hidden = !c.hookCard;
    r.autoInp.setAttribute("aria-label", "Tap my card automatically on " + c.name);
    if (document.activeElement !== r.autoInp && r.autoInp.checked !== !!c.autoTap) r.autoInp.checked = !!c.autoTap;
    setText(r.portText, c.portLine || ""); r.portLine.hidden = !c.portLine;   // [2026-12-05] stale Server= port line (with Fix)
    setText(r.state, c.stopping === "closing" ? "Closing…" : c.stopping === "force-closing" ? "Ending…" : c.running ? "Running" : "Stopped");
    r.state.className = "st " + (c.running ? "ok" : "off");
    r.dot.className = "dot " + (c.running ? "ok" : c.stopping ? "warn" : "off");
    setText(r.seatTxt, c.seat ? " · Seat " + c.seat : "");
    if (!cabBusy.has(c.id)) {
      const forcing = c.stopping === "closing", ending = c.stopping === "force-closing";
      setText(r.toggle, forcing ? "Force stop" : ending ? "Ending…" : c.running ? "Stop" : "Play");
      r.toggle.classList.toggle("danger", c.running || forcing);
      r.toggle.disabled = ending || !c.exeExists;
      r.toggle.dataset.mode = forcing ? "force" : c.running ? "stop" : "play";
    }
    if (document.activeElement !== r.pick) {
      const want = seatLabels(c), have = [...r.pick.options].map(o => o.textContent);
      if (have.length !== want.length || r.pick.dataset.key !== JSON.stringify(want)) {
        r.pick.replaceChildren(...want.map(([n, t]) => el("option", { value: String(n), text: t })));
        r.pick.dataset.key = JSON.stringify(want);
      }
      if (c.seat) r.pick.value = String(c.seat);
    }
    r.change.disabled = !c.seat || !!c.error;
    r.pick.disabled = !!c.error;
    r.tr.title = c.error || "";
  };
  const drawCabs = list => {
    const body = $("#h-cabs");
    const on = list.filter(c => c.running).length;
    setText($("#h-cabsum"), list.length ? `${on} of ${list.length} running` : "");
    $("#h-nocabs").hidden = list.length > 0;
    const ids = list.map(c => c.id).join("\n");
    if (body.dataset.ids !== ids) {
      rows.clear();
      body.replaceChildren(...list.map(c => { const r = makeRow(c); rows.set(c.id, r); return r.tr; }));
      body.dataset.ids = ids;
    }
    for (const c of list) updateRow(rows.get(c.id), c);
  };

  const draw = d => { data = d; setText($("#h-name"), d.name); setText($("#h-versions"), `Client ${d.versions.client} · Game ${d.versions.game}${d.versions.gamePlaceholder ? " (placeholder)" : ""}${d.versions.matchmaker ? " · Matchmaking server " + d.versions.matchmaker : ""}`);
    if (d.layout) homeLayout.set(d.layout);
    drawLights(d); drawMaster(d.master); drawNote(d); drawButtons(d); drawOptions(d.options); drawCabs(d.cabs || []); };
  const refresh = async () => {
    if (drawing) return; drawing = true;
    try {
      const d = await api("/api/op/client/home");
      let s = status;
      try { s = await loadStatus(); } catch { }
      draw(d);
      if (bindStatusOperator.sync) bindStatusOperator.sync(s);
    } catch (e) { if (e.status === 403) { document.querySelectorAll(".h-local").forEach(n => n.hidden = true); $("#h-only").hidden = false; } }
    finally { drawing = false; }
  };

  // ---- actions ----
  async function cabPlay(id) {
    const r = rows.get(id); if (!r || cabBusy.has(id)) return;
    const mode = r.toggle.dataset.mode;
    cabBusy.add(id); r.toggle.disabled = true;
    try {
      if (mode === "force") { setText(r.toggle, "Ending…"); await api("/api/op/cabs/stop", { name: id }); }
      else if (mode === "stop") {
        // Intent from the label, action from a live check: a stale Stop never starts this cab (and a stale Play never stops it).
        await refresh(); if (!rows.get(id)?.cab.running) return;
        if (!confirm(`Stop ${r.cab.title}? This force-quits the game and everything it started. A match in progress on it is lost. The card server and LM keep running.`)) return;
        setText(r.toggle, "Stopping…");
        const x = await api("/api/op/cabs/stop", { name: id });
        if (x.message) banner(r.cab.title + ": " + x.message);
      } else {
        await refresh(); if (rows.get(id)?.cab.running) return;
        if (typeof playGate === "function" && !await playGate()) return;
        setText(r.toggle, "Starting…");
        const x = await api("/api/op/cabs/play-one", { name: id });
        if (x.result) playBanner([x.result], `${r.cab.title}: ${x.result.message}`, x.result.started ? "" : "warn");
      }
    } catch (e) { if (e.code === "fix_addresses" && typeof fixBanner === "function") fixBanner(e.message); else banner(e.message, "bad"); }
    finally { cabBusy.delete(id); await refresh(); }
  }

  async function seat(id, n) {
    const r = rows.get(id); if (!r) return;
    const name = r.cab.name;
    await busy(null, async () => {
      const k = await api("/api/op/cabs/seat-check?name=" + encodeURIComponent(name) + (n ? "&seat=" + n : ""));
      const lines = [n ? `Close ${r.cab.title}, set its seat ${k.currentSeat ?? "?"} → ${n} (PCB_${String(n - 1).padStart(2, "0")}), then start it again.` : `Close ${r.cab.title}, put back its files from before the last seat change, then start it again.`];
      if (k.refused) { banner("Can't do this now: " + k.refused, "bad"); return; }
      for (const w of k.warnings || []) lines.push("⚠ " + w);
      lines.push("Only this cab's own program is closed. testmode_pcb.json is backed up first; battle mode is never changed.");
      if (!confirm(lines.join("\n\n"))) return;
      const x = n ? await api("/api/op/cabs/seat", { name, seat: n }) : await api("/api/op/cabs/seat-undo", { name });
      if (x && x.message) banner(r.cab.title + ": " + x.message, x.ok === false ? "bad" : "");
    });
    await refresh();
  }

  // Play / Stop: the same button logic as the top bar's Play (ticked cabs, confirm, live re-check).
  $("#h-play").addEventListener("click", () => { const b = $("#play"); if (b) b.click(); setTimeout(refresh, 300); });
  const runLm = async (e) => {
    const action = e.currentTarget.dataset.action; if (!action || lmPending) return;
    lmPending = action; if (data) drawButtons(data);
    try { await (action === "stop" ? apiConfirm("/api/op/lm/stop") : api("/api/op/lm/start", {})); }
    catch (err) { if (err.code !== "cancelled") banner(err.message, "bad"); }
    finally { lmPending = null; await refresh(); }
  };
  $("#h-lm-start").addEventListener("click", runLm);
  $("#h-lm-stop").addEventListener("click", runLm);
  $("#h-browser").addEventListener("click", () => shellOpenInBrowser());
  $("#h-install").addEventListener("click", async e => {
    const b = e.currentTarget; if (b.disabled || clientUpdating) return;
    if (!confirm("Install the update now? The Client restarts; cabs must not be running.")) return;
    await updateOnce(b, "/api/op/update/install");
  });
  $("#h-arrange").addEventListener("click", e => busy(e.target, async () => { await api("/api/op/cabs/arrange/now", {}); await refresh(); }));
  // LM IP…
  $("#h-lmip").addEventListener("click", e => busy(e.target, async () => {
    const v = await api("/api/op/client/lm-ip");
    setText($("#h-lmipnow"), `The stand-in LM is on ${v.bound || "no address yet"}. Each cab's lmnfig.ini should name the same address.`);
    fillIpPicker($("#h-lmipsel"), { choices: (v.choices || []).filter(c => c.value && c.value !== "auto").map(c => ({ value: c.value, label: c.label, warn: c.warn })), current: v.current || "auto", keepAuto: true });
    const paintWarn = () => {
      const w = $("#h-lmipwarn"); if (!w) return;
      const value = ipPickerValue($("#h-lmipsel"));
      const msg = ((v.choices || []).find(c => c.value === value) || {}).warn || "";
      w.textContent = msg; w.hidden = !msg;
    };
    $("#h-lmipsel").addEventListener("change", paintWarn);
    $("#h-lmipdlg .ipcustom")?.addEventListener("input", paintWarn);
    paintWarn();
    $("#h-lmipdlg").showModal();
  }));
  $("#h-lmipcancel").addEventListener("click", () => $("#h-lmipdlg").close());
  $("#h-lmipsave").addEventListener("click", e => busy(e.target, async () => {
    if (!ipPickerCheck($("#h-lmipsel"), { allowAuto: true })) return;
    const value = ipPickerValue($("#h-lmipsel"));
    await api("/api/op/client/lm-ip", { value });
    $("#h-lmipdlg").close(); banner(value === "auto" ? "LM IP set to Auto." : `LM IP set to ${value}.`);
    await refresh();
  }));
  // Port… (the same editor as Settings › Port)
  $("#h-port").addEventListener("click", () => { mountPortEditor($("#h-portbox")); $("#h-portdlg").showModal(); });
  $("#h-portclose").addEventListener("click", () => $("#h-portdlg").close());
  // startup options: saved like Settings does, one field at a time
  const saveOpt = (id, body) => $(id).addEventListener("change", e => busy(null, async () => {
    try { await api("/api/op/settings", body(e.target.checked)); } catch (err) { e.target.checked = !e.target.checked; throw err; }
  }));
  saveOpt("#h-openweb", v => ({ openWebOnStart: v }));
  saveOpt("#h-startlm", v => ({ startLmOnStart: v }));
  saveOpt("#h-webwindow", v => ({ webUiMode: v ? "window" : "browser" }));
  saveOpt("#h-closetray", v => ({ closeToTray: v }));

  // ---- log: the same lines as Settings › Log (filter, level, Copy); folding is remembered in this browser ----
  const CAP = 2000, rank = { debug: 0, info: 1, warn: 2, error: 3 }, lines = [];
  let after = 0;
  const FOLD = "exvs2.home.logFolded";
  const fold = on => {
    $(".h-log").classList.toggle("folded", on);
    setText($("#h-logtoggle"), on ? "Show log" : "Hide log"); $("#h-logtoggle").setAttribute("aria-expanded", on ? "false" : "true");
    try { localStorage.setItem(FOLD, on ? "1" : "0"); } catch { }
  };
  // [2026-12-13 Home facelift] the Log card starts folded (one line) until it is opened; that choice is remembered here
  let folded = true; try { folded = localStorage.getItem(FOLD) !== "0"; } catch { }
  fold(folded);
  $("#h-logtoggle").addEventListener("click", () => fold(!$(".h-log").classList.contains("folded")));
  const fmt = l => `${new Date(l.at).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false })} ${l.level.toUpperCase().padEnd(5)} [${l.source}] ${l.text}`;
  const cls = l => ({ warn: "w", error: "e", debug: "d" }[l.level] || "");
  const shown = () => {
    const min = rank[$("#h-level").value] ?? 0, q = $("#h-filter").value.toLowerCase();
    return lines.filter(l => (rank[l.level] ?? 1) >= min && (!q || l.text.toLowerCase().includes(q) || l.source.toLowerCase().includes(q))).slice(-CAP);
  };
  const paint = () => {
    const box = $("#h-log"), near = box.scrollHeight - box.scrollTop - box.clientHeight < 48;
    const sel = window.getSelection && String(window.getSelection() || "");   // keep still while text is selected
    box.replaceChildren(...shown().map(l => el("div", { class: cls(l), text: fmt(l) })));
    if (near && !sel) box.scrollTop = box.scrollHeight;
  };
  $("#h-level").addEventListener("change", paint); $("#h-filter").addEventListener("input", paint);
  $("#h-copy").addEventListener("click", async () => {
    const sel = String(window.getSelection?.() || "");
    const text = sel && $("#h-log").contains(window.getSelection().anchorNode) ? sel : shown().map(fmt).join("\n");
    try { await navigator.clipboard.writeText(text); banner("Copied."); } catch { banner("Select the log text and copy it.", "warn"); }
  });
  const pollLog = async () => {
    if (document.hidden) return;
    const got = await api("/api/op/logs?after=" + after);
    if (got.length) { lines.push(...got); after = got[got.length - 1].seq; if (lines.length > CAP) lines.splice(0, lines.length - CAP); if (!$(".h-log").classList.contains("folded")) paint(); }
  };
  $("#h-logtoggle").addEventListener("click", () => { if (!$(".h-log").classList.contains("folded")) { paint(); const b = $("#h-log"); b.scrollTop = b.scrollHeight; } });

  await refresh();
  await pollLog().catch(() => { });
  { const b = $("#h-log"); b.scrollTop = b.scrollHeight; }
  setInterval(() => { if (!document.hidden) refresh(); }, 2000);
  setInterval(() => pollLog().catch(() => { }), 1500);
  document.addEventListener("visibilitychange", () => { if (!document.hidden) { refresh(); pollLog().catch(() => { }); } });
};
