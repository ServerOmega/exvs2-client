"use strict";
// [2026-11-27] Cabs › Arrange windows: tiles the cab game windows (cabs 1-4) on one monitor. Uses app.js helpers
// ($, el, api, banner, busy). The server moves each window once per press (no loops); this page only reads the plan,
// saves the per-PC settings and asks for one arrange. Cab names are shown as they are (translate="no").
(() => {
  const LAYOUTS = [["auto", "Auto (1 full, 2 side by side, 3–4 in a 2×2 grid)"], ["row", "1×4 (one row)"], ["column", "4×1 (one column)"], ["spread", "Spread across monitors (one cab per screen)"]];
  const STATE = { window: ["ok", "Window found"], "no-window": ["", "No window yet"], minimized: ["warn", "Minimized"], maximized: ["warn", "Maximized"], fullscreen: ["warn", "Full screen"], "not-responding": ["warn", "Not responding"], preview: ["", "Preview"] };
  const ITEM = { moved: "ok", "in-place": "ok", skipped: "warn", "not-responding": "warn", pending: "warn", failed: "bad" };

  function monitorLabel(m) {
    const size = `${m.bounds.w}×${m.bounds.h}`;
    return m.primary ? `Display ${m.number} (primary) · ${size} · ${m.scalePercent}%` : `Display ${m.number} · ${size} · ${m.scalePercent}%`;
  }

  function preview(plan) {
    const b = plan.bounds;   // the chosen monitor, or (Spread) every monitor together
    const pct = (v, total) => (total > 0 ? (v / total) * 100 : 0).toFixed(3) + "%";
    // positions go through element.style (CSSOM), which the page's style-src 'self' policy allows
    const place = (e, r) => { e.style.left = pct(r.x - b.x, b.w); e.style.top = pct(r.y - b.y, b.h); e.style.width = pct(r.w, b.w); e.style.height = pct(r.h, b.h); return e; };
    const screen = el("div", { class: "arr-screen", role: "img", "aria-label": "Layout preview" });
    screen.style.aspectRatio = `${Math.max(1, b.w)} / ${Math.max(1, b.h)}`;
    // each monitor, its work area (taskbar left out) as a faint frame, then one tile per cab
    const many = (plan.screens || []).length > 1;
    for (const m of plan.screens || []) {
      screen.append(place(el("div", { class: "arr-mon" }, many ? el("small", { class: "arr-monlabel", text: `Display ${m.number}` }) : null), m.bounds));
      screen.append(place(el("div", { class: "arr-work" }), m.work));
    }
    for (const t of plan.tiles) {
      const [cls, word] = STATE[t.state] || ["", t.state];
      screen.append(place(el("div", { class: "arr-tile " + (t.state === "preview" ? "ghost" : cls) },
        el("b", { text: String(t.slot) }), el("span", { class: "arr-name", translate: "no", text: t.name }), el("small", { text: word })), t.rect));
    }
    return screen;
  }

  function report(r) {
    if (!r) return null;
    return el("div", { class: "arr-report" },
      el("p", {}, el("b", { text: "Last arrange:" }), " ", el("span", { text: new Date(r.at).toLocaleTimeString() }), " · ", el("span", { text: r.message })),
      r.items && r.items.length ? el("ul", { class: "plain" }, ...r.items.map(x => el("li", {},
        x.slot ? el("span", { class: "pill " + (ITEM[x.state] || ""), text: `Cab ${x.slot}` }) : null, " ",
        x.name ? el("b", { translate: "no", text: x.name }) : null, x.name ? " " : null, el("span", { text: x.message })))) : null);
  }

  async function mount() {
    const root = document.getElementById("arrangecard");
    if (!root || root.dataset.ready) return;
    root.dataset.ready = "1";
    const body = root.querySelector(".arr-body");
    let plan = null, last = "";
    const save = async (patch, ctl) => busy(ctl, async () => {
      await api("/api/op/cabs/arrange/settings", patch);
      banner("Saved.");
      await load();
    });

    function draw(p) {
      const s = p.settings;
      const key = JSON.stringify([p.tiles, p.monitors, p.screens, s, p.last && p.last.at, p.waiting, p.unsupported]);
      if (key === last) return;   // nothing changed: keep focus and the open dropdowns
      last = key;
      const layout = el("select", { id: "arr-layout" }, ...LAYOUTS.map(([v, t]) => el("option", { value: v, selected: s.layout === v, text: t })));
      layout.addEventListener("change", () => save({ layout: layout.value }, layout));
      const mon = el("select", { id: "arr-monitor" }, el("option", { value: "primary", selected: s.monitor === "primary", text: "Primary monitor" }),
        ...p.monitors.map(m => el("option", { value: m.id, selected: s.monitor === m.id, text: monitorLabel(m) })));
      mon.addEventListener("change", () => save({ monitor: mon.value }, mon));
      const shown = s.layout === "spread";
      const monOptions = (first, firstText, cur) => [el("option", { value: first, selected: !cur || cur === first, text: firstText }),
        ...p.monitors.map(m => el("option", { value: m.id, selected: cur === m.id, text: monitorLabel(m) }))];
      const map = [1, 2, 3, 4].map(i => el("select", { id: `arr-spread-${i}` }, ...monOptions("auto", "Auto (next screen)", (s.spreadMap || [])[i - 1])));
      map.forEach(sel => sel.addEventListener("change", () => save({ spreadMap: map.map(x => x.value) }, sel)));
      const fallback = el("select", { id: "arr-fallback" }, ...monOptions("last", "Last screen", s.spreadFallback));
      fallback.addEventListener("change", () => save({ spreadFallback: fallback.value }, fallback));
      const spreadBox = shown ? el("div", { class: "arr-spread" },
        el("p", { class: "hint", text: "One cab per monitor: primary first, then left to right. When there are more cabs than monitors, the extra cabs share the fallback monitor in a grid." }),
        ...map.map((sel, i) => el("label", {}, el("span", { text: `Cab ${i + 1} monitor` }), sel)),
        el("label", {}, el("span", { text: "Extra cabs go to" }), fallback)) : null;
      const gap = el("input", { type: "number", id: "arr-gap", min: "0", max: "64", value: String(s.gap) });
      gap.addEventListener("change", () => save({ gap: Number(gap.value) || 0 }, gap));
      const box = (id, on, label, field) => {
        const b = el("input", { type: "checkbox", id, checked: !!on });
        b.addEventListener("change", () => save({ [field]: b.checked }, b));
        return el("label", { class: "check" }, b, " ", label);
      };
      const wait = el("input", { type: "number", id: "arr-wait", min: "10", max: "300", value: String(s.waitSeconds) });
      wait.addEventListener("change", () => save({ waitSeconds: Number(wait.value) || 90 }, wait));
      const now = el("button", { type: "button", id: "arr-now", text: "Arrange now", disabled: !!p.unsupported });
      now.addEventListener("click", () => busy(now, async () => {
        const r = await api("/api/op/cabs/arrange/now", {});
        // [2026-11-30] a refused press (busy or just arranged) and a cab that isn't responding show as a warning, not silence
        const items = r.report.items || [];
        banner(r.report.message, items.some(x => x.state === "failed") ? "bad" : r.report.refused || items.some(x => ITEM[x.state] === "warn") ? "warn" : "");
        draw(r.plan);
      }));
      body.replaceChildren(
        p.unsupported ? el("p", { class: "banner warn", text: p.unsupported }) : null,
        p.note ? el("p", { class: "hint", text: p.note }) : null,
        el("div", { class: "arr-wrap" },
          el("div", { class: "arr-left" },
            preview(p),
            p.preview ? el("p", { class: "hint", text: "Preview with your game folders (no cabs running)." }) : null,
            p.monitorMissing ? el("p", { class: "hint", text: shown ? "A saved monitor isn't connected; its cab takes the next free monitor." : "The saved monitor isn't connected; the primary monitor is used." }) : null,
            p.notTiled ? el("p", { class: "hint", text: `${p.running} cabs running; only cabs 1–4 are tiled.` }) : null,
            p.waiting ? el("p", { class: "hint", text: "Waiting for the cab windows to settle before arranging…" }) : null),
          el("div", { class: "arr-right" },
            el("label", {}, el("span", { text: "Layout" }), layout),
            shown ? spreadBox : el("label", {}, el("span", { text: "Monitor" }), mon),
            el("label", {}, el("span", { text: "Gap between windows (px)" }), gap),
            box("arr-aspect", s.keepAspect, "Keep the game picture 16:9 (even margins around the grid)", "keepAspect"),
            box("arr-auto", s.autoArrange, "Arrange by itself after cabs start", "autoArrange"),
            el("p", { class: "hint", text: "Off by default. Waits until the Client has started every cab and each window has stopped changing, then arranges once." }),
            el("label", {}, el("span", { text: "Wait for cab windows (seconds)" }), wait),
            box("arr-borderless", s.borderless, "Hide window frames (borderless)", "borderless"),
            el("p", { class: "hint", text: "On by default: no title bar or frame, just the game picture. Only the window's frame style changes; turning this off puts the frames back at the next Arrange now." }),
            p.gamescope ? box("arr-gsize", s.gamescopeTileSize, "Open gamescope cabs at their tile's size", "gamescopeTileSize") : "",
            !p.gamescope ? "" : el("p", { class: "hint", text: "On by default (Linux): a cab started through gamescope opens borderless at its tile's size in this layout (gamescope -W/-H), so arranging only moves it. Sizes set in the cab's gamescope settings, and full screen, are kept. Applies from the next cab start." }),
            el("div", { class: "row end" }, now))),
        el("p", { class: "hint", text: "Each window is moved once per press, and presses closer than 3 seconds apart are ignored, so the graphics driver never sees a burst of resizes. Avoid arranging during a match." }),
        report(p.last));
    }

    async function load() {
      try { plan = await api("/api/op/cabs/arrange"); draw(plan); }
      catch (e) { if (e.status === 403) { body.replaceChildren(el("p", { class: "muted", text: "Operator only." })); return; } body.replaceChildren(el("p", { class: "banner bad", text: e.message })); }
    }
    await load();
    // read-only refresh while this tab is open (the plan only lists windows; it never moves them)
    setInterval(() => { if (!root.hidden && document.visibilityState === "visible") load(); }, 5000);
  }

  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", () => mount().catch(e => banner(e.message, "bad")));
  else mount().catch(e => banner(e.message, "bad"));
})();
