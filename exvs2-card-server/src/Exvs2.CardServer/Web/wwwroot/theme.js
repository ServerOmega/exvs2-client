// [2026-11-19] item 31: loaded (not deferred) in <head> so the saved theme applies before first paint.
// "system" (the default) leaves <html> without data-theme, so CSS follows prefers-color-scheme and switches live.
// [2026-11-23] Looks ("skins"): <html data-skin="vsm|fed|zeon|hud|frame|neo">, styled by skins.css. VS Mobile (vsm) is
// the default and the only look that follows Light / Dark / System; the Gundam looks have fixed colors, so they pin
// data-theme to their own base (Federation light, the rest dark) and every light/dark rule in the other stylesheets
// still matches. The look is this browser's pick (localStorage "exvs2.skin"), else the Client's default from Settings
// (GET /api/ui-skin, cached in "exvs2.skin.server" so the next page paints with it), else VS Mobile.
(function () {
  var KEY = "exvs2.theme", SKIN = "exvs2.skin", SKIN_SRV = "exvs2.skin.server";
  var SKINS = ["vsm", "fed", "zeon", "hud", "frame", "neo"];
  var BASE = { fed: "light", zeon: "dark", hud: "dark", frame: "dark", neo: "dark" };
  function ls(k, v) { try { if (v === undefined) return localStorage.getItem(k); if (v === null) localStorage.removeItem(k); else localStorage.setItem(k, v); } catch (e) { } return null; }
  function known(s) { return SKINS.indexOf(s) >= 0 ? s : null; }
  function get() { var v = ls(KEY); return v === "dark" || v === "light" ? v : "system"; }
  function skin() { return known(ls(SKIN)) || known(ls(SKIN_SRV)) || "vsm"; }
  function apply() {
    var root = document.documentElement, s = skin(), v = BASE[s] || get();
    root.setAttribute("data-skin", s);
    if (v === "dark" || v === "light") root.setAttribute("data-theme", v); else root.removeAttribute("data-theme");
    try { window.dispatchEvent(new CustomEvent("exvs2:skin", { detail: { skin: s, mode: get() } })); } catch (e) { }
  }
  apply();
  window.exvs2Theme = {
    get: get,
    set: function (v) { ls(KEY, v === "dark" || v === "light" ? v : null); apply(); },
    skins: SKINS.slice(),
    base: function (s) { return BASE[s] || null; },
    skin: skin,
    // this browser's own look; null = follow the Client's default
    setSkin: function (s) { ls(SKIN, known(s)); apply(); },
    ownSkin: function () { return known(ls(SKIN)); },
    serverSkin: function () { return known(ls(SKIN_SRV)) || "vsm"; },
    setServerSkin: function (s) { ls(SKIN_SRV, known(s) && s !== "vsm" ? s : null); apply(); },
    // the top-bar menu: "vsm-system" / "vsm-light" / "vsm-dark" or a Gundam look
    value: function () { var s = skin(); return s === "vsm" ? "vsm-" + get() : s; },
    setValue: function (v) {
      var m = /^vsm-(system|light|dark)$/.exec(v || "");
      if (m) { ls(KEY, m[1] === "system" ? null : m[1]); ls(SKIN, "vsm"); }
      else if (known(v)) ls(SKIN, v);
      apply();
    },
  };
  // [2026-11-24] Animations: the pick is Auto / On / Off (localStorage "exvs2.motion", else the Client default from
  // GET /api/ui-motion cached in "exvs2.motion.server", else Auto). <html data-motion> is the effective level
  // (full | reduced | off) used by motion.css. Auto follows prefers-reduced-motion; On plays full motion even when
  // the device asks to reduce it; Off is always still. Older Full / Reduced picks are read as Auto.
  var MOTION = "exvs2.motion", MOTION_SRV = "exvs2.motion.server", MODES = ["auto", "on", "off"];
  var LEGACY = { full: "auto", reduced: "auto" };
  var rmq = window.matchMedia ? window.matchMedia("(prefers-reduced-motion: reduce)") : null;
  function mknown(m) { return MODES.indexOf(m) >= 0 ? m : (LEGACY[m] || null); }
  function motion() { return mknown(ls(MOTION)) || mknown(ls(MOTION_SRV)) || "auto"; }
  function effective() {
    var m = motion();
    if (m === "off") return "off";
    if (m === "on") return "full";
    return rmq && rmq.matches ? "reduced" : "full";
  }
  function applyMotion() {
    var e = effective();
    document.documentElement.setAttribute("data-motion", e);
    try { window.dispatchEvent(new CustomEvent("exvs2:motion", { detail: { motion: e, pick: motion() } })); } catch (x) { }
  }
  applyMotion();
  window.exvs2Motion = {
    modes: MODES.slice(),
    get: motion,                 // the pick: this browser's, else the Client's default (auto | on | off)
    effective: effective,        // what the page runs (full | reduced | off)
    own: function () { return mknown(ls(MOTION)); },
    set: function (m) { ls(MOTION, mknown(m)); applyMotion(); },          // null = follow the Client's default
    server: function () { return mknown(ls(MOTION_SRV)) || "auto"; },
    setServer: function (m) { ls(MOTION_SRV, mknown(m) && m !== "auto" ? m : null); applyMotion(); },
    deviceReduced: function () { return !!(rmq && rmq.matches); },
  };
  if (rmq) { var onRmq = function () { applyMotion(); }; if (rmq.addEventListener) rmq.addEventListener("change", onRmq); else if (rmq.addListener) rmq.addListener(onRmq); }
  window.addEventListener("storage", function (e) { if (e.key === MOTION || e.key === MOTION_SRV) applyMotion(); });
  if (window.fetch) fetch("/api/ui-motion", { credentials: "same-origin" }).then(function (r) { return r.ok ? r.json() : null; }).then(function (j) {
    if (!j) return;
    var srv = mknown(j.motion) || "full";
    if (srv !== window.exvs2Motion.server()) window.exvs2Motion.setServer(srv);
  }).catch(function () { });
  function sync() { apply(); var s = document.getElementById("themepick"); if (s) s.value = window.exvs2Theme.value(); }
  // another tab changed it
  window.addEventListener("storage", function (e) { if (e.key === KEY || e.key === SKIN || e.key === SKIN_SRV) sync(); });
  // The Client's default look (Settings). Public, no secrets; applied live when this browser hasn't picked its own.
  if (window.fetch) fetch("/api/ui-skin", { credentials: "same-origin" }).then(function (r) { return r.ok ? r.json() : null; }).then(function (j) {
    if (!j) return;
    var srv = known(j.skin) || "vsm";
    if (srv !== window.exvs2Theme.serverSkin()) { ls(SKIN_SRV, srv === "vsm" ? null : srv); sync(); }
  }).catch(function () { });

})();
// [2026-11-22] Web UI languages: i18n.js loads here too (still in <head>, before the page's scripts), so no page needs
// its own <script> tag for it. It keeps this file's ?v= so a new build's tables replace a cached old copy.
// [2026-11-23] skins.js (each look's logo and header/sidebar decoration markup) the same way.
// [2026-11-23] motion.css / motion.js (animations) too.
(function () {
  var s = document.currentScript, v = s && s.src.indexOf("?") > 0 ? s.src.slice(s.src.indexOf("?")) : "";
  if (!document.getElementById("i18n-js")) document.write('<script id="i18n-js" src="/i18n.js' + v + '"><\/script>');
  if (!document.getElementById("skins-js")) document.write('<script id="skins-js" src="/skins.js' + v + '"><\/script>');
  // [2026-11-23] Animations (motion.css / motion.js), parser-inserted here too so no page needs its own tags.
  if (!document.getElementById("motion-css")) document.write('<link id="motion-css" rel="stylesheet" href="/motion.css' + v + '">');
  if (!document.getElementById("motion-js")) document.write('<script id="motion-js" src="/motion.js' + v + '" defer><\/script>');
})();
// [2026-12-02 items 25 and 26] Page zoom that stays when you change pages and after a restart (saved in this
// browser's storage, "exvs2.zoom"), with a small percent shown for a moment while zooming. Ctrl + wheel, Ctrl + =,
// Ctrl + - and Ctrl + 0 use it instead of the built-in zoom, which resets on every new page.
// [2026-12-02 items 4 and 24] The top bar gets .tight when its tabs don't fit at the current width and zoom, so they
// move to their own row instead of running under the pickers.
(function () {
  var KEY = "exvs2.zoom", STEPS = [50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200];
  function ls(k, v) { try { if (v === undefined) return localStorage.getItem(k); if (v === null) localStorage.removeItem(k); else localStorage.setItem(k, v); } catch (e) { } return null; }
  function clamp(z) { z = Math.round(+z || 100); return Math.min(200, Math.max(50, z)); }
  var zoom = clamp(ls(KEY) || 100);
  var root = document.documentElement;
  function paint() { if (root && root.style) root.style.zoom = zoom === 100 ? "" : String(zoom / 100); }
  paint();
  var pct = null, hideT = 0;
  function show() {
    if (!document.body) return;
    if (!pct) { pct = document.createElement("div"); pct.className = "zoompct"; pct.setAttribute("role", "status"); pct.setAttribute("translate", "no"); document.body.appendChild(pct); }
    pct.textContent = zoom + "%"; pct.hidden = false;
    clearTimeout(hideT); hideT = setTimeout(function () { pct.hidden = true; }, 1200);
  }
  function set(z) { zoom = clamp(z); ls(KEY, zoom === 100 ? null : String(zoom)); paint(); show(); fit(); }
  function step(dir) {
    var i = STEPS.indexOf(zoom);
    if (i < 0) { i = 0; while (i < STEPS.length - 1 && STEPS[i] < zoom) i++; if (dir < 0 && STEPS[i] > zoom) i--; else if (dir > 0 && STEPS[i] <= zoom) i++; set(STEPS[Math.max(0, Math.min(STEPS.length - 1, i))]); return; }
    set(STEPS[Math.max(0, Math.min(STEPS.length - 1, i + dir))]);
  }
  if (!window.addEventListener) return;
  window.addEventListener("wheel", function (e) { if (!e.ctrlKey) return; e.preventDefault(); step(e.deltaY < 0 ? 1 : -1); }, { passive: false });
  window.addEventListener("keydown", function (e) {
    if (!(e.ctrlKey || e.metaKey) || e.altKey) return;
    if (e.key === "=" || e.key === "+") { e.preventDefault(); step(1); }
    else if (e.key === "-" || e.key === "_") { e.preventDefault(); step(-1); }
    else if (e.key === "0") { e.preventDefault(); set(100); }
  });
  window.addEventListener("storage", function (e) { if (e.key === KEY) { zoom = clamp(e.newValue || 100); paint(); fit(); } });
  window.exvs2Zoom = { get: function () { return zoom; }, set: set };

  function fit() {
    var top = document.querySelector && document.querySelector("header.top"); if (!top || !top.classList) return;
    var nav = top.querySelector("nav.topnav") || top.querySelector("nav");
    if (!nav) return;
    top.classList.remove("tight");
    // Tabs overflow their box, or the header's own content is wider than the header: give the tabs their own row.
    if (nav.scrollWidth > nav.clientWidth + 1 || top.scrollWidth > top.clientWidth + 1) top.classList.add("tight");
  }
  var fitT = 0;
  function later() { clearTimeout(fitT); fitT = setTimeout(fit, 60); }
  window.addEventListener("resize", later);
  if (document.addEventListener) document.addEventListener("DOMContentLoaded", function () {
    fit();
    try { var top = document.querySelector("header.top"); if (top && window.ResizeObserver) new ResizeObserver(later).observe(top); } catch (e) { }
    if (document.fonts && document.fonts.ready) document.fonts.ready.then(fit);
  });
})();
