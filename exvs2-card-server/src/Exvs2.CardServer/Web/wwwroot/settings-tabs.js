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
    ["language", "Language & look"], ["games", "Game folders", "/games"], ["controls", "Controls", "/binds"], ["pc", "This PC"],
    ["matchmaking", "Matchmaking"], ["hook", "Hook settings"], ["room", "Current room"], ["lm", "LM"],
    ["server", "Server"], ["port", "Card server port"], ["event", "Event mode"], ["password", "Operator password"], ["security", "Security"],
    ["import", "Import cards"], ["images", "Image source"], ["backups", "Backups"], ["export", "Export logs"],
    ["updates", "Updates", "/updates"], ["log", "Log", "/logs"],
  ];
  const GROUP = { language: "start", games: "start", controls: "start", pc: "start", matchmaking: "online", hook: "online", room: "online", lm: "online" };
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
  const go = (id, push) => {
    if (!known.has(id)) id = "language";
    opened = id;
    const tab = TABS.find(t => t[0] === id);
    for (const [k, a] of links) { const on = k === id; a.classList.toggle("on", on); if (on) a.setAttribute("aria-current", "page"); else a.removeAttribute("aria-current"); }
    pick.value = id;
    sections.forEach(s => s.hidden = s.dataset.stab !== id);
    const page = tab[2];
    if (save) save.hidden = !!page || id === "language" || id === "export" || id === "hook";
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
  go(tabOf(), false);
  const sec = location.hash && document.getElementById(location.hash.slice(1));
  if (sec && sec.matches("section,[data-stab] *")) setTimeout(() => sec.scrollIntoView({ block: "start" }), 0);
})();
