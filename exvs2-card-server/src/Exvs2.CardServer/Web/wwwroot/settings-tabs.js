"use strict";
// [2026-11-22] Settings sub-tabs. Each section of the Settings page is its own tab, and the pages that used to sit in
// the top bar (Game folders, Controls, Hook settings, Updates, Log; Cabs keeps its own page) open inside Settings in a frame. Only the open
// tab's frame exists, so a page's pollers (Log, Game folders) stop as soon as you leave its tab.
// Deep links: /settings/<tab> or /settings#<tab> (older #section ids such as #import and #lmsec still work).
(() => {
  if (document.body?.dataset.page !== "settings") return;
  // [2026-12-02 item 21] Three groups for a new player: Getting started, Play online, Advanced (operator and upkeep).
  // The third field is the page a tab opens in a frame; GROUP says which group a tab is in (unlisted: Advanced).
  const TABS = [
    ["language", "Language & look"], ["controls", "Controls", "/binds"], ["pc", "This PC"],
    ["matchmaking", "Matchmaking"], ["hook", "Hook settings"], ["room", "Current room"], ["lm", "LM"], ["netdiag", "Network diagnostics"],
    ["server", "Server"], ["port", "Card server port"], ["event", "Event mode"], ["password", "Operator password"], ["security", "Security"],
    ["import", "Import cards"], ["images", "Image source"], ["backups", "Backups"], ["export", "Export logs"],
    ["updates", "Updates", "/updates"], ["log", "Log", "/logs"],
  ];
  const GROUP = { language: "start", controls: "start", pc: "start", matchmaking: "online", hook: "online", room: "online", lm: "online", netdiag: "online" };
  const groupOf = t => GROUP[t[0]] || "adv";

  const ALIAS = { langsec: "language", portsec: "port", roomautosec: "room", lmsec: "lm", eventlink: "event", exportsec: "export", imgsrc: "images",
    binds: "controls", logs: "log", connection: "matchmaking", tag: "matchmaking", impreq: "import", patches: "hook" };
  const known = new Set(TABS.map(t => t[0]));
  const tabOf = () => {
    const m = /^\/settings\/([^/?#]+)/.exec(location.pathname || "");
    if (m && known.has(m[1])) return m[1];
    const h = (location.hash || "").replace(/^#/, "");
    if (known.has(h)) return h;
    if (ALIAS[h]) return ALIAS[h];
    const sec = h && document.getElementById(h);
    const owner = sec && sec.closest("[data-stab]");
    return owner ? owner.dataset.stab : "language";
  };
  const main = document.querySelector("main"); if (!main) return;
  const sections = [...main.querySelectorAll("section[data-stab]")];
  // The LM preview and Event "Save" also use .row.end; never take the first one. Bind the real #save row.
  const saveBtn = document.getElementById("save");
  const save = saveBtn ? saveBtn.closest(".row") : null;
  const saveMsg = document.getElementById("savemsg");
  const lmpreview = document.getElementById("lmpreview");
  const list = el("nav", { class: "stabs", "aria-label": "Settings sections" });
  const panel = el("div", { class: "stabpanel" });
  const layout = el("div", { class: "stabs-layout" }, list, panel);
  (sections[0] || save).before(layout);
  sections.forEach(s => panel.append(s));
  const frameHost = el("div", { class: "stabframe-host" });
  panel.append(frameHost);
  if (lmpreview) panel.append(lmpreview);
  if (save) panel.append(save);
  if (saveMsg) panel.append(saveMsg);
  const links = new Map();
  const group = (title, items) => el("div", { class: "stabs-group" }, el("h3", { text: title }), ...items.map(([id, text]) => {
    const a = el("a", { href: "/settings/" + id, text, "data-stab": id });
    a.addEventListener("click", e => { if (e.button || e.metaKey || e.ctrlKey || e.shiftKey) return; e.preventDefault(); go(id, true); });
    links.set(id, a); return a;
  }));
  list.append(group("Getting started", TABS.filter(t => groupOf(t) === "start")), group("Play online", TABS.filter(t => groupOf(t) === "online")), group("Advanced", TABS.filter(t => groupOf(t) === "adv")));
  // phones: a dropdown instead of the list
  const pick = el("select", { class: "stabs-pick", "aria-label": "Settings sections" }, ...TABS.map(([id, text]) => el("option", { value: id, text })));
  pick.addEventListener("change", () => go(pick.value, true));
  layout.before(pick);
  let frame = null;
  let opened = null;
  let ndOpen = null;   // [2026-12-17 network diagnostics] set below; runs the checks the first time the tab opens
  const go = (id, push) => {
    if (!known.has(id)) id = "language";
    opened = id;
    const tab = TABS.find(t => t[0] === id);
    for (const [k, a] of links) { const on = k === id; a.classList.toggle("on", on); if (on) a.setAttribute("aria-current", "page"); else a.removeAttribute("aria-current"); }
    pick.value = id;
    sections.forEach(s => s.hidden = s.dataset.stab !== id);
    if (id === "netdiag" && ndOpen) ndOpen();
    const page = tab[2];
    if (save) save.hidden = !!page || id === "language" || id === "export" || id === "hook" || id === "netdiag";
    if (saveMsg) saveMsg.hidden = !!page;
    // Leaving a page tab removes its frame (and with it the page's timers).
    if (frame) { frame.remove(); frame = null; }
    if (page) {
      const q = new URLSearchParams(push ? "" : location.search); q.set("embed", "1");
      frame = el("iframe", { class: "stabframe", title: tab[1], src: page + "?" + q.toString() + (push ? "" : (location.hash && !known.has(location.hash.slice(1)) ? location.hash : "")) });
      frameHost.append(frame);
    }
    if (push) history.pushState({ stab: id }, "", "/settings/" + id);
    document.title = tab[1] + " · Settings · EXVS2 Client";
  };
  window.addEventListener("message", e => {
    if (e.origin !== location.origin || !frame || e.source !== frame.contentWindow) return;
    const h = e.data && e.data.exvs2EmbedHeight;
    if (typeof h === "number" && h > 0) frame.style.height = Math.min(Math.ceil(h) + 4, 20000) + "px";
  });
  window.addEventListener("popstate", () => go(tabOf(), false));
  window.exvs2SettingsTab = id => go(id, true);
  // [2026-12-08] Settings search (settings-search.js): the tab list, which tab is open, and a way to open one without
  // adding a history entry (clearing the search puts the open tab back).
  window.exvs2SettingsTabs = {
    tabs: TABS.map(([id, text, page]) => ({ id, text, page: page || null })),
    current: () => opened,
    open: (id, push) => go(id, !!push),
  };
  // [2026-12-17 network diagnostics] Run checks: seven plain checks from /api/op/netdiag, shown one at a time so a new
  // player sees each one finish. Read-only: nothing on the PC or the router changes. The checks also run once when the tab opens.
  const ndList = document.getElementById("netdiaglist"), ndRun = document.getElementById("netdiagrun"), ndSum = document.getElementById("netdiagsum");
  const ND_NAMES = ["Internet connection", "Matchmaking server", "Wired or Wi-Fi", "Other players can reach you", "IPv6", "VPN", "Game frame rate"];
  const ndWord = { ok: "OK", warn: "Check this", info: "Info" };
  const ndRow = (name, state, line) => el("div", { class: "netdiag-row " + (state || "wait"), role: "listitem" },
    el("span", { class: "netdiag-dot", "aria-hidden": "true" }),
    el("div", { class: "netdiag-text" }, el("b", { text: name }), el("div", { class: "muted", text: line })),
    state ? el("span", { class: "pill " + (state === "ok" ? "ok" : state === "warn" ? "warn" : ""), text: ndWord[state] || "" }) : null);
  let ndBusy = false, ndDone = false;
  const ndGo = async () => {
    if (!ndList || ndBusy) return;
    ndBusy = true; ndDone = true;
    if (ndRun) { ndRun.disabled = true; ndRun.textContent = "Checking…"; }
    if (ndSum) ndSum.textContent = "";
    ndList.replaceChildren(...ND_NAMES.map((n, i) => ndRow(n, null, i === 0 ? "Checking…" : "Waiting…")));
    let checks = [], standingLine = "";
    try { const nd = await api("/api/op/netdiag"); checks = nd.checks || []; standingLine = (nd.standing && nd.standing.line) || ""; }
    catch (e) { ndList.replaceChildren(ndRow("Network diagnostics", "warn", e.message || String(e))); }
    const motion = document.documentElement.getAttribute("data-motion") === "full";
    for (let i = 0; i < checks.length; i++) {
      const c = checks[i];
      const rows = ndList.children;
      if (rows[i]) rows[i].replaceWith(ndRow(c.name, c.state, c.line)); else ndList.append(ndRow(c.name, c.state, c.line));
      if (rows[i + 1]) rows[i + 1].querySelector(".muted").textContent = "Checking…";
      if (motion) await new Promise(r => setTimeout(r, 180));
    }
    const warn = checks.filter(c => c.state === "warn").length;
    // [2026-12-20 standing player list tags] the same standing status the Players list tags use
    if (ndSum && checks.length && standingLine) ndSum.textContent = standingLine + " ";
    if (ndSum && checks.length) ndSum.textContent += warn ? (warn === 1 ? "1 thing to check. Fix it, then run the checks again." : warn + " things to check. Fix them, then run the checks again.") : "Everything looks good for online play.";
    if (ndRun) { ndRun.disabled = false; ndRun.textContent = "Check again"; }
    ndBusy = false;
  };
  if (ndRun) ndRun.addEventListener("click", ndGo);
  ndOpen = () => { if (!ndDone) ndGo(); };
  if (opened === "netdiag") ndOpen();
  go(tabOf(), false);
  const sec = location.hash && document.getElementById(location.hash.slice(1));
  if (sec && sec.matches("section,[data-stab] *")) setTimeout(() => sec.scrollIntoView({ block: "start" }), 0);
})();
