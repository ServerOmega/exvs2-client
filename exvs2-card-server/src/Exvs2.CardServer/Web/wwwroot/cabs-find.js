"use strict";
// [2026-12-13] Landing for Settings search results that point into the Cabs page: /cabs?section=<tab>&find=<setting name>.
// Opens the named part of the page (window.exvs2ShowCabTab), finds the setting by its name in the page or in the cab's
// settings window, opens any closed group around it, scrolls to it and flashes it. Nothing is changed, and nothing happens
// without ?find or ?section. The cab and its settings tab come from the same link (?cab=<id>&tab=<tab>), which the Cabs page already handles.
(() => {
  if (document.body?.dataset.page !== "cabs") return;
  const q = new URLSearchParams(location.search);
  const find = (q.get("find") || "").trim(), section = (q.get("section") || "").trim();
  if (!find && !section) return;
  const fold = s => String(s || "").normalize("NFKC").toLowerCase().replace(/\s+/g, " ").trim();
  const I18N = window.exvs2I18n;
  const want = [...new Set([fold(find), fold(I18N && I18N.tr ? I18N.tr(find) : find)])].filter(Boolean);
  const SECTIONS = ["cards", "seatmap", "arrange", "advanced"];
  let shown = false, tries = 0;
  const visible = n => !n.closest("[hidden]") && !n.closest(".ss-hide");
  const labelText = n => {
    const c = n.cloneNode(true);
    c.querySelectorAll("input,select,textarea,option,small,.muted").forEach(x => x.remove());
    return fold(c.textContent);
  };
  function look() {
    if (section && !shown && SECTIONS.includes(section) && typeof window.exvs2ShowCabTab === "function") { shown = true; window.exvs2ShowCabTab(section); }
    if (!want.length) return true;
    const roots = [...document.querySelectorAll("dialog[open]"), document.querySelector("main")].filter(Boolean);
    for (const root of roots) {
      const hit = [...root.querySelectorAll("label,h2,h3,h4,summary,legend,button,a")].find(n => {
        const t = labelText(n);
        return t && want.some(w => t === w || t.startsWith(w + " ") || t.includes(w)) && (n.closest("dialog[open]") || visible(n));
      });
      if (!hit) continue;
      for (let e = hit.parentElement; e; e = e.parentElement) if (e.matches && e.matches("details") && !e.open) e.open = true;
      const pane = hit.closest(".folder-pane[hidden]");
      if (pane) { const b = document.querySelector('.folder-tabs [data-ftab="' + pane.dataset.ftab + '"]'); if (b) b.click(); }
      hit.scrollIntoView({ block: "center" });
      hit.classList.remove("ss-flash"); void hit.offsetWidth; hit.classList.add("ss-flash");
      setTimeout(() => hit.classList.remove("ss-flash"), 2600);
      return true;
    }
    return false;
  }
  // The cab's window opens a moment after the page loads: look again for a few seconds.
  const timer = setInterval(() => { if (look() || ++tries > 40) clearInterval(timer); }, 300);
})();
