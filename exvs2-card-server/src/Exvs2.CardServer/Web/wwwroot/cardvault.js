"use strict";
// [2026-12-05] Your cards: every card a cab has used, use one in any cab (a running cab takes it at its next card read), and a backup file to move cards.
// Uses app.js helpers ($, el, api, banner, busy, csrfToken). Card ids are never shown; only a name and dates.
(() => {
  const when = s => { if (!s) return "Never"; const d = new Date(s); return isNaN(d) ? "Never" : d.toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" }); };
  let showHidden = false;

  function draw(v) {
    const rows = $("#cv-rows"); if (!rows) return;
    const cabs = v.cabs || [];
    const hc = $("#cv-hookcards");
    if (hc) hc.replaceChildren(...cabs.map(x => {
      const box = el("input", { type: "checkbox" }); box.checked = x.hookCard !== false;
      box.addEventListener("change", () => busy(null, async () => {
        try { const r = await api("/api/op/vault/hookcard", { folder: x.id, on: box.checked }); banner(r.message); draw(r.view); }
        catch (e) { box.checked = !box.checked; throw e; }
      }));
      return el("label", { class: "check" }, box, " Use my Client card in " + x.name);
    }));
    $("#cv-empty").hidden = (v.cards || []).length > 0;
    const live = $("#cv-live"); if (live) live.hidden = !cabs.some(x => x.running);
    rows.replaceChildren(...(v.cards || []).map(c => {
      const pick = el("select", { "aria-label": "Cab for " + c.label },
        el("option", { value: "", text: c.inCab ? "In " + c.inCab : "Pick a cab" }),
        ...cabs.filter(x => x.name !== c.inCab).map(x => el("option", { value: x.id, text: x.name + (x.running ? " (running)" : "") })));
      return el("tr", {},
        el("td", {}, el("b", { text: c.label }),
          c.profile ? el("div", { class: "muted", text: "Profile: " + c.profile }) : c.profile === "" ? el("span", { class: "pill warn", text: "No profile yet (new card)" }) : null,
          c.clash ? el("span", { class: "pill warn", text: "Shares an id with another card" }) : null,
          c.archived ? el("span", { class: "pill", text: "Removed" }) : null),
        el("td", { text: c.created ? when(c.created) : "Unknown" }),
        el("td", { text: when(c.lastUsed) + (c.lastCab ? " · " + c.lastCab : "") }),
        el("td", {}, pick, el("button", { type: "button", text: "Use", onclick: e => busy(e.target, async () => {
          if (!pick.value) throw new Error("Pick a cab first.");
          const r = await api("/api/op/vault/restore", { id: c.id, folder: pick.value }); banner(r.message); draw(r.view);
        }) })),
        el("td", { class: "acts actrow" },
          el("button", { type: "button", class: "ghost", text: "Rename", onclick: e => busy(e.target, async () => {
            const n = prompt("Name", c.label); if (n == null) return; draw(await api("/api/op/vault/rename", { id: c.id, label: n }));
          }) }),
          c.archived
            ? el("button", { type: "button", class: "ghost", text: "Show again", onclick: e => busy(e.target, async () => draw(await api("/api/op/vault/archive", { id: c.id, archived: false }))) })
            : el("button", { type: "button", class: "ghost", text: "Remove from list", onclick: e => busy(e.target, async () => {
              if (!confirm(`Hide ${c.label}? The card is still kept and its stats stay on the card server.`)) return;
              draw(await api("/api/op/vault/archive", { id: c.id, archived: true }));
            }) })));
    }));
  }

  const load = async () => draw(await api("/api/op/vault" + (showHidden ? "?archived=true" : "")));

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

  async function init() {
    const sec = $("#cv-cards"); if (!sec || sec.dataset.ready) return;
    sec.dataset.ready = "1";
    try { await load(); sec.hidden = false; } catch (e) { if (e.status !== 403) { sec.hidden = false; banner(e.message, "bad"); } return; }
    $("#cv-showhidden").addEventListener("change", e => { showHidden = e.target.checked; busy(null, load); });
    $("#cv-export").addEventListener("click", e => busy(e.target, () => exportFile(e.target)));
    $("#cv-import").addEventListener("click", e => busy(e.target, importFile));
  }
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", init); else init();
})();
