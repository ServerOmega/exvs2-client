"use strict";
// [2026-11-19] Servers page: optional master list (GET/POST /api/op/servers/master). Uses app.js helpers ($, el, api, banner).
(() => {
  const start = async () => {
    if (!document.getElementById("mlsec")) return;
    // [2026-11-21] Master list is hideable; shown by default; the choice is kept in this browser only.
    const ML_KEY = "exvs2.masterlist.open";
    const mlOpen = () => { try { return localStorage.getItem(ML_KEY) !== "0"; } catch { return true; } };
    const setMlOpen = on => {
      const body = document.getElementById("mlbody"), btn = document.getElementById("mltoggle");
      if (body) body.hidden = !on;
      if (btn) { btn.textContent = on ? "Hide" : "Show"; btn.setAttribute("aria-expanded", String(on)); }
      try { localStorage.setItem(ML_KEY, on ? "1" : "0"); } catch { }
    };
    // [2026-11-22] The master list now has its own tab on Servers (hidden until picked), so no Hide button there.
    if (document.getElementById("mltoggle")) { document.getElementById("mltoggle").addEventListener("click", () => setMlOpen(!mlOpen())); setMlOpen(mlOpen()); }
    // [2026-11-20] The server's connection policy from the master (no player data): wired filter, bars, widening.
    const policy = cf => {
      if (!cf || !cf.enabled) return null;
      const chips = [el("span", { class: "pill", text: cf.verifiedWired ? "Wired filter (verified)" : "Wired filter" })];
      if (cf.bars) chips.push(el("span", { class: "pill", text: "Min bars" }));
      const steps = cf.widenSteps || [];
      if (steps.length) chips.push(el("span", { class: "pill", text: `Widens ${steps.join("/")}s` }));
      else if (cf.widenAfterSeconds > 0) chips.push(el("span", { class: "pill", text: `Widens ${cf.widenAfterSeconds}s` }));
      if (cf.allowNeverWiden) chips.push(el("span", { class: "pill", text: "Never-widen OK" }));
      if (cf.maxPairRttMs > 0) chips.push(el("span", { class: "pill", text: `Pair ping ≤ ${cf.maxPairRttMs} ms` }));
      return el("div", { class: "mlpolicy" }, ...chips);
    };
    const hostOf = u => { try { return new URL(u).host; } catch { return u; } };
    // [2026-12-12 server picker] A listed server that is in your list: "Active" when it is the one in use, "Use this server" to switch to it
    // right here (same switch as the Server tab: live, and it waits for a running match to end), or a plain note when it needs an invite code.
    const useCell = s => {
      if (s.active) return el("span", { class: "pill ok", text: "Active" });
      if (s.pending) return el("span", { class: "pill warn", text: "Switches after the match" });
      if (s.locked || !s.savedId) return el("span", { class: "pill", title: s.locked ? "This server is invite-only. Enter its invite code on the Server tab." : "", text: s.locked ? "Invite needed" : "In your list" });
      return el("button", { type: "button", class: "ghost", text: "Use this server", onclick: async e => {
        e.target.disabled = true;
        try {
          const x = await api(`/api/op/servers/${s.savedId}/use`, {});
          banner(x.pending ? `${s.name} is next: it switches when the game or match on this PC ends.` : `Now using ${s.name}. No restart needed; cabs pick it up when they next start.`);
          await draw();
        } catch (err) { banner(err.code === "needs_invite" ? (err.message || "This server needs an invite. Enter it on the Server tab.") : err.message, err.code === "needs_invite" ? "warn" : "bad"); e.target.disabled = false; }
      } });
    };
    const draw = async () => {
      let r;
      try { r = await api("/api/op/servers/master"); } catch (e) { $("#mlmsg").textContent = e.status === 403 ? "Operator only." : e.message; return; }
      // [2026-11-20 F1] several masters: merged list, per-master state, last-known cache when all are down
      const masters = r.masters || (r.url ? [r.url] : []);
      if (document.activeElement !== $("#ml-url")) $("#ml-url").value = masters.join("\n");
      const rows = r.servers || [];
      $("#mltbl").hidden = !masters.length || !rows.length;
      const msg = !masters.length ? "Off." : r.stale ? r.message : !r.ok ? r.message
        : (rows.length ? `${rows.length} server(s) listed${masters.length > 1 ? ` from ${masters.length} master servers` : ""}.` : "No servers are listed on this master right now.") + (r.message ? " " + r.message : "");
      $("#mlmsg").textContent = msg;
      $("#mlmsg").classList.toggle("warn", !!r.stale);
      const st = r.masterStatus || [];
      $("#mlmasters").replaceChildren(...(st.length > 1 ? st.map(m => el("span", { class: "pill " + (m.ok ? "ok" : "bad"), title: m.ok ? `${m.count} server(s)` : m.message,
        text: `${hostOf(m.url)}: ${m.ok ? m.count + " listed" : "not answering"}` })) : []));
      $("#mlrows").replaceChildren(...rows.map(s => el("tr", {},
        el("td", {}, el("b", { text: s.name }), " ", window.exvs2RegionChip?.(s.regionCode), s.verified ? el("span", { class: "pill ok", text: " Verified " }) : null,
          s.sources > 1 ? el("span", { class: "pill", title: "Listed on several master servers", text: ` On ${s.sources} masters ` }) : null,
          el("div", { class: "muted srvaddr", text: s.matchUrl }), s.description ? el("div", { class: "muted", text: s.description }) : null,
          policy(s.connFilter)),
        el("td", {}, s.regionCode ? el("b", { text: s.regionCode }) : null, s.regionCode && s.region ? " · " : null, s.region || (s.regionCode ? null : "—")),
        el("td", { text: `${s.online} online · ${s.searching} searching` }),
        el("td", { text: (s.lms || []).map(l => `${l.name} (${l.maxCabs})`).join(", ") || "—" }),
        el("td", { text: s.version || "—" }),
        el("td", {}, s.inMyList ? useCell(s)
          : el("button", { type: "button", class: "ghost", text: "Add to my list", onclick: async e => {
              e.target.disabled = true;
              try { await api("/api/op/servers/add", { matchUrl: s.matchUrl, label: s.name, region: s.region }); banner(`${s.name} added to your servers.`); setTimeout(() => location.reload(), 600); }
              catch (err) { banner(err.message, "bad"); e.target.disabled = false; }
            } })))));
    };
    $("#mlform").addEventListener("submit", async e => {
      e.preventDefault();
      try {
        const r = await api("/api/op/servers/master", { masters: $("#ml-url").value });
        let note = r.masters?.length ? `Saved ${r.masters.length} master server address(es).` : "Master list turned off.";
        // [2026-11-23] Saving a master (the join action) also adds every listed server to the browser, same as Setup.
        // Not done on the 30s refresh, so a server the operator removed stays removed until they save the list again.
        if (r.masters?.length) {
          try {
            const imp = await api("/api/op/servers/master/import", { activate: "true" });
            const extra = window.masterImportStatus?.(imp, false);
            if (extra) note += " " + extra;
          } catch (impErr) { note += " " + (impErr.message || "Couldn't add the listed servers to your browser."); }
        }
        banner(note);
        await draw();
      }
      catch (err) { banner(err.message, "bad"); }
    });
    await draw();
    setInterval(() => { if (!document.hidden) draw(); }, 30000);
  };
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start); else start();
})();
