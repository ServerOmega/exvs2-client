"use strict";
// [2026-11-19] Servers page: optional master list (GET/POST /api/op/servers/master). Uses app.js helpers ($, el, api, banner).
(() => {
  const start = async () => {
    if (!document.getElementById("mlsec")) return;
    let settingsDirty = false;
    $("#mlform").addEventListener("input", () => { settingsDirty = true; });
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
    const draw = async () => {
      let r;
      try { r = await api("/api/op/servers/master"); } catch (e) { $("#mlmsg").textContent = e.status === 403 ? "Operator only." : e.message; return; }
      // [2026-11-20 F1] several masters: merged list, per-master state, last-known cache when all are down
      const masters = r.masters || (r.url ? [r.url] : []);
      if (!settingsDirty && $("#ml-enabled")) $("#ml-enabled").checked = !!r.discoveryEnabled;
      if (!settingsDirty && document.activeElement !== $("#ml-url")) $("#ml-url").value = masters.join("\n");
      const rows = r.servers || [];
      $("#mltbl").hidden = !masters.length || !rows.length;
      const msg = !r.discoveryEnabled ? (r.message || "Automatic discovery is disabled. Your saved servers remain available.") : !masters.length ? "No master configured." : r.stale ? r.message : !r.ok ? r.message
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
        el("td", { text: (s.lms || []).map(l => `${l.name} (${l.maxCabs})`).join(", ") || "—" }),
        el("td", { text: s.version || "—" }),
        el("td", {}, s.inMyList ? el("span", { class: "pill ok", text: "Saved" })
          : el("button", { type: "button", class: "ghost", text: "Save (optional)", onclick: async e => {
              e.target.disabled = true;
              try {
                const catalog = await api("/api/op/servers");
                const row = (catalog.servers || []).find(x => x.matchUrl === s.matchUrl);
                if (!row) throw new Error("This server is no longer in the discovered catalog.");
                await api(`/api/op/servers/${row.id}/save`, {});
                banner(`${s.name} saved. It was already available through automatic discovery.`); setTimeout(() => location.reload(), 600);
              }
              catch (err) { banner(err.message, "bad"); e.target.disabled = false; }
            } })))));
    };
    $("#mlform").addEventListener("submit", async e => {
      e.preventDefault();
      try {
        await api("/api/op/servers/master", { masters: $("#ml-url").value, discoveryEnabled: $("#ml-enabled")?.checked ? "true" : "false" });
        settingsDirty = false;
        const note = "Discovery settings saved. Your active matchmaker and saved servers were not changed.";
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
