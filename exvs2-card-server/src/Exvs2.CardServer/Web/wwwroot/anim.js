// [2026-11-22] Animation preview (anim-preview.html). Invented sample data only; no API calls.
// Timeline helpers run on a pausable clock, so Pause freezes both CSS animations and the scripted sequences.
(() => {
  "use strict";
  const $ = (s, r = document) => r.querySelector(s), $$ = (s, r = document) => [...r.querySelectorAll(s)];
  const root = document.documentElement, app = $("#app");

  // ---- fit the 1280x720 stage to the window ----
  let fit = 1;
  const resize = () => { fit = Math.min(innerWidth / 1280, innerHeight / 720); app.style.setProperty("--fit", fit); };
  addEventListener("resize", resize); resize();
  $$("[data-i]").forEach(el => el.style.setProperty("--i", el.dataset.i));
  $$(".wipe i").forEach((el, n) => el.style.setProperty("--n", n));

  // ---- pausable clock ----
  let paused = false, clock = 0, last = performance.now(), waiters = [], tweens = [];
  const tick = now => {
    if (!paused) clock += Math.min(now - last, 100);
    last = now;
    waiters = waiters.filter(w => (clock >= w.t ? (w.r(), false) : true));
    tweens = tweens.filter(tw => { const p = Math.min(1, (clock - tw.t0) / tw.ms); tw.fn(p); if (p >= 1) { tw.r(); return false; } return true; });
    requestAnimationFrame(tick);
  };
  requestAnimationFrame(tick);
  const wait = ms => new Promise(r => waiters.push({ t: clock + ms, r }));
  const tween = (ms, fn) => new Promise(r => tweens.push({ t0: clock, ms, fn, r }));
  const realWait = ms => new Promise(r => setTimeout(r, ms));
  const CANCEL = Symbol("cancel");
  let runId = 0;
  const guard = id => async ms => { await wait(ms); if (id !== runId) throw CANCEL; };
  const restart = (el, cls) => { el.classList.remove(cls); void el.offsetWidth; el.classList.add(cls); };
  const easeOut = p => 1 - Math.pow(1 - p, 4);

  // ---- motion settings ----
  const reduceBox = $("#reduce"), mq = matchMedia("(prefers-reduced-motion: reduce)");
  // Switching motion mode mid-scene must not replay the entry animations, so the visible scene is marked settled.
  const setReduce = on => { reduceBox.checked = on; root.classList.toggle("reduce", on); $$(".scene.active").forEach(s => s.classList.add("settled")); modeLabel(); };
  const modeLabel = () => { $("#mode").textContent = `motion: ${paused ? "paused" : root.classList.contains("reduce") ? "reduced (fades only)" : "full"}`; };
  reduceBox.addEventListener("change", () => setReduce(reduceBox.checked));
  mq.addEventListener("change", () => setReduce(mq.matches));
  setReduce(mq.matches);
  const reduced = () => root.classList.contains("reduce");
  const setPaused = on => {
    paused = on; root.classList.toggle("paused", on);
    document.getAnimations().forEach(a => (on ? a.pause() : a.play()));
    const b = $("#pausebtn"); b.setAttribute("aria-pressed", on); b.textContent = on ? "▶ Resume" : "❚❚ Pause";
    modeLabel();
  };
  $("#pausebtn").addEventListener("click", () => setPaused(!paused));
  const toast = async (txt, ms = 1600) => { const t = $("#toast"); t.textContent = txt; t.classList.add("on"); await realWait(ms); t.classList.remove("on"); };

  // ---- scenes + slanted wipe transition ----
  const scenes = Object.fromEntries($$(".scene").map(s => [s.dataset.scene, s]));
  let current = null;
  const wipe = $("#wipe");
  const scripts = {};
  async function go(name) {
    const id = ++runId, w = guard(id);
    $$("#tabs button").forEach(b => b.classList.toggle("on", b.dataset.go === name));
    if (current && !reduced()) { wipe.className = "wipe cover"; await wait(330 + 4 * 35); }
    if (id !== runId) return;
    Object.values(scenes).forEach(s => s.classList.remove("active", "entered", "settled"));
    const s = scenes[name]; current = name;
    s.classList.add("active"); void s.offsetWidth; s.classList.add("entered");
    if (!reduced() && wipe.classList.contains("cover")) { wipe.className = "wipe uncover"; wait(600).then(() => { if (wipe.classList.contains("uncover")) wipe.className = "wipe"; }); }
    try { if (scripts[name]) await scripts[name](w); } catch (e) { if (e !== CANCEL) throw e; }
  }
  $$("#tabs button").forEach(b => b.addEventListener("click", () => { stopTour(); go(b.dataset.go); }));

  // ---- 01 menu: cursor, hover, press + flash ----
  const items = $$("#menu .mi");
  const info = [
    ["Online 2 vs 2 against pilots near your class.", "2v2", [["Mode", "2 vs 2"], ["Pilots online", "142"], ["Your class", "Major II"]]],
    ["Open a room and invite your friends.", "ROOM", [["Rooms open", "18"], ["Seats", "4"], ["Rule", "Free battle"]]],
    ["Your record, title and teams.", "CARD", [["Wins", "1,284"], ["Win rate", "57.3%"], ["Title", "Vanguard"]]],
    ["Top pilots this season.", "TOP", [["Season", "7"], ["Your rank", "#318"], ["Pilots", "9,402"]]],
    ["Watch your saved matches.", "REC", [["Saved", "36"], ["Latest", "2 h ago"], ["Size", "1.2 GB"]]],
    ["Controls, network and display.", "SYS", [["Input delay", "2"], ["Region", "West"], ["Motion", "Full"]]],
  ];
  items.forEach(li => { ["fill", "sweep", "flashy"].forEach(c => { const s = document.createElement("span"); s.className = c; li.prepend(s); }); });
  let sel = -1;
  function select(i) {
    if (i === sel) return; sel = i;
    items.forEach((li, k) => li.classList.toggle("sel", k === i));
    const [sub, glyph, rows] = info[i];
    $("#dNo").textContent = String(i + 1).padStart(2, "0");
    $("#dTitle").textContent = $(".mi-t", items[i]).firstChild.textContent;
    $("#dSub").textContent = sub; $("#dGlyph").textContent = glyph;
    const dl = $("#dRows"); dl.replaceChildren(...rows.map(([k, v]) => { const d = document.createElement("div"); d.innerHTML = "<dt></dt><dd></dd>"; d.firstChild.textContent = k; d.lastChild.textContent = v; return d; }));
    restart($("#detailIn"), "swap");
  }
  async function confirm(i, nav = true) {
    select(i); const li = items[i];
    li.classList.add("press"); await wait(90); li.classList.remove("press");
    restart(li, "pflash"); await wait(260);
    if (nav) go(li.dataset.target);
  }
  items.forEach((li, i) => { li.addEventListener("mouseenter", () => select(i)); li.addEventListener("click", () => { stopTour(); confirm(i); }); });
  addEventListener("keydown", e => {
    if (current !== "menu") return;
    if (e.key === "ArrowDown") { select((sel + 1) % items.length); e.preventDefault(); }
    if (e.key === "ArrowUp") { select((sel + items.length - 1) % items.length); e.preventDefault(); }
    if (e.key === "Enter") confirm(Math.max(0, sel));
  });
  scripts.menu = async () => { items.forEach(li => li.classList.remove("pflash", "press")); if (sel < 0) select(0); else { const k = sel; sel = -1; select(k); } };

  // ---- 02 match: searching -> MATCH FOUND -> VS ----
  const slog = $("#slog"), search = $("#search"), found = $("#found"), vs = $("#vs"), flash = $("#flash");
  const logLine = (txt, cls = "", em = "") => { const li = document.createElement("li"); li.className = cls; li.innerHTML = "<i></i><span></span><em></em>"; li.children[1].textContent = txt; li.children[2].textContent = em; slog.append(li); return li; };
  let timerOn = false, t0 = 0;
  const timerLoop = () => { if (timerOn) { const s = Math.floor((clock - t0) / 1000); $("#stimer").textContent = `00:${String(s).padStart(2, "0")}`; requestAnimationFrame(timerLoop); } };
  $("#cancelbtn").addEventListener("click", () => { stopTour(); go("menu"); });
  scripts.match = async w => {
    slog.replaceChildren(); search.classList.remove("out"); found.classList.remove("go"); vs.classList.remove("go", "shake"); flash.classList.remove("go");
    timerOn = true; t0 = clock; timerLoop();
    try {
      await w(500); const a = logLine("Connecting to matchmaker", "hot", "West");
      await w(800); a.className = "ok"; a.lastChild.textContent = "28 ms";
      const b = logLine("Looking for a partner", "hot");
      await w(1100); b.className = "ok"; b.children[1].textContent = "Partner: KESTREL"; b.lastChild.textContent = "Captain I";
      const c = logLine("Looking for opponents", "hot");
      await w(1300); c.className = "ok"; c.children[1].textContent = "Opponents: RAVEN-09, EMBERLINE"; c.lastChild.textContent = "Major";
      logLine("Checking connection to all pilots", "hot");
      await w(700);
    } finally { timerOn = false; }
    restart(flash, "go"); search.classList.add("out"); restart(found, "go");
    await w(1050);
    found.classList.remove("go"); restart(vs, "go");
    await w(reduced() ? 300 : 880);
    restart(flash, "go"); restart(vs, "shake");
    await w(2600);
  };

  // ---- 03 room: seats join, ready, leave ----
  const seats = $$("#seats .seat"), feed = $("#feed");
  const feedLine = (html, cls = "") => { const li = document.createElement("li"); li.className = cls; li.innerHTML = html; feed.append(li); while (feed.children.length > 4) feed.firstElementChild.remove(); };
  const join = (i, name, sub, ini) => {
    const s = seats[i]; $(".seat-name", s).textContent = name; $(".seat-sub", s).textContent = sub; $(".tile b", s).textContent = ini;
    s.classList.remove("leave", "ready"); s.classList.add("on"); restart(s, "join");
    feedLine(`<b>${name}</b> joined seat ${i + 1}`);
  };
  const ready = i => { restart(seats[i], "ready"); feedLine(`<b>${$(".seat-name", seats[i]).textContent}</b> is ready`, "g"); };
  const leave = async (i, w) => { const s = seats[i]; feedLine(`<b>${$(".seat-name", s).textContent}</b> left`, "r"); s.classList.add("leave"); await w(650); s.classList.remove("on", "leave", "join", "ready"); };
  scripts.room = async w => {
    seats.forEach(s => s.classList.remove("on", "join", "ready", "leave")); feed.replaceChildren(); $("#allready").classList.remove("go");
    feedLine("Room <b>0427</b> opened · waiting for pilots");
    await w(700); join(0, "PILOT NOVA", "Major II · Host", "NV");
    await w(800); join(2, "RAVEN-09", "Major I", "RV");
    await w(700); ready(0);
    await w(600); join(1, "KESTREL", "Captain I", "KR");
    await w(600); ready(2);
    await w(500); join(3, "GUEST-58", "Corporal", "G5");
    await w(800); await leave(3, w);
    await w(400); join(3, "EMBERLINE", "Major III", "EM");
    await w(700); ready(1);
    await w(450); ready(3);
    await w(600); restart($("#allready"), "go");
    for (const n of [3, 2, 1]) { $("#arcount").textContent = `Starting in ${n}`; await w(550); }
    $("#arcount").textContent = "Good luck!"; await w(600);
  };

  // ---- 04 card: shimmer, tilt, flip, count-up ----
  const tilt = $("#tilt"), pcard = $("#pcard"), wrap = $(".card-wrap");
  const tiltAt = (nx, ny) => {
    if (reduced()) return;
    tilt.classList.add("live");
    tilt.style.transform = `rotateY(${nx * 16}deg) rotateX(${-ny * 14}deg) translateZ(10px)`;
    $$(".pc-glare", pcard).forEach(g => { g.style.setProperty("--gx", `${nx * 22}%`); g.style.setProperty("--gy", `${ny * 22}%`); g.style.setProperty("--go", 1); });
  };
  const untilt = () => { tilt.classList.remove("live"); tilt.style.transform = ""; $$(".pc-glare", pcard).forEach(g => g.style.setProperty("--go", 0)); };
  wrap.addEventListener("mousemove", e => { if (!tilt.classList.contains("show")) return; const r = wrap.getBoundingClientRect(); tiltAt((e.clientX - r.left) / r.width * 2 - 1, (e.clientY - r.top) / r.height * 2 - 1); });
  wrap.addEventListener("mouseleave", untilt);
  pcard.addEventListener("click", () => pcard.classList.toggle("flip"));
  const countUp = async el => {
    const to = +el.dataset.count, dec = +(el.dataset.dec || 0), suf = el.dataset.suf || "";
    const fmt = v => v.toLocaleString("en-US", { minimumFractionDigits: dec, maximumFractionDigits: dec }) + suf;
    if (reduced()) { el.textContent = fmt(to); return; }
    await tween(1300, p => { el.textContent = fmt(to * easeOut(p)); });
    el.parentElement.classList.add("done");
  };
  scripts.card = async w => {
    $("#skel").classList.remove("gone"); tilt.classList.remove("show"); pcard.classList.remove("flip"); untilt();
    const stats = $$(".stat b[data-count]"); stats.forEach(b => { b.textContent = "0"; b.parentElement.classList.remove("done"); });
    $(".stat-loading").classList.remove("gone");
    await w(1500);
    $("#skel").classList.add("gone"); tilt.classList.add("show"); $(".stat-loading").classList.add("gone");
    for (const b of stats) { countUp(b); await w(130); }
  };

  // ---- ghost pointer + tour (also used for the recorded video) ----
  const ghost = $("#ghost"); let gx = 900, gy = 600;
  const ghostTo = (x, y, ms) => { const x0 = gx, y0 = gy; return tween(ms, p => { const e = 1 - Math.pow(1 - p, 3); gx = x0 + (x - x0) * e; gy = y0 + (y - y0) * e; ghost.style.transform = `translate(${gx}px,${gy}px)`; }); };
  const ghostClick = () => restart(ghost, "click");
  let touring = false;
  const stopTour = () => { if (touring) { touring = false; runId++; ghost.classList.remove("on"); $("#tourbtn").classList.remove("live"); $("#tourbtn").textContent = "▶ Tour"; } };
  async function tour() {
    touring = true; $("#tourbtn").classList.add("live"); $("#tourbtn").textContent = "■ Stop";
    const alive = () => { if (!touring) throw CANCEL; };
    try {
      setReduce(false); setPaused(false); sel = -1; current = null;
      await go("menu"); await wait(900); alive();
      ghost.style.transform = `translate(${gx}px,${gy}px)`; ghost.classList.add("on");
      const itemY = i => 64 + 34 + 52 + 22 + 29 + 68 * i;
      for (const i of [1, 2, 3]) { await ghostTo(300, itemY(i), 420); alive(); select(i); await wait(480); alive(); }
      await ghostTo(300, itemY(0), 650); alive(); select(0); await wait(700); alive();
      ghostClick(); ghost.classList.remove("on"); await confirm(0, false);
      const m = go("match"); await realWait(2600); alive();
      setPaused(true); toast("PAUSED · everything freezes", 1200); await realWait(1500); setPaused(false); alive();
      await m; alive();
      await go("room"); alive(); await wait(200); alive();
      await go("card"); alive(); await wait(1000); alive();
      gx = 560; gy = 640; ghost.style.transform = `translate(${gx}px,${gy}px)`; ghost.classList.add("on");
      const cx = 90 + 190, cy = 64 + 22 + 270;
      await ghostTo(cx + 60, cy - 80, 500); alive();
      const path = [[-150, -220], [150, -200], [160, 220], [-40, -40]];
      for (const [dx, dy] of path) {
        const x0 = gx, y0 = gy;
        await tween(650, p => { const e = (1 - Math.cos(p * Math.PI)) / 2; gx = x0 + (cx + dx - x0) * e; gy = y0 + (cy + dy - y0) * e; ghost.style.transform = `translate(${gx}px,${gy}px)`; tiltAt((gx - cx) / 190, (gy - cy) / 270); });
        alive();
      }
      ghostClick(); untilt(); pcard.classList.add("flip"); await wait(1600); alive();
      ghostClick(); pcard.classList.remove("flip"); await wait(1000); alive();
      ghost.classList.remove("on");
      setReduce(true); toast("REDUCE MOTION ON · fades only", 2400);
      await go("menu"); await wait(700); alive();
      for (const i of [1, 2]) { select(i); await wait(700); alive(); }
      setReduce(false); select(0); await wait(900);
    } catch (e) { if (e !== CANCEL) throw e; }
    touring = false; ghost.classList.remove("on"); $("#tourbtn").classList.remove("live"); $("#tourbtn").textContent = "▶ Tour";
    document.body.dataset.tourDone = "1";
  }
  $("#tourbtn").addEventListener("click", () => (touring ? stopTour() : tour()));
  window.animPreview = { go, select, tour, setReduce, setPaused };

  if (new URLSearchParams(location.search).has("tour")) tour(); else go("menu");
})();
