"use strict";
// [2026-11-24] Web UI animations: the parts that need a script. motion.css does the rest; theme.js sets
// <html data-motion="full|reduced|off"> from the Auto/On/Off pick (window.exvs2Motion). Kept cheap because the
// Client shares the PC with the cabs:
// - one MutationObserver on <body>, batched to one pass per animation frame, that only adds classes;
// - count-up uses requestAnimationFrame only while a number is moving (600 ms), and never while the window is hidden;
// - <html class="mo-hidden"> while document.hidden, so motion.css pauses every CSS animation.
// Menu cursor and searching radar also live here so they run on the real pages, not only /anim-preview.
// Current room has no motion of its own: the old VS splash retriggered as the room's age ticked, the empty-card
// radar also landed on Custom rooms (same #roomlist id), and player-row stagger replayed when the live net panel
// was rebuilt. Live rooms keep a static teal border and "In match" / "you" badges instead.
(() => {
  const root = document.documentElement;
  const level = () => root.getAttribute("data-motion") || "full";
  const full = () => level() === "full" && !document.hidden;
  const MAX_STAGGER = 12;

  // ---- pause while hidden ----
  const onVis = () => { root.classList.toggle("mo-hidden", !!document.hidden); if (document.hidden) finishCounts(); };
  document.addEventListener("visibilitychange", onVis);

  // ---- nav: a light bar element in every top-bar and sidebar link ----
  function navBars(scope) {
    for (const a of scope.querySelectorAll(".sidenav a, .topnav a")) {
      if (!a.querySelector(":scope > .mo-bar")) { const i = document.createElement("i"); i.className = "mo-bar"; i.setAttribute("aria-hidden", "true"); a.append(i); }
    }
  }

  // ---- header scan line (Cockpit HUD and Zeon; motion.css decides when it shows) ----
  function scanLine(replay) {
    const top = document.querySelector("header.top"); if (!top) return;
    let s = top.querySelector(":scope > .mo-scan");
    if (s && replay) { s.remove(); s = null; }
    if (!s) { s = document.createElement("i"); s.className = "mo-scan"; s.setAttribute("aria-hidden", "true"); top.append(s); }
  }

  // ---- seat map: ripple when one of this PC's cabs takes a seat ----
  const seatState = new Map();
  function seats(scope) {
    for (const t of scope.querySelectorAll(".seatmap .seat")) {
      const map = t.closest(".seatmap"), key = (map.dataset.lmid || map.id || "") + "#" + (t.dataset.seat || "");
      const now = t.dataset.state || "", was = seatState.get(key);
      seatState.set(key, now);
      if (was !== undefined && was !== now) {
        if (now === "yours") ripple(t);
        else if (was === "free" && now !== "free") joinSeat(t);
        if (was !== "free" && now === "free") leaveSeat(t);
      }
    }
  }
  function joinSeat(t) {
    if (level() === "off") return;
    t.classList.remove("mo-join");
    requestAnimationFrame(() => { t.classList.add("mo-join"); setTimeout(() => t.classList.remove("mo-join"), 500); });
  }
  function leaveSeat(t) {
    if (level() === "off") return;
    t.classList.remove("mo-leave");
    requestAnimationFrame(() => { t.classList.add("mo-leave"); setTimeout(() => t.classList.remove("mo-leave"), 500); });
  }
  function ripple(t) {
    if (level() === "off") return;
    t.classList.remove("mo-ripple");
    requestAnimationFrame(() => { t.classList.add("mo-ripple"); setTimeout(() => t.classList.remove("mo-ripple"), 1700); });
  }

  // ---- match history: new cards slide in one after another ----
  const seenCards = new WeakSet();
  function cards(scope) {
    let n = 0;
    for (const c of scope.querySelectorAll(".hm")) {
      if (seenCards.has(c)) continue;
      seenCards.add(c);
      c.classList.add("mo-in");
      c.style.setProperty("--mo-i", String(Math.min(n++, MAX_STAGGER)));
      c.addEventListener("animationend", () => c.classList.remove("mo-in"), { once: true });
    }
  }
  // a small burst where a match is opened (Summary and other buttons inside a card)
  document.addEventListener("click", e => {
    const b = e.target.closest?.(".hm button, .hm summary"); if (!b || !full()) return;
    const card = b.closest(".hm"), r = card.getBoundingClientRect(), br = b.getBoundingClientRect();
    const s = document.createElement("span"); s.className = "mo-burst"; s.setAttribute("aria-hidden", "true");
    s.style.setProperty("left", (br.left + br.width / 2 - r.left) + "px");
    s.style.setProperty("top", (br.top + br.height / 2 - r.top) + "px");
    card.append(s);
    setTimeout(() => s.remove(), 600);
  }, true);

  // ---- toasts: replay the alert each time the banner shows or changes ----
  let lastToast = "";
  function toast() {
    const b = document.getElementById("banner"); if (!b) return;
    const sig = b.hidden ? "" : b.className.replace(/\bmo-toast\b/g, "") + "|" + b.textContent;
    if (sig === lastToast) return;
    lastToast = sig;
    if (!sig) return;
    b.classList.remove("mo-toast");
    requestAnimationFrame(() => b.classList.add("mo-toast"));
  }

  // ---- live numbers count up instead of jumping ----
  // Elements marked data-mo-count="<key>": when their text changes only in its numbers, each number runs from the old
  // value to the new one (~380 ms). The key, not the element, remembers the last value, so a list the page rebuilds
  // every few seconds still counts. The first time a key shows, it snaps (no count-from-0 on load or re-render). Unchanged
  // refreshes do nothing. A short teal flash marks an increase, a dimmer flash a decrease. Off when motion is not full.
  const shown = new Map(), mine = new WeakMap(), tweens = new Set();
  let raf = 0;
  const NUM = /\d+(?:[.,]\d+)?/g;
  const COUNT_MS = 380;
  const shape = s => s.replace(NUM, "#");
  const nums = s => (s.match(NUM) || []).map(x => parseFloat(x.replace(",", ".")));
  function flash(node, up) {
    node.classList.remove("mo-count-up", "mo-count-down");
    void node.offsetWidth;
    node.classList.add(up ? "mo-count-up" : "mo-count-down");
    const tile = node.closest && node.closest(".srvsum-tile");
    if (tile) { tile.classList.remove("mo-count-up", "mo-count-down"); void tile.offsetWidth; tile.classList.add(up ? "mo-count-up" : "mo-count-down"); }
  }
  function counters(scope) {
    for (const node of scope.querySelectorAll("[data-mo-count]")) {
      const t = node.textContent, key = node.getAttribute("data-mo-count");
      if (mine.get(node) === t) continue;                 // our own frame
      if (mine.has(node) && [...tweens].some(tw => tw.node === node && tw.final === t)) continue;
      if (!shown.has(key)) { shown.set(key, t); continue; }  // first paint: snap
      const was = shown.get(key);
      shown.set(key, t);
      if (was === t || shape(was) !== shape(t) || !full()) continue;
      const a = nums(was), b = nums(t);
      if (a.every((x, i) => x === b[i])) continue;
      const parts = t.split(NUM);
      const decimals = (t.match(NUM) || []).map(x => (x.split(/[.,]/)[1] || "").length);
      const up = b.some((x, i) => x > a[i]);
      for (const old of tweens) if (old.node === node) tweens.delete(old);
      mine.delete(node);
      tweens.add({ node, a, b, parts, decimals, final: t, t0: performance.now() });
      node.classList.add("mo-counting");
      flash(node, up);
    }
    if (tweens.size && !raf) raf = requestAnimationFrame(step);
  }
  function write(tw, p) {
    const e = 1 - Math.pow(1 - p, 3);
    let s = tw.parts[0];
    for (let i = 0; i < tw.b.length; i++) { const v = tw.a[i] + (tw.b[i] - tw.a[i]) * e; s += (tw.decimals[i] ? v.toFixed(tw.decimals[i]) : String(Math.round(v))) + tw.parts[i + 1]; }
    if (p >= 1) s = tw.final;
    mine.set(tw.node, s);
    if (tw.node.firstChild && tw.node.childNodes.length === 1 && tw.node.firstChild.nodeType === 3) tw.node.firstChild.data = s; else tw.node.textContent = s;
  }
  function step(now) {
    raf = 0;
    for (const tw of tweens) {
      // the page replaced the text meanwhile: stop and keep the page's text
      if (mine.has(tw.node) && tw.node.textContent !== mine.get(tw.node)) { tweens.delete(tw); tw.node.classList.remove("mo-counting"); continue; }
      const p = Math.min(1, (now - tw.t0) / COUNT_MS);
      write(tw, p);
      if (p >= 1) { tweens.delete(tw); tw.node.classList.remove("mo-counting"); }
    }
    if (tweens.size && !document.hidden) raf = requestAnimationFrame(step);
  }
  function finishCounts() { for (const tw of tweens) { write(tw, 1); tw.node.classList.remove("mo-counting"); } tweens.clear(); if (raf) cancelAnimationFrame(raf); raf = 0; }


  // ---- menu cursor: a glowing frame that follows the hovered or current sidenav link (row on phones) ----
  // The frame is a sibling of the links so it can sit on clipped (angled or notched) buttons: a rectangle
  // around the border box poked out of those cuts. The outline follows the link's clip-path when it has one.
  // Placement is updated on every pass, resize, scroll and font load (not only the first time), so a later
  // layout change cannot leave the frame behind.
  const cursorBound = new WeakSet();
  let cursorLayoutBound = false;
  function bindCursorLayout() {
    if (cursorLayoutBound) return;
    cursorLayoutBound = true;
    window.addEventListener("resize", queue);
    window.visualViewport?.addEventListener("resize", queue);
    window.addEventListener("exvs2:skin", queue);
    if (document.fonts) {
      document.fonts.ready.then(() => queue());
      document.fonts.addEventListener?.("loadingdone", queue);
    }
  }
  function cssLen(tok, basis) {
    tok = (tok || "").trim();
    if (!tok) return 0;
    const calc = /^calc\((.+)\)$/i.exec(tok);
    if (calc) {
      const m = /^([+-]?(?:\d+(?:\.\d+)?|\.\d+))(%|px)\s*([+-])\s*([+-]?(?:\d+(?:\.\d+)?|\.\d+))(%|px)$/.exec(calc[1].trim());
      if (!m) return 0;
      const a = parseFloat(m[1]) * (m[2] === "%" ? basis / 100 : 1);
      const b = parseFloat(m[4]) * (m[5] === "%" ? basis / 100 : 1);
      return m[3] === "-" ? a - b : a + b;
    }
    if (tok.endsWith("%")) return parseFloat(tok) / 100 * basis;
    return parseFloat(tok) || 0;
  }
  function readLens(s) {
    const out = [];
    let i = 0;
    s = s.trim();
    while (i < s.length && out.length < 2) {
      while (s[i] === " ") i++;
      if (i >= s.length) break;
      if (/^calc\(/i.test(s.slice(i))) {
        let j = s.indexOf("(", i), depth = 0;
        do { if (s[j] === "(") depth++; else if (s[j] === ")") depth--; j++; } while (j < s.length && depth > 0);
        out.push(s.slice(i, j));
        i = j;
      } else {
        const m = /^[^\s]+/.exec(s.slice(i));
        if (!m) break;
        out.push(m[0]);
        i += m[0].length;
      }
    }
    return out;
  }
  function polygonPoints(clip, w, h) {
    const m = /^polygon\((.+)\)$/i.exec((clip || "").trim());
    if (!m) return null;
    const pts = [];
    for (const part of m[1].split(",")) {
      const bits = readLens(part);
      if (bits.length < 2) return null;
      const x = cssLen(bits[0], w), y = cssLen(bits[1], h);
      if (!Number.isFinite(x) || !Number.isFinite(y)) return null;
      pts.push([Math.round(x * 100) / 100, Math.round(y * 100) / 100]);
    }
    return pts.length >= 3 ? pts : null;
  }
  function drawCursorShape(cur, clip, w, h) {
    const pts = polygonPoints(clip, w, h);
    const key = pts ? clip + "@" + w + "x" + h : "";
    if (cur.dataset.moClip === key) return;
    cur.dataset.moClip = key;
    const old = cur.querySelector(":scope > svg.mo-shape");
    if (old) old.remove();
    if (!pts) { cur.classList.remove("is-shaped"); return; }
    const NS = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(NS, "svg");
    svg.setAttribute("class", "mo-shape");
    svg.setAttribute("viewBox", "0 0 " + w + " " + h);
    svg.setAttribute("preserveAspectRatio", "none");
    svg.setAttribute("aria-hidden", "true");
    const poly = document.createElementNS(NS, "polygon");
    poly.setAttribute("points", pts.map(p => p[0] + "," + p[1]).join(" "));
    poly.setAttribute("fill", "none");
    poly.setAttribute("stroke", "currentColor");
    poly.setAttribute("stroke-width", "2");
    poly.setAttribute("stroke-linejoin", "miter");
    poly.setAttribute("vector-effect", "non-scaling-stroke");
    svg.append(poly);
    cur.append(svg);
    cur.classList.add("is-shaped");
    cur.style.setProperty("--mo-clip", clip);
  }
  function cursorOffset(nav, a) {
    if (a.offsetParent === nav) return { x: a.offsetLeft, y: a.offsetTop, w: a.offsetWidth, h: a.offsetHeight };
    const nr = nav.getBoundingClientRect(), ar = a.getBoundingClientRect();
    const cs = getComputedStyle(nav);
    const bl = parseFloat(cs.borderLeftWidth) || 0;
    const bt = parseFloat(cs.borderTopWidth) || 0;
    return { x: ar.left - nr.left - bl + nav.scrollLeft, y: ar.top - nr.top - bt + nav.scrollTop, w: ar.width, h: ar.height };
  }
  function navCursor(scope) {
    bindCursorLayout();
    for (const nav of scope.querySelectorAll(".sidenav")) {
      let cur = nav.querySelector(":scope > .mo-cursor");
      if (!cur) {
        cur = document.createElement("i");
        cur.className = "mo-cursor";
        cur.setAttribute("aria-hidden", "true");
        nav.prepend(cur);
      }
      if (!cursorBound.has(nav)) {
        cursorBound.add(nav);
        const go = a => { const c = nav.querySelector(":scope > .mo-cursor"); if (c) placeCursor(nav, c, a); };
        nav.addEventListener("pointerover", e => { const a = e.target.closest?.("a"); if (a && nav.contains(a)) go(a); });
        nav.addEventListener("focusin", e => { const a = e.target.closest?.("a"); if (a && nav.contains(a)) go(a); });
        nav.addEventListener("pointerleave", () => go(nav.querySelector("a.on")));
        nav.addEventListener("scroll", () => go(nav.querySelector("a:hover, a:focus-visible, a.on")), { passive: true });
      }
      placeCursor(nav, cur, nav.querySelector("a:hover, a:focus-visible, a.on"));
    }
  }
  function placeCursor(nav, cur, a) {
    if (!a || level() === "off") { cur.classList.remove("is-on"); cur.classList.remove("is-shaped"); return; }
    const box = cursorOffset(nav, a);
    cur.style.width = Math.max(0, box.w) + "px";
    cur.style.height = Math.max(0, box.h) + "px";
    cur.style.transform = "translate(" + box.x + "px," + box.y + "px)";
    const clip = (typeof getComputedStyle === "function") ? getComputedStyle(a).clipPath : "";
    drawCursorShape(cur, clip, Math.max(0, box.w), Math.max(0, box.h));
    cur.classList.add("is-on");
  }

  // ---- searching radar: Status matchmaking line when someone is searching ----
  // Not used on Current room or Custom rooms: both pages share #roomlist, and the old empty-card radar
  // appeared on Today's rooms whenever a row had .muted text.
  function searching(scope) {
    if (level() === "off") {
      for (const r of scope.querySelectorAll(".mo-radar")) r.remove();
      return;
    }
    for (const line of scope.querySelectorAll("[data-mo-count='mm-line']")) {
      const light = line.closest(".light"); if (!light) continue;
      const n = (line.textContent.match(/(\d+)\s+searching/i) || [])[1];
      const on = n && n !== "0";
      let rad = light.querySelector(":scope > .mo-radar");
      if (on && !rad) light.prepend(makeRadar());
      else if (!on && rad) rad.remove();
    }
  }
  function makeRadar() {
    const d = document.createElement("span");
    d.className = "mo-radar";
    d.setAttribute("aria-hidden", "true");
    d.innerHTML = "<i></i><b></b><em></em><span class='mo-sweep'></span>";
    return d;
  }

  // ---- one batched pass per frame over what changed ----
  let queued = false;
  function pass() {
    queued = false;
    const body = document.body; if (!body) return;
    navBars(body); navCursor(body); seats(body); cards(body);
    searching(body); counters(body); toast();
  }
  const queue = () => { if (!queued) { queued = true; requestAnimationFrame(pass); } };
  function start() {
    scanLine(false);
    pass();
    new MutationObserver(muts => {
      // ignore text we wrote ourselves
      if (muts.every(m => m.type === "characterData" && mine.get(m.target.parentNode) === m.target.data)) return;
      queue();
    }).observe(document.body, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ["hidden", "data-state"] });
  }
  onVis();   // after every declaration above: a page that opens hidden pauses at once
  window.addEventListener("exvs2:skin", () => scanLine(true));
  window.addEventListener("exvs2:motion", () => { if (level() !== "full") finishCounts(); });
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start); else start();

  // for tests and the Settings preview
  window.exvs2MotionFx = { level, pass, ripple, finishCounts, counting: () => tweens.size, makeRadar, cssLen, polygonPoints };
})();
