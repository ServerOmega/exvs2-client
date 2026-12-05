"use strict";
// [2026-11-21] Multi-cab on one PC: linked cab folders (Game folders), card swapper and Multi-cab IPs (Cabs).
// Uses app.js helpers ($, el, api, banner, busy). Every value is shown with textContent; card values only arrive masked.
(() => {
  const gb = n => n >= 1e9 ? (n / 1e9).toFixed(1) + " GB" : n >= 1e6 ? (n / 1e6).toFixed(1) + " MB" : n >= 1e3 ? (n / 1e3).toFixed(0) + " KB" : n + " B";
  const BADGE = { linked: ["ok", "Linked"], "own copy": ["", "Own copy"], broken: ["bad", "Broken link"], "partly linked": ["warn", "Partly linked"], missing: ["bad", "Folder missing"], "exe missing": ["bad", "Game exe not found"] };
  const badge = b => { const [k, t] = BADGE[b] || ["", b]; return el("span", { class: "pill " + k, text: t }); };
  const opOnly = async (sec, f) => { const n = typeof sec === "string" ? $(sec) : sec; if (!n) return; try { await f(); n.hidden = false; } catch (e) { if (e.status === 403) return; n.hidden = false; banner(e.message, "bad"); } };

  // ---------- Game folders: create linked cab folders ----------
  async function linkedPage() {
    // Works on Game folders (/games) or Cabs > Game folders. Only the first #mc-linked on the
    // document is bound, so two copies of the card never share listeners or clash on ids.
    const root = document.querySelector("#mc-linked"); if (!root || root.dataset.ready) return;
    root.dataset.ready = "1";
    const $s = sel => root.querySelector(sel);
    let last = null;
    const gbLeft = n => n >= 1e9 ? (n / 1e9).toFixed(1) + " GB" : n >= 1e6 ? (n / 1e6).toFixed(1) + " MB" : n >= 1e3 ? (n / 1e3).toFixed(0) + " KB" : n + " B";
    const drawLeftovers = d => {
      const host = $s("#mc-leftovers"); if (!host) return;
      const items = d.leftovers || [];
      if (!items.length) { host.replaceChildren(); host.hidden = true; return; }
      host.hidden = false;
      host.replaceChildren(
        el("div", { class: "impwarn" },
          el("p", {}, el("b", { text: "Half-made cab folders" }),
            ` from a failed create (${items.map(x => x.name).join(", ")}). Your real cab folders were not changed.`)),
        ...items.map(x => el("div", { class: "row" },
          el("span", {}, el("b", { text: x.cabName }), el("span", { class: "muted", text: " · " + x.name + (x.bytes ? " · " + gbLeft(x.bytes) : "") })),
          el("span", { class: "acts actrow" },
            el("button", { type: "button", class: "ghost", text: "Clean up", onclick: e => busy(e.target, async () => {
              if (!confirm(`Delete the half-made folder ${x.name}? Your real cab folders are not touched.`)) return;
              const r = await api("/api/op/linked/cleanup", { folder: x.path }); banner(r.message); await drawStatus();
            }) }),
            el("button", { type: "button", text: "Resume", onclick: e => busy(e.target, async () => {
              const main = $s("#mc-main").value; if (!main) throw new Error("Pick the main folder (the one that really holds data and mods).");
              if (!confirm(`Finish creating ${x.cabName}? The half-made ${x.name} folder is removed first, then the cab is created from the main folder. Your real cab folders are not touched.`)) return;
              const r = await api("/api/op/linked/resume", { main, folder: x.path });
              banner(r.message || `Created ${x.cabName}.`);
              await drawStatus();
              if (r.made) $s("#mc-pv").replaceChildren(el("div", { class: "mc-cab" }, el("h4", { text: "Made" }),
                el("ul", { class: "plain" }, ...r.made.map(m => el("li", {}, el("b", { text: m.name }), ` · ${m.ipSeat} · card `, el("span", { class: "mc-mask", text: m.card })))),
                r.tinyWall ? el("p", { class: "mc-note", text: r.tinyWall }) : null));
            }) }))))
      );
    };
    const drawStatus = async () => {
      const d = await api("/api/op/linked");
      drawLeftovers(d);
      const empty = !d.folders.length;
      const hint = $s("#mc-empty"); if (hint) hint.hidden = !empty;
      const create = $s("#mc-create"); if (create) create.hidden = empty;
      const sel = $s("#mc-main"), keep = sel ? sel.value : "";
      if (sel) {
        sel.replaceChildren(...d.folders.filter(f => f.badge === "own copy").map(f => el("option", { value: f.id, text: f.name })));
        if (keep) sel.value = keep;
      }
      $s("#mc-status").replaceChildren(...(d.folders.length ? d.folders.map(f => el("tr", {},
        el("td", {}, el("b", { text: f.name }), el("br"), el("span", { class: "path trunc muted", title: f.path, text: f.path })),
        el("td", {}, badge(f.badge)),
        el("td", { class: "acts" }, el("span", { class: "actrow" },
          el("button", { type: "button", class: "ghost", text: "Remove",
            onclick: e => busy(e.target, async () => { if (await removeGameFolder(f.id, f.name)) await refreshMissing(); }) }),
          ["linked", "broken", "partly linked"].includes(f.badge) ? el("button", { type: "button", class: "ghost", text: "Undo links",
            onclick: e => busy(e.target, async () => {
              // Separate from Remove: this is the only action that unlinks data/mods, and it needs a confirm.
              const r = await apiConfirm("/api/op/linked/undo", { folder: f.id }); banner(r.message); await drawStatus(); }) }) : null)))) : [el("tr", {}, el("td", { colspan: 3, class: "muted", text: "No game folders yet." }))]));
      bindRemoveMissing($("#rmmissing"), d.folders, refreshMissing);
    };
    const refreshMissing = async () => { await drawStatus(); if (window.exvs2RefreshFolders) await window.exvs2RefreshFolders(); };
    const drawPreview = p => {
      last = p;
      const box = $s("#mc-pv");
      const kids = [];
      for (const x of p.problems) kids.push(el("p", { class: "mc-refuse", text: x }));
      for (const c of p.cabs) {
        const stepRows = c.steps.map(s => el("tr", {}, el("td", {}, el("span", { class: "pill " + (s.kind === "link" ? "ok" : s.kind === "newcard" ? "warn" : s.kind === "moveaside" ? "warn" : ""), text: { link: "Link", copy: "Copy", moveaside: "Move aside", newcard: "New card" }[s.kind] || s.kind })),
          el("td", { text: s.path }), el("td", { text: s.kind === "newcard" ? "random" : gb(s.bytes) }), el("td", { class: "muted", text: s.target ? "→ " + s.target : "" })));
        kids.push(el("div", { class: "mc-cab" },
          el("h4", {}, c.name + " ", c.ok ? el("span", { class: "pill ok", text: "Ready" }) : el("span", { class: "pill bad", text: "Refused" })),
          el("div", { class: "path muted", text: c.path }),
          el("div", { class: "mc-sum" },
            el("span", {}, "Copy ", el("b", { text: gb(c.copyBytes) }), ` (${c.counts.copy} files)`),
            el("span", {}, "Linked ", el("b", { text: gb(c.sharedBytes) }), ` (${c.counts.link} folders)`),
            el("span", {}, "IP ", el("b", { text: c.ip || "none free" })),
            el("span", {}, "Seat ", el("b", { text: c.seat ?? "none free" })),
            el("span", {}, "Card ", el("b", { text: "new random" })), el("span", {}, "Serial ", el("b", { text: "new random" }))),
          ...c.problems.map(x => el("p", { class: "mc-refuse", text: x })),
          ...c.notes.map(x => el("p", { class: "muted", text: x })),
          el("details", {}, el("summary", { text: "Every step" }), el("table", { class: "tbl" }, el("thead", {}, el("tr", {}, el("th", { text: "Step" }), el("th", { text: "Path" }), el("th", { text: "Size" }), el("th", { text: "Points to" }))), el("tbody", {}, ...stepRows)))));
      }
      const saving = p.cabs.reduce((a, c) => a + c.sharedBytes, 0);
      if (p.cabs.length) kids.push(el("p", { class: "mc-sum" }, el("span", {}, "Total to copy ", el("b", { text: gb(p.cabs.reduce((a, c) => a + c.copyBytes, 0)) })), el("span", {}, "Space saved vs full copies ", el("b", { text: gb(saving) }))));
      kids.push(el("div", { class: "row end" },
        el("button", { type: "button", class: "ghost", text: "Cancel", onclick: () => { $s("#mc-pv").replaceChildren(); last = null; } }),
        el("button", { type: "button", disabled: !p.ok, text: p.cabs.length > 1 ? `Create ${p.cabs.length} cabs` : "Create cab", onclick: e => busy(e.target, create) })));
      box.replaceChildren(...kids);
    };
    const create = async () => {
      if (!last?.ok) return;
      const r = await api("/api/op/linked/create", { main: last.main.id, count: last.cabs.length, paths: last.cabs.map(c => c.path) });
      $s("#mc-pv").replaceChildren(el("div", { class: "mc-cab" }, el("h4", { text: "Made" }),
        el("ul", { class: "plain" }, ...r.made.map(m => el("li", {}, el("b", { text: m.name }), ` · ${m.ipSeat} · card `, el("span", { class: "mc-mask", text: m.card })))),
        r.tinyWall ? el("p", { class: "mc-note", text: r.tinyWall }) : null));
      last = null; banner(`Made ${r.made.length} linked cab${r.made.length === 1 ? "" : "s"}.`);
      await drawStatus();
      $s("#mc-pv").append(el("div", { class: "row end" }, el("button", { type: "button", class: "ghost", text: "Show them in the folder list", onclick: () => location.reload() })));
    };
    $s("#mc-preview").addEventListener("click", e => busy(e.target, async () => {
      const main = $s("#mc-main").value; if (!main) throw new Error("Pick the main folder (the one that really holds data and mods).");
      drawPreview(await api("/api/op/linked/preview", { main, count: Number($s("#mc-count").value || 1) }));
    }));
    window.exvs2RefreshLinked = drawStatus;
    await opOnly(root, drawStatus);
  }

  // ---------- Cabs: card swapper ----------
  async function cardsPage() {
    const sec = "#mc-cards"; if (!$(sec)) return;
    let d = null;
    const draw = v => {
      d = v;
      $("#mc-cabcards").replaceChildren(...(d.cabs.length ? d.cabs.map(c => {
        const pick = el("select", { "aria-label": `Card for ${c.name}` }, el("option", { value: "", text: "Pick a card…" }),
          ...d.cards.map(s => el("option", { value: s.id, disabled: s.inCab && s.inCab !== c.name ? true : null, text: `${s.label} (${s.masked})` + (s.inCab ? (s.inCab === c.name ? " · in this cab" : ` · in ${s.inCab}`) : "") })));
        return el("tr", {},
          el("td", {}, el("b", { text: c.name }), c.running ? el("div", {}, el("span", { class: "pill ok", text: "Running" })) : null),
          el("td", {}, c.masked ? el("span", {}, el("span", { class: "mc-mask", text: c.masked }), c.savedLabel ? el("div", { class: "muted", text: c.savedLabel }) : null) : el("span", { class: "muted", text: "No card.ini" })),
          el("td", {}, pick),
          el("td", { class: "acts" }, el("span", { class: "actrow" },
            el("button", { type: "button", text: "Swap", disabled: c.running ? true : null, title: c.running ? "Close this cab first" : "",
              onclick: e => busy(e.target, async () => { if (!pick.value) throw new Error("Pick a card first."); const r = await api("/api/op/cards/swap", { folder: c.id, id: pick.value }); banner(r.message); draw(r.view); }) }),
            c.canUndo ? el("button", { type: "button", class: "ghost", text: `Undo (back to ${c.undoMasked || "previous"})`, disabled: c.running ? true : null,
              onclick: e => busy(e.target, async () => { const r = await api("/api/op/cards/undo", { folder: c.id }); banner(r.message); draw(r.view); }) }) : null)));
      }) : [el("tr", {}, el("td", { colspan: 4, class: "muted", text: "No game folders yet." }))]));
      $("#mc-saved").replaceChildren(...(d.cards.length ? d.cards.map(s => el("tr", {},
        el("td", { text: s.label }), el("td", {}, el("span", { class: "mc-mask", text: s.masked })), el("td", { text: s.inCab || "—" }),
        el("td", { class: "acts" }, el("span", { class: "actrow" },
          el("button", { type: "button", class: "ghost", text: "Rename", onclick: e => busy(e.target, async () => { const n = prompt("Label", s.label); if (n == null) return; draw(await api("/api/op/cards/rename", { id: s.id, label: n })); }) }),
          el("button", { type: "button", class: "ghost", text: "Remove from list", disabled: s.inCab ? true : null, title: s.inCab ? "It's in a cab; swap it out first" : "",
            onclick: e => busy(e.target, async () => { if (!confirm(`Remove ${s.label} (${s.masked}) from this list? Its data on the card server is kept.`)) return; draw(await api("/api/op/cards/remove", { id: s.id })); }) }))))) :
        [el("tr", {}, el("td", { colspan: 4, class: "muted", text: "No saved cards yet. Save a cab's card or add a new random one." }))]));
      const sessHost = $("#mc-sessions");
      if (sessHost) {
        const rows = d.sessions || [];
        sessHost.hidden = rows.length === 0;
        const body = $("#mc-sessionrows");
        if (body) body.replaceChildren(...(rows.length ? rows.map(s => el("tr", {},
          el("td", { text: s.name || ("Card " + s.cardId) }),
          el("td", { class: "acts" }, el("button", { type: "button", text: "Unlock",
            onclick: e => busy(e.target, async () => { const r = await api("/api/op/cards/unlock", { cardId: s.cardId }); banner("Unlocked."); draw(r.view); }) })))) :
          []));
      }
      const fc = $("#mc-fromcab"), keep = fc.value;
      fc.replaceChildren(...d.cabs.filter(c => c.masked).map(c => el("option", { value: c.id, text: c.name })));
      if (keep) fc.value = keep;
    };
    $("#mc-addcur").addEventListener("click", e => busy(e.target, async () => { if (!$("#mc-fromcab").value) throw new Error("No cab with a card."); draw(await api("/api/op/cards/add-current", { folder: $("#mc-fromcab").value })); banner("Saved."); }));
    $("#mc-addrand").addEventListener("click", e => busy(e.target, async () => { draw(await api("/api/op/cards/add-random", { label: $("#mc-newlabel").value.trim() || null })); $("#mc-newlabel").value = ""; banner("New random card saved. Swap it into a cab to use it."); }));
    await opOnly(sec, async () => draw(await api("/api/op/cards/saved")));
  }

  // ---------- Cabs: multi-cab IPs ----------
  async function ipsPage() {
    const sec = "#mc-ips"; if (!$(sec)) return;
    const STATE = { added: ["ok", "Added by the Client"], present: ["", "Already on this PC"], missing: ["warn", "Missing"], bad: ["bad", "Problem"] };
    const draw = d => {
      const on = !!d.status?.on;
      const unsupported = d.windows === false && !d.linux;   // [2026-11-28] Linux has its own On/Off (NetworkManager)
      const single = !!(d.singleCab || d.plan?.singleCab);
      const st = $("#mc-ipstate");
      st.textContent = unsupported ? "Windows only" : single ? "Not needed" : on ? "On" : "Off";
      st.className = "pill " + (single ? "muted" : on ? "ok" : "");
      for (const id of ["#mc-fixskipwrap", "#mc-ipadmin-win", "#mc-ipintro-win", "#mc-ipdlgadmin-win"]) if ($(id)) $(id).hidden = !!d.linux;
      for (const id of ["#mc-ipadmin-linux", "#mc-ipintro-linux", "#mc-ipdlgadmin-linux"]) if ($(id)) $(id).hidden = !d.linux;
      const warn = [];
      if (unsupported) warn.push(el("p", { class: "mc-note", text: d.message }));
      if (d.status?.note) warn.push(el("p", { class: "muted", text: d.status.note }));
      if (on) warn.push(el("p", { class: "muted", text: `On since ${new Date(d.status.since).toLocaleString()} on ${d.status.adapter}. Added: ${d.status.added.join(", ") || "none"}` + (d.status.skipFixed.length ? `. SkipAsSource set on ${d.status.skipFixed.join(", ")}` : "") + (d.status.dhcpConverted ? ". DHCP was switched to a fixed address (experimental)." : ".") }));
      const plan = d.plan;
      if (d.autoFix) warn.push(el("p", { class: "mc-note", text: d.autoFix }));   // [2026-12-04] the Client gave a cab its own address
      for (const p of plan?.problems || []) warn.push(el("p", { class: "mc-refuse", text: p }));
      for (const n of plan?.notes || []) warn.push(el("p", { class: "mc-note", text: n }));
      $("#mc-ipwarn").replaceChildren(...warn);
      const rows = plan?.rows || (d.needs || []).map(n => ({ folder: n.folder, ip: n.ip, seat: n.seat, role: n.role, state: "", note: "" }));
      $("#mc-iprows").replaceChildren(...(rows.length ? rows.map(r => { const [k, t] = STATE[r.state] || ["", r.state || "—"]; return el("tr", {},
        el("td", {}, r.folder, r.role === "lm" ? el("span", { class: "muted", text: " (LM)" }) : null), el("td", { class: "mc-mask", text: r.ip }), el("td", { text: r.seat ?? "—" }),
        el("td", {}, r.state ? el("span", { class: "pill " + k, title: r.note, text: t }) : "—", r.note ? el("div", { class: "muted", text: r.note }) : null)); }) :
        [el("tr", {}, el("td", { colspan: 4, class: "muted", text: "No cab IPs in the game folders yet." }))]));
      $("#mc-dhcpwrap").hidden = single || !plan?.dhcp;
      for (const id of ["#mc-fixskipwrap", "#mc-ipadmin-win", "#mc-ipadmin-linux"]) if ($(id) && single) $(id).hidden = true;
      $("#mc-ipon").hidden = single || unsupported;
      $("#mc-ipoff").hidden = single || unsupported;
      $("#mc-ipon").disabled = single || unsupported || on || !(plan && (plan.toAdd.length || ($("#mc-fixskip").checked && plan.skipFixCandidates.length)) && (!plan.problems.length || (plan.dhcp && $("#mc-dhcp").checked)));
      $("#mc-ipoff").disabled = single || unsupported || !on;
    };
    let cur = null;
    const load = async () => { cur = await api("/api/op/netip"); draw(cur); };
    $("#mc-fixskip").addEventListener("change", () => cur && draw(cur));
    $("#mc-dhcp").addEventListener("change", () => cur && draw(cur));
    const confirmIp = (title, okLabel, extra) => new Promise(resolve => {
      const dlg = $("#mc-ipdlg");
      $("#mc-ipdlgtitle").textContent = title;
      const what = $("#mc-ipdlgwhat");
      what.textContent = extra || "";
      what.hidden = !extra;
      const ok = $("#mc-ipdlgok");
      ok.textContent = okLabel;
      ok.className = /off/i.test(okLabel) ? "danger" : "";
      let settled = false;
      const finish = v => { if (settled) return; settled = true; dlg.close(); resolve(v); };
      ok.onclick = () => finish(true);
      $("#mc-ipdlgcancel").onclick = () => finish(false);
      dlg.onclose = () => finish(false);
      dlg.showModal();
    });
    const showIpResult = r => {
      const msg = (r.cancelled ? (r.message || "Admin permission was declined; no IPs were changed.") : r.message) + (r.command ? "  " + r.command : "");
      $("#mc-ipmsg").textContent = msg;
      banner(msg, r.ok ? "" : "warn");
    };
    $("#mc-iprefresh").addEventListener("click", e => busy(e.target, load));
    $("#mc-ipon").addEventListener("click", e => busy(e.target, async () => {
      const extra = $("#mc-dhcp").checked ? "Experimental: the network drops for a few seconds while the adapter switches to a fixed address." : "";
      if (!await confirmIp("Turn Multi-cab IPs on", "Turn on", extra)) return;
      $("#mc-ipmsg").textContent = cur?.linux ? "Setting up the addresses…" : "Waiting for the Windows admin prompt…";
      const r = await api("/api/op/netip/on", { fixSkip: $("#mc-fixskip").checked, convertDhcp: $("#mc-dhcp").checked });
      showIpResult(r); await load(); }));
    $("#mc-ipoff").addEventListener("click", e => busy(e.target, async () => {
      if (!await confirmIp("Turn Multi-cab IPs off", "Turn off")) return;
      $("#mc-ipmsg").textContent = cur?.linux ? "Removing the addresses…" : "Waiting for the Windows admin prompt…";
      const r = await api("/api/op/netip/off", {}); showIpResult(r); await load(); }));
    await opOnly(sec, load);
  }

  const start = () => { const p = document.body.dataset.page; if (document.querySelector("#mc-linked")) linkedPage(); if (p === "cabs") { cardsPage(); ipsPage(); } };
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start); else start();
})();
