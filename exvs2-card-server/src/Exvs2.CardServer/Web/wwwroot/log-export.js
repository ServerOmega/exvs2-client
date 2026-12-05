"use strict";
// [2026-11-29] Settings › Export logs: preview the zip, then download it or save it to Downloads.
(() => {
  if (document.body?.dataset.page !== "settings") return;
  const range = $("#exrange"), render = $("#exrender"), cap = $("#excap"), ips = $("#exips");
  if (!range) return;
  const tr = (k, ...a) => (typeof window.t === "function" ? window.t(k, ...a) : k);

  const opts = () => ({
    range: range.value || "session",
    includeRender: !!(render && render.checked),
    redactIps: !ips || ips.checked,
    maxMb: cap && cap.value !== "" ? Number(cap.value) : 50,
  });

  const bytes = n => {
    n = Number(n) || 0;
    if (n < 1024) return n + " B";
    if (n < 1024 * 1024) return (n / 1024).toFixed(n < 10 * 1024 ? 1 : 0) + " KB";
    return (n / (1024 * 1024)).toFixed(n < 10 * 1024 * 1024 ? 1 : 0) + " MB";
  };

  const say = (id, text, warn) => {
    const n = $(id); if (!n) return;
    n.hidden = !text;
    n.textContent = text || "";
    n.classList.toggle("warn", !!warn);
  };

  const fileNameOf = (r) => {
    const d = r.headers.get("Content-Disposition") || "";
    const m = /filename\*?=(?:UTF-8''|")?([^\";]+)/i.exec(d);
    return m ? decodeURIComponent(m[1].replace(/"/g, "").trim()) : "exvs2-logs.zip";
  };

  async function preview() {
    const o = opts();
    const q = new URLSearchParams({
      range: o.range,
      includeRender: String(o.includeRender),
      redactIps: String(o.redactIps),
      maxMb: String(Number.isFinite(o.maxMb) ? o.maxMb : 50),
    });
    const d = await api("/api/op/logs/export/preview?" + q.toString());
    const files = d.files || [];
    const inc = files.filter(f => f.included);
    const box = $("#expreviewbox"), tbl = $("#exprevtbl") && $("#exprevtbl").tBodies[0];
    if (tbl) {
      tbl.replaceChildren();
      for (const f of files) {
        const why = { "render logs off": "app.render_logs_off", "outside time range": "app.outside_time_range", "over size cap": "app.over_size_cap" }[f.skipReason];
        const st = f.included ? tr("app.included") : (f.skipReason ? tr("app.skipped") + " (" + tr(why || f.skipReason) + ")" : tr("app.skipped"));
        tbl.append(el("tr", { class: f.included ? "" : "skip" },
          el("td", { text: f.path }),
          el("td", { text: bytes(f.size) }),
          el("td", { text: st })));
      }
    }
    if (box) box.hidden = files.length === 0;
    const total = d.totalBytes != null ? d.totalBytes : inc.reduce((a, f) => a + (f.size || 0), 0);
    say("#exprevmsg", files.length === 0 ? tr("app.nothing_to_export") : (inc.length === 1 ? tr("app.export_preview_one", bytes(total)) : tr("app.export_preview_many", inc.length, bytes(total))));
    return d;
  }

  async function downloadZip() {
    say("#exmsg", "");
    const r = await fetch("/api/op/logs/export", {
      method: "POST",
      headers: { "X-Requested-With": "exvs2", "X-CSRF-Token": csrfToken(), "Content-Type": "application/json" },
      credentials: "same-origin",
      body: JSON.stringify({ ...opts(), destination: "download" }),
    });
    if (!r.ok) {
      let j = null; try { j = await r.json(); } catch { }
      throw new Error((j && (j.message || j.error)) || ("Request failed (" + r.status + ")."));
    }
    const type = (r.headers.get("Content-Type") || "").toLowerCase();
    if (type.includes("application/json")) {
      const j = await r.json();
      say("#exmsg", j.path ? tr("app.saved_to_x", j.path) : (j.message || tr("app.saved_to_downloads")));
      return;
    }
    const blob = await r.blob();
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = fileNameOf(r);
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 2000);
    say("#exmsg", tr("app.downloaded_x_x", a.download, bytes(blob.size)));
  }

  async function saveDownloads() {
    say("#exmsg", "");
    const j = await api("/api/op/logs/export", { ...opts(), destination: "downloads" });
    say("#exmsg", j.path ? tr("app.saved_to_x", j.path) : tr("app.saved_to_downloads"));
  }

  const bind = (id, fn) => {
    const n = $(id); if (!n || n.dataset.bound) return;
    n.dataset.bound = "1";
    n.addEventListener("click", ev => busy(ev.currentTarget, async () => {
      try { await fn(); } catch (e) { say("#exmsg", e.message || String(e), true); }
    }));
  };
  bind("#expreview", preview);
  bind("#exdownload", downloadZip);
  bind("#exsave", saveDownloads);

  let timer = 0;
  const refresh = () => { clearTimeout(timer); timer = setTimeout(() => preview().catch(e => say("#exprevmsg", e.message || String(e), true)), 200); };
  for (const n of [range, render, cap, ips]) {
    if (!n) continue;
    n.addEventListener("change", refresh);
    n.addEventListener("input", refresh);
  }
  // First preview once this tab is visible (or immediately if already on it).
  const start = () => { if (!$("#exportsec") || $("#exportsec").hidden) return; preview().catch(e => say("#exprevmsg", e.message || String(e), true)); };
  if (!$("#exportsec") || !$("#exportsec").hidden) start();
  const mo = new MutationObserver(start);
  if ($("#exportsec")) mo.observe($("#exportsec"), { attributes: true, attributeFilter: ["hidden"] });
})();
