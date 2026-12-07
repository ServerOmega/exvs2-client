"use strict";
// [2026-12-05] Your cards: every card a cab has used, use one in any cab (a running cab takes it at its next card read), and a backup file to move cards.
// Uses app.js helpers ($, el, api, banner, busy, csrfToken). Card ids are never shown; only a name and dates.
(() => {
  const when = s => { if (!s) return "Never"; const d = new Date(s); return isNaN(d) ? "Never" : d.toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" }); };
  let showHidden = false, showUnused = false, lastView = null;

  const unused = c => !c.inCab && c.profile === "";
  const trashIcon = () => {
    const s = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    s.setAttribute("viewBox", "0 0 16 16"); s.setAttribute("width", "14"); s.setAttribute("height", "14");
    s.setAttribute("aria-hidden", "true"); s.classList.add("cv-trash");
    const p = document.createElementNS("http://www.w3.org/2000/svg", "path");
    p.setAttribute("fill", "currentColor");
    p.setAttribute("d", "M6.5 2h3l.5 1H13v1.5H3V3h3l.5-1zM4 5h8l-.6 8.2A1 1 0 0 1 10.4 14H5.6a1 1 0 0 1-1-.8L4 5zm2 1.5V12h1.2V6.5H6zm2.8 0V12H10V6.5H8.8z");
    s.append(p); return s;
  };
  const rowActions = (c, draw) => {
    const box = el("div", { class: "cv-rowacts" });
    const showButtons = () => { box.replaceChildren(rename, action); };
    const rename = el("button", { type: "button", class: "ghost", text: "Rename", onclick: ev => { ev.preventDefault(); busy(ev.target, async () => {
      const n = prompt("Player name (1 to 12 characters). It's the name the game shows.", c.label); if (n == null) return; draw(await api("/api/op/vault/rename", { id: c.id, name: n }));
    }); } });
    const action = c.archived
      ? el("button", { type: "button", class: "ghost", text: "Show again", onclick: ev => { ev.preventDefault(); busy(ev.target, async () => draw(await api("/api/op/vault/archive", { id: c.id, archived: false }))); } })
      : el("button", { type: "button", class: "ghost cv-remove", "aria-label": "Remove " + c.label, onclick: ev => { ev.preventDefault();
          if (c.inCab) {
            box.replaceChildren(el("p", { class: "cv-confirm-msg", text: "This card is in " + c.inCab + ". Swap it out first." }),
              el("button", { type: "button", class: "ghost", text: "OK", onclick: showButtons }));
            return;
          }
          box.replaceChildren(
            el("p", { class: "cv-confirm-msg", text: "Remove " + c.label + "? Its stats stay on the card server." }),
            el("div", { class: "cv-confirm-acts" },
              el("button", { type: "button", text: "Remove", onclick: e => busy(e.target, async () => {
                draw(await api("/api/op/vault/archive", { id: c.id, archived: true }));
              }) }),
              el("button", { type: "button", class: "ghost", text: "Cancel", onclick: showButtons })));
        } });
    if (!c.archived) { action.prepend(trashIcon(), " "); action.append("Remove"); }
    box.append(rename, action);
    return box;
  };

  function draw(v) {
    lastView = v;
    const rows = $("#cv-rows"); if (!rows) return;
    const cabs = v.cabs || [];
    const hc = $("#cv-hookcards");
    if (hc) hc.replaceChildren(...cabs.map(x => {
      const use = el("input", { type: "checkbox" }); use.checked = x.hookCard !== false;
      use.addEventListener("change", () => busy(null, async () => {
        try { const r = await api("/api/op/vault/hookcard", { folder: x.id, on: use.checked }); banner(r.message); draw(r.view); }
        catch (e) { use.checked = !use.checked; throw e; }
      }));
      const auto = el("input", { type: "checkbox" }); auto.checked = !!x.autoTap;
      auto.addEventListener("change", () => busy(null, async () => {
        try { const r = await api("/api/op/vault/autotap", { folder: x.id, on: auto.checked }); banner(r.message); draw(r.view); }
        catch (e) { auto.checked = !auto.checked; throw e; }
      }));
      return el("div", { class: "cab-card-opts" },
        el("b", { text: x.name }),
        el("label", { class: "check" }, use, " Use my Client card in " + x.name),
        el("label", { class: "check" }, auto, " Tap my card automatically"));
    }));
    const all = v.cards || [];
    const hiddenUnused = all.filter(unused);
    const shown = all.filter(c => (showUnused || !unused(c)));
    const n = $("#cv-unusedn"); if (n) n.textContent = String(hiddenUnused.length);
    const unusedBox = $("#cv-showunused"); if (unusedBox) unusedBox.closest("label").hidden = hiddenUnused.length === 0 && !showUnused;
    $("#cv-empty").hidden = shown.length > 0 || all.length === 0 ? all.length > 0 && shown.length === 0 ? false : all.length > 0 : false;
    if ($("#cv-empty")) {
      $("#cv-empty").hidden = shown.length > 0;
      $("#cv-empty").textContent = all.length === 0 ? "No cards yet. They show up here after a cab gets its first card."
        : "No cards to show. Turn on “Show unused cards” to see cards that are not in a cab and have no profile yet.";
    }
    const live = $("#cv-live"); if (live) live.hidden = !cabs.some(x => x.running);
    rows.replaceChildren(...shown.map(c => {
      const pick = el("select", { "aria-label": "Cab for " + c.label },
        el("option", { value: "", text: c.inCab ? "In " + c.inCab : "Pick a cab" }),
        ...cabs.filter(x => x.name !== c.inCab).map(x => el("option", { value: x.id, text: x.name + (x.running ? " (running)" : "") })));
      return el("tr", {},
        el("td", {}, el("b", { text: c.label }), " ", el("span", { class: "mc-mask", text: c.masked || "" }),
          c.profile ? null : el("span", { class: "pill warn", text: "Not set up yet" }),
          c.useInGame ? el("div", { class: "muted" }, "The game still shows PILOT. ",
            el("button", { type: "button", class: "ghost", text: "Use " + c.useInGame + " in the game", onclick: e => busy(e.target, async () => draw(await api("/api/op/vault/rename", { id: c.id, name: c.useInGame }))) })) : null,
          c.clash ? el("span", { class: "pill warn", text: "Shares an id with another card" }) : null,
          c.archived ? el("span", { class: "pill", text: "Removed" }) : null),
        el("td", { text: c.created ? when(c.created) : "Unknown" }),
        el("td", { text: c.lastUsed ? when(c.lastUsed) + (c.lastCab ? " · " + c.lastCab : "") : "Never used" }),
        el("td", { text: c.inCab || "—" }),
        el("td", { class: "acts" },
          el("div", { class: "cv-use" }, pick, el("button", { type: "button", text: "Use", onclick: e => busy(e.target, async () => {
            if (!pick.value) throw new Error("Pick a cab first.");
            const r = await api("/api/op/vault/restore", { id: c.id, folder: pick.value }); banner(r.message); draw(r.view);
            if (window.exvs2RefreshCabs) window.exvs2RefreshCabs();
          }) })),
          rowActions(c, draw)));
    }));
    const fc = $("#mc-fromcab");
    if (fc) {
      const keep = fc.value;
      fc.replaceChildren(...cabs.filter(c => c.masked).map(c => el("option", { value: c.id, text: c.name })));
      if (keep) fc.value = keep;
    }
    if (window.exvs2OnVaultView) window.exvs2OnVaultView(v);
  }

  window.exvs2DrawVault = draw;
  window.exvs2RefreshVault = () => load().catch(() => { });

    async function exportFile(btn) {
    const password = $("#cv-pass").value;
    if (!password && !confirm("Save without a password? Anyone who has this file can play as you.")) return;
    const r = await fetch("/api/op/vault/export", { method: "POST", credentials: "same-origin",
      headers: { "Content-Type": "application/json", "X-Requested-With": "exvs2", "X-CSRF-Token": csrfToken() },
      body: JSON.stringify({ password: password || null, includeStats: true }) });
    if (!r.ok) { let j = null; try { j = await r.json(); } catch { } throw new Error(errorText(j, `Couldn't save the backup (${r.status}).`)); }
    const blob = await r.blob();
    const cd = r.headers.get("Content-Disposition") || "";
    const m = cd.match(/filename="?([^";]+)"?/);
    const a = el("a", { href: URL.createObjectURL(blob), download: m ? m[1] : "exvs2-cards.exvs2cards" });
    document.body.append(a); a.click(); setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
    $("#cv-pass").value = "";
    banner("Backup saved. Keep the file private.");
  }

  const readFile = f => new Promise((ok, bad) => { const rd = new FileReader(); rd.onload = () => ok(String(rd.result).split(",")[1] || ""); rd.onerror = () => bad(new Error("Couldn't read that file.")); rd.readAsDataURL(f); });

  async function importFile() {
    const f = $("#cv-file").files[0]; if (!f) throw new Error("Pick a backup file.");
    const data = await readFile(f);
    const password = $("#cv-ipass").value || null;
    const p = await api("/api/op/vault/import-preview", { data, password });
    let msg = `This backup has ${p.total} card(s): ${p.add} new, ${p.already} already here.`;
    if (p.clashes) msg += ` ${p.clashes} clash with a card you already have and will be left out.`;
    if (p.hasStats) msg += " Stats are included.";
    if (!p.add && !p.statsNew) { banner(msg); return; }
    if (!confirm(msg + " Add them?")) return;
    const r = await api("/api/op/vault/import", { data, password });
    banner(r.message); draw(r.view);
    $("#cv-file").value = ""; $("#cv-ipass").value = "";
  }

  const load = async () => draw(await api("/api/op/vault" + (showHidden ? "?archived=true" : "")));

  async function init() {
    const sec = $("#cv-cards"); if (!sec || sec.dataset.ready) return;
    sec.dataset.ready = "1";
    // Wire the Add a card button and other controls first. A failed list load must not leave them dead
    // (that happened when load() was missing and init returned before these listeners ran).
    const showHiddenBox = $("#cv-showhidden");
    if (showHiddenBox) showHiddenBox.addEventListener("change", e => { showHidden = e.target.checked; busy(null, load); });
    const u = $("#cv-showunused"); if (u) u.addEventListener("change", e => { showUnused = e.target.checked; if (lastView) draw(lastView); });
    const exp = $("#cv-export"); if (exp) exp.addEventListener("click", e => busy(e.target, () => exportFile(e.target)));
    const imp = $("#cv-import"); if (imp) imp.addEventListener("click", e => busy(e.target, importFile));
    const addBtn = $("#cv-addbtn"), addPanel = $("#cv-addpanel");
    if (addBtn && addPanel) addBtn.addEventListener("click", () => {
      const open = addPanel.hidden;
      addPanel.hidden = !open;
      addBtn.setAttribute("aria-expanded", open ? "true" : "false");
    });
    const setChoice = which => {
      for (const id of ["save", "new", "import"]) {
        const fields = $("#cv-panel-" + id), btn = $("#cv-choice-" + id);
        if (fields) fields.hidden = which !== id;
        if (btn) btn.setAttribute("aria-pressed", which === id ? "true" : "false");
      }
    };
    for (const id of ["save", "new", "import"]) {
      const btn = $("#cv-choice-" + id);
      if (btn) btn.addEventListener("click", () => setChoice(id));
    }
    const file = $("#cv-file"), pass = $("#cv-ipass");
    if (file && pass) file.addEventListener("change", async () => {
      pass.hidden = true; pass.value = "";
      const f = file.files[0]; if (!f) return;
      try { const env = JSON.parse(await f.text()); if (env && env.encrypted) { pass.hidden = false; pass.focus(); } }
      catch { /* Import shows a one-line error if the file is not a backup. */ }
    });
    setInterval(() => { if (!document.hidden && $("#cv-cards") && !$("#cv-cards").closest("[hidden]")) load().catch(() => { }); }, 3000);
    try { await load(); } catch (e) { if (e.status !== 403) banner(e.message, "bad"); }
  }
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", init); else init();
})();
