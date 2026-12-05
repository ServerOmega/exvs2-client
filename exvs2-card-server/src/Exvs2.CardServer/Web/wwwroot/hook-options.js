"use strict";
// [2026-12-03] Shared hook options for Setup step 6 and Settings › Hook. Writes every cab's xinput-hook.ini
// (backed up first). A running cab is never closed; it uses the new values the next time it starts.
(() => {
  const word = (opt, v) => {
    const i = (opt.options || []).indexOf(v);
    return i >= 0 && opt.optionLabels && opt.optionLabels[i] ? opt.optionLabels[i] : v;
  };
  const valOf = (data, key) => (data.values || []).find(v => v.key === key);
  const mount = (host, msgEl) => {
    if (!host) return;
    const status = (text, kind) => {
      if (!msgEl) return;
      msgEl.textContent = text || "";
      msgEl.className = "stepmsg" + (kind ? " " + kind : "");
    };
    const draw = data => {
      const groups = data.groups || [];
      const catalog = data.catalog || [];
      const send = (key, value, ctl, undo) => busy(ctl, async () => {
        try {
          const r = await api("/api/op/hook-options", { key, value: String(value ?? "") });
          status(r.message || "", r.ok ? "" : "warn");
          if (r.view) draw(r.view);
          else await load();
        } catch (e) {
          if (undo) undo();
          throw e;
        }
      });
      const control = opt => {
        const st = valOf(data, opt.key) || { value: opt.default, mixed: false };
        const locked = !!opt.locked || (data.netcodeLocked !== false && opt.locked);
        if (opt.kind === "onoff") {
          const box = el("input", { type: "checkbox", checked: !st.mixed && st.value !== "0" && st.value !== "false" && st.value !== "off" && st.value !== "no" });
          if (st.mixed) box.indeterminate = true;
          if (locked) { box.disabled = true; box.checked = true; }
          else box.addEventListener("change", () => send(opt.key, box.checked ? "1" : "0", box, () => { box.checked = !box.checked; }));
          return box;
        }
        if (opt.kind === "choice" && Array.isArray(opt.options)) {
          const cur = st.mixed ? "" : (st.value || opt.default || "");
          const sel = el("select", { class: "hookval", disabled: !!locked },
            st.mixed ? el("option", { value: "", selected: true, disabled: true, text: "Mixed" }) : null,
            ...opt.options.map(o => el("option", { value: o, selected: o === cur, text: word(opt, o) })));
          if (!locked) sel.addEventListener("change", () => send(opt.key, sel.value, sel, () => { sel.value = cur; }));
          return sel;
        }
        const box = el("input", { type: opt.kind === "int" ? "number" : "text", class: "hookval", value: st.mixed ? "" : (st.value ?? opt.default ?? ""), placeholder: st.mixed ? "Mixed" : "", disabled: !!locked });
        if (!locked) box.addEventListener("change", () => send(opt.key, box.value, box, () => { box.value = st.mixed ? "" : (st.value ?? opt.default ?? ""); }));
        return box;
      };
      const row = opt => {
        const st = valOf(data, opt.key);
        const locked = !!opt.locked;
        const defOn = opt.kind === "onoff" && opt.default !== "0";
        const title = el("span", { class: "hookopt-text" },
          el("span", { class: "hookopt-head" }, el("b", { text: opt.label }),
            locked ? el("span", { class: "pill", text: "Always on" }) : el("span", { class: "pill", text: "Default: " + (opt.kind === "onoff" ? (defOn ? "on" : "off") : (opt.default === "" ? "blank" : word(opt, opt.default))) })),
          el("span", { class: "hookopt-desc", text: opt.note }),
          locked && opt.lockedNote ? el("small", { class: "muted", text: opt.lockedNote }) : null,
          st && st.mixed ? el("small", { class: "muted", text: "Cabs currently differ; this change applies to every cab." }) : null);
        return el("label", { class: "hookopt" + (locked ? " hookopt-locked" : "") + (opt.parent ? " hookopt-child" : "") }, title, control(opt));
      };
      const sections = groups.map(g => {
        const opts = catalog.filter(o => o.group === g.id);
        if (!opts.length) return null;
        const parents = opts.filter(o => !o.parent);
        const body = [];
        for (const p of parents) {
          body.push(row(p));
          const children = opts.filter(o => o.parent === p.key);
          if (children.length) body.push(el("div", { class: "hookopt-kids" }, ...children.map(row)));
        }
        return el("section", { class: "hookgrp", "data-group": g.id },
          el("h3", { text: g.title }),
          g.note ? el("p", { class: "hint", text: g.note }) : null,
          ...body);
      }).filter(Boolean);
      host.replaceChildren(...sections);
      status(data.summary || "", data.anyRunning ? "warn" : "");
    };
    const load = async () => {
      try { draw(await api("/api/op/hook-options")); }
      catch (err) { status(err.message || String(err), "warn"); }
    };
    load();
    host._reloadHookOptions = load;
    return load;
  };

  window.mountHookOptions = (host, msgEl) => {
    const elHost = typeof host === "string" ? document.querySelector(host) : host;
    const elMsg = typeof msgEl === "string" ? document.querySelector(msgEl) : msgEl;
    return mount(elHost, elMsg);
  };
})();
