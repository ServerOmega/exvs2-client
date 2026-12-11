"use strict";
// [2026-12-10] "Show access code" on Cabs > Cards in cabs (cab cards and saved cards). Asks first, then shows the full
// code with Copy and Hide. The code lives only in this dialog while it is open: it is cleared on close and never stored.
// The Client only answers this on the PC that runs it.
(() => {
  let dlg = null, codeEl = null, ask = null, shown = null, msg = null, pending = null;
  const clear = () => { if (codeEl) codeEl.textContent = ""; if (msg) msg.textContent = ""; pending = null; if (shown) shown.hidden = true; if (ask) ask.hidden = false; };
  const build = () => {
    if (dlg) return;
    dlg = document.createElement("dialog");
    dlg.id = "cardreveal";
    dlg.setAttribute("aria-labelledby", "cardreveal-title");
    const title = el("h2", { id: "cardreveal-title", text: "Show access code" });
    ask = el("div", {},
      el("p", { text: "Anyone who has this code can sign in as you. Show it?" }),
      el("div", { class: "row end" },
        el("button", { type: "button", class: "ghost", text: "Cancel", onclick: () => dlg.close() }),
        el("button", { type: "button", text: "Show", onclick: e => busy(e.target, show) })));
    codeEl = el("code", { class: "cardreveal-code", translate: "no" });
    msg = el("p", { class: "hint", role: "status" });
    shown = el("div", { hidden: true },
      el("p", { class: "cardreveal-row" }, codeEl,
        el("button", { type: "button", text: "Copy", onclick: async () => {
          try { await navigator.clipboard.writeText(codeEl.textContent); msg.textContent = "Copied."; }
          catch { msg.textContent = "Couldn't copy here; select it and copy by hand."; }
        } })),
      msg,
      el("div", { class: "row end" }, el("button", { type: "button", text: "Hide", onclick: () => dlg.close() })));
    dlg.append(title, ask, shown);
    dlg.addEventListener("close", clear);
    dlg.addEventListener("cancel", clear);
    window.addEventListener("pagehide", () => { if (dlg.open) dlg.close(); clear(); });
    document.body.append(dlg);
  };
  const show = async () => {
    const p = pending; if (!p) return;
    const r = await api("/api/op/cards/access-code", { kind: p.kind, id: p.id });
    if (!dlg.open) return;   // closed while waiting: don't show it
    codeEl.textContent = String(r.accessCode || "");
    ask.hidden = true; shown.hidden = false;
  };
  // kind: "cab" (id = cab folder id) or "saved" (id = saved card id)
  window.exvs2ShowAccessCode = (kind, id) => {
    if (typeof el !== "function" || typeof api !== "function") return;
    build(); clear();
    pending = { kind, id };
    dlg.showModal();
  };
  window.exvs2AccessCodeButton = (kind, id, label) =>
    el("button", { type: "button", class: "ghost", text: "Show access code", "aria-label": label ? "Show access code for " + label : "Show access code",
      onclick: e => { e.preventDefault(); window.exvs2ShowAccessCode(kind, id); } });
})();
