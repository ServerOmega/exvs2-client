"use strict";
// [2026-12-05 settings freeze] A page poll never starts while its last answer is still on the way. The pages ask the Client for
// its status every 1.5 to 3 s; when a slow PC answered slower than that, the asks piled up until the web view had no free
// connection left and the whole window looked frozen. A poll that never answers is given up on after 20 s so the page recovers.
(() => {
  const real = window.setInterval.bind(window);
  window.setInterval = (fn, ms, ...args) => {
    if (typeof fn !== "function" || !(ms >= 500)) return real(fn, ms, ...args);
    let waiting = false;
    return real(() => {
      if (waiting) return;
      const r = fn(...args);
      if (r && typeof r.then === "function") {
        waiting = true;
        const done = () => { waiting = false; };
        r.then(done, done);
        setTimeout(done, 20000);
      }
    }, ms);
  };
})();
// [2026-12-06 perf] pollVisible(fn, ms, hiddenMs): a display refresh. It runs every ms while the tab is showing; a tab in the
// background runs it only every hiddenMs (30 s by default) and runs it again at once when the tab comes back. Only for polls
// that just redraw the page. Polls that raise notifications, open the Current room or flash the title (notifyLoop,
// roomAutoOpenLoop, the focus events) never use it and keep their own rate in every tab.
window.pollVisible = (fn, ms, hiddenMs = 30000) => {
  let last = 0;
  const run = async () => { last = Date.now(); try { await fn(); } catch { } };
  const id = setInterval(() => { if (document.hidden && Date.now() - last < hiddenMs - 500) return; return run(); }, ms);
  document.addEventListener("visibilitychange", () => { if (!document.hidden) run(); });
  return id;
};
// [2026-11-22 tag keys] the Client's own key per server: status word -> [short text, pill class]. Never the key.
const KEY_STATUS = {
  "own-key": ["Connected (own key)", "ok"], shared: ["Private key saved", "ok"], env: ["From EXVS2_TAG_SECRET", "ok"],
  "needs-invite": ["Needs invite code", "warn"], "invite-invalid": ["Invite code not accepted", "warn"],
  "needs-shared-secret": ["Needs a private key", "warn"], rejected: ["Rejected, re-register", "warn"], blocked: ["Blocked by the server", "bad"],
  unreachable: ["Not reachable yet", ""], "rate-limited": ["Waiting to retry", ""], "source-full": ["Too many keys", "warn"], taken: ["Couldn't register", "warn"], full: ["Server is full", "warn"],
  error: ["Couldn't register", "warn"], none: ["Not registered yet", ""],
};
const keyStatusText = k => { const t = KEY_STATUS[k?.status]?.[0] || "Not registered yet"; return k?.message ? `${t}. ${k.message}` : t + "."; };
// [2026-11-24] Private key button: show when GET /tag/keys/info is legacy-only, when register already reported
// needs-shared-secret, or when a pasted private key is already saved (so it can be edited or cleared). Hide for
// open/invite servers, and when info is missing (older or unreachable servers) unless a key is already saved or
// needs-shared-secret was reported. Internal status words stay the same.
function showPrivateKeyButton(s) {
  const st = s && s.tagKey && s.tagKey.status;
  if (st === "shared") return true;
  if (s && s.keyMode === "legacy-only") return true;
  if (st === "needs-shared-secret") return true;
  return false;
}
// [2026-11-22] A page shown as a Settings sub-tab (in Settings' frame, ?embed=1) hides its own top bar, sidebar and
// footer, opens links in the whole window (old page links then land on the matching sub-tab) and tells Settings its height.
const EMBED = window.top !== window.self && /(^|[?&])embed=1(&|$)/.test(location.search);
if (EMBED) {
  document.documentElement.classList.add("embed");
  // [2026-11-28] cabonly=1: the page is framed inside one cab's settings window, so it shows only that cab (no cab list).
  if (/(^|[?&])cabonly=1(&|$)/.test(location.search)) document.documentElement.classList.add("embed-cab");
  document.addEventListener("DOMContentLoaded", () => {
    if (!document.querySelector("base")) document.head.append(Object.assign(document.createElement("base"), { target: "_top" }));
    const tell = () => { try { window.parent.postMessage({ exvs2EmbedHeight: document.documentElement.scrollHeight }, location.origin); } catch { } };
    try { new ResizeObserver(tell).observe(document.body); } catch { }
    tell();
  });
}
// [2026-12-01 web-UI-only Client] Inside the Client's own window (the built-in web view), not a normal browser: its first
// page load went through /client/shell, which set this cookie in the web view's own profile. That window has no bar of
// its own, so Back, Reload and Open in browser are small buttons at the foot of the sidebar (see renderShellBar), with
// Alt+Left, F5 and Ctrl+R as before. Current room stays in the window too.
const SHELL = !EMBED && /(?:^|;\s*)exvs2-shell=1(?:;|$)/.test(document.cookie);
if (SHELL) document.documentElement.classList.add("in-shell");
// EXVS2 Client web UI. Plain JS, no inline script (CSP), all data shown with textContent.
const $ = (s, r = document) => r.querySelector(s), $$ = (s, r = document) => [...r.querySelectorAll(s)];
function el(tag, attrs = {}, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v == null || v === false) continue;
    if (k === "class") e.className = v; else if (k.startsWith("on")) e.addEventListener(k.slice(2), v); else if (k === "text") e.textContent = v; else e.setAttribute(k, v === true ? "" : v);
  }
  for (const k of kids.flat()) if (k != null) e.append(k instanceof Node ? k : document.createTextNode(String(k)));
  return e;
}
// The server's error JSON is {"error":"code","message":"..."} (Http/ApiError); a few routes send {"error":{"code","message"}}.
function errorText(j, fallback) {
  if (j && typeof j.message === "string" && j.message) return j.message;
  if (j && j.error && typeof j.error === "object" && typeof j.error.message === "string" && j.error.message) return j.error.message;
  if (j && typeof j.error === "string" && j.error) return `${fallback} (${j.error})`;
  return fallback;
}
// [2026-11-27 plan §9.2] the per-browser CSRF cookie, echoed on every call (needed from other devices on the LAN)
function csrfToken() { const m = document.cookie.match(/(?:^|;\s*)exvs2-csrf=([0-9a-f]+)/); return m ? m[1] : ""; }
// [2026-12-05 controller freeze] A page that polls can pass { timeoutMs }: a request the Client never answers is given up on,
// so the poll loop that was waiting on it carries on instead of stopping for good.
async function api(path, body, limit) {
  const opt = { headers: { "X-Requested-With": "exvs2", "X-CSRF-Token": csrfToken() }, credentials: "same-origin" };
  if (body !== undefined) { opt.method = "POST"; opt.headers["Content-Type"] = "application/json"; opt.body = JSON.stringify(body); }
  let timer = 0;
  if (limit && limit.timeoutMs > 0 && typeof AbortController === "function") { const ac = new AbortController(); opt.signal = ac.signal; timer = setTimeout(() => ac.abort(), limit.timeoutMs); }
  let r;
  try { r = await fetch(path, opt); }
  catch (e) { if (e && e.name === "AbortError") throw new Error("The Client didn't answer in time."); throw e; }
  finally { if (timer) clearTimeout(timer); }
  let j = null; try { j = await r.json(); } catch { }
  if (!r.ok) { const e = new Error(errorText(j, `Request failed (${r.status}).`)); e.status = r.status; e.code = j && typeof j.error === "string" ? j.error : ""; e.payload = j; throw e; }
  if (body !== undefined) editDirty = false;   // a save went through: nothing left unsaved
  return j;
}
// [2026-11-23] Drop a listed game folder whose folder or exe is missing. Never deletes files or cards.
const folderMissing = f => !!(f && (f.missing || f.error || f.exists === false || f.looksLikeGame === false || f.exeFound === false || f.badge === "missing" || f.badge === "exe missing"));
const removeFolderConfirm = name => confirm("Remove " + name + " from the Client? Game files are not touched.");
const removeAllMissingConfirm = n => confirm("Remove " + n + " missing folder" + (n === 1 ? "" : "s") + " from the list? No files or cards are deleted.");
async function removeGameFolder(id, name) {
  if (!removeFolderConfirm(name || "this folder")) return false;
  await api("/api/op/games/remove", { name: id || name });
  return true;
}
async function removeAllMissingFolders() {
  const r = await api("/api/op/games/remove-missing", {});
  return r;
}
function bindRemoveMissing(btn, items, redraw) {
  if (!btn) return;
  const n = (items || []).filter(folderMissing).length;
  btn.hidden = n === 0;
  btn.disabled = n === 0;
  btn.textContent = n > 1 ? "Remove all missing (" + n + ")" : "Remove all missing";
  if (btn.dataset.ready) return;
  btn.dataset.ready = "1";
  btn.addEventListener("click", e => busy(e.target, async () => {
    const count = btn.hidden ? 0 : parseInt((btn.textContent.match(/\((\d+)\)/) || [])[1] || "1", 10);
    if (!removeAllMissingConfirm(count || 1)) return;
    const r = await removeAllMissingFolders();
    banner(r.count ? ("Removed " + r.count + " missing folder" + (r.count === 1 ? "" : "s") + " from the list. No files or cards were deleted.") : "No missing folders.");
    if (typeof redraw === "function") await redraw();
  }));
}
// [2026-11-20 current room] "mid-edit": the operator typed or changed something on this page that no save has sent yet,
// or a text field / list has focus. The Current room auto-open shows a notice with a link instead of leaving the page.
let editDirty = false;
document.addEventListener("input", e => { if (e.isTrusted && e.target.closest?.("main") && !e.target.closest?.("[data-nodirty]")) editDirty = true; }, true);
document.addEventListener("change", e => { if (e.isTrusted && e.target.closest?.("main") && !e.target.closest?.("[data-nodirty]")) editDirty = true; }, true);
function midEdit() {
  const a = document.activeElement;
  const typing = a && a.closest?.("main") && (a.matches("textarea, select, [contenteditable=''], [contenteditable='true']") ||
    (a.matches("input") && !["checkbox", "radio", "button", "submit", "reset", "range", "color", "file"].includes((a.type || "").toLowerCase())));
  return !!(editDirty || typing || document.querySelector("dialog[open]"));
}
// [2026-11-20] A disruptive action (restart, LM stop/switch, port change) while cabs are running answers 409 "confirm"
// with what would happen; ask the operator and send it again with confirm:true.
async function apiConfirm(path, body = {}) {
  try { return await api(path, body); }
  catch (e) {
    if (e.code !== "confirm") throw e;
    if (!confirm(e.message + "\n\nDo it anyway?")) { const c = new Error("Cancelled."); c.code = "cancelled"; throw c; }
    return await api(path, { ...body, confirm: true });
  }
}
// [2026-11-27 plan §9.8] Saving a private key for a plain-HTTP internet server answers 409 "plain_http": ask, then send
// it again with confirmPlainHttp.
async function apiPlainHttp(path, body = {}) {
  try { return await api(path, body); }
  catch (e) {
    if (e.code !== "plain_http") throw e;
    if (!confirm(e.message + "\n\nSave it anyway?")) { const c = new Error("Cancelled."); c.code = "cancelled"; throw c; }
    return await api(path, { ...body, confirmPlainHttp: "true" });
  }
}
// [2026-11-27 plan §9.8] Plain http:// to an internet address (not this PC or the LAN).
function plainHttpPublic(url) {
  let u; try { u = new URL(url); } catch { return false; }
  if (u.protocol !== "http:") return false;
  const h = u.hostname.replace(/^\[|\]$/g, "").toLowerCase();
  if (h === "localhost" || h.endsWith(".local") || h.endsWith(".lan") || h.endsWith(".internal") || h.endsWith(".home.arpa") || !h.includes(".") && !h.includes(":")) return false;
  const m = h.match(/^(\d+)\.(\d+)\.(\d+)\.(\d+)$/);
  if (m) { const a = +m[1], b = +m[2]; return !(a === 10 || a === 127 || a === 0 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) || (a === 169 && b === 254) || (a === 100 && b >= 64 && b <= 127)); }
  return !/^(::1|fe80:|fc|fd)/.test(h);
}
function tx(key, fallback, ...args) {
  // t() answers with the key itself when a table has no entry for it: never show that, use the English text instead
  if (typeof t === "function") { const v = t(key, ...args); if (v !== key) return v; }
  return args.reduce((s, v, i) => s.split("{" + i + "}").join(v), fallback);
}
// [2026-11-27 plan §9.8] Usual HTTPS address for a public matchmaker on plain HTTP port 28090 (port 28443). Empty otherwise.
function httpsUpgradeUrl(url) {
  let u; try { u = new URL(url && url.includes("://") ? url : "http://" + (url || "")); } catch { return ""; }
  if (u.protocol !== "http:" || u.port !== "28090" || !plainHttpPublic(u.href)) return "";
  u.protocol = "https:";
  u.port = "28443";
  if (u.pathname === "/" || u.pathname === "") u.pathname = "/match";
  u.search = ""; u.hash = "";
  return u.toString().replace(/\/$/, "");
}
// [2026-11-19] The banner is a toast pinned to the bottom of the window (CSS #banner), so it is always in view and
// never scrolls the page: it used to scrollIntoView() the top-of-page banner, which jumped to the top after every
// Save near the bottom. Plain notices fade after 6 s; warnings and errors stay until clicked or replaced.
let bannerTimer = 0;
// [2026-12-02 items 2 and 27] One plain line and one Fix button that rewrites this PC's game-folder addresses.
function fixBanner(msg) {
  banner(msg, "bad", { label: "Fix", run: async () => {
    const r = await api("/api/op/lm/quick/fix", {});
    if (r.ok) banner(r.message || "Fixed. Press Play.");
    else { banner(r.message || "Couldn't fix it here.", "warn"); fixLink(r.fix, "Open Quick start"); }
  } });
}
// [2026-12-02] One-line errors get one Fix button in the banner (items 1, 2, 27). Only same-site paths.
function fixLink(href, label) {
  const b = document.getElementById("banner");
  if (!b || !href || !/^\/[a-z0-9/_-]*$/i.test(href)) return;
  const a = el("a", { class: "btn fixbtn", href, text: label || "Fix" });
  b.append(" ", a);
}
function banner(msg, kind = "", action = null) {
  const b = $("#banner"); if (!b) return;
  clearTimeout(bannerTimer);
  b.hidden = !msg; b.className = "banner " + kind; b.textContent = msg || "";
  // [2026-11-28] optional action button ({label, run}); a click on it does not close the toast
  if (msg && action) {
    const btn = el("button", { type: "button", class: "bannerbtn", text: action.label });
    btn.addEventListener("click", async e => {
      e.stopPropagation(); btn.disabled = true;
      try { await action.run(); } catch (err) { banner(err.message, "bad"); }
    });
    b.append(btn);
  }
  if (!b.dataset.toast) { b.dataset.toast = "1"; b.setAttribute("role", "status"); b.title = "Click to close"; b.addEventListener("click", () => { b.hidden = true; }); }
  if (msg && !kind) bannerTimer = setTimeout(() => { b.hidden = true; }, 6000);
}
// [2026-11-28] A cab held back because its XINPUT9_1_0.dll isn't a known EXVS2 hook: the Play banner warns and offers
// Approve. Approve uses the same /api/op/cabs/hook-approve path as the Start ticked cabs confirm (it stores only that
// DLL's SHA-256 in data/hook-approved.json); it does not start the cab.
const HOOK_HELD_PREFIX = "Not started: its XINPUT9_1_0.dll isn't a known EXVS2 hook";
function playBanner(results, text, kind = "") {
  const held = (results || []).find(x => !x.started && (x.message || "").startsWith(HOOK_HELD_PREFIX));
  if (!held) return banner(text, kind);
  banner(text, "warn", {
    label: "Approve this hook DLL",
    run: async () => {
      await api("/api/op/cabs/hook-approve", { name: held.name, on: true });
      banner(`${held.name}: the hook DLL was approved. Press Play to start the cab.`);
    }
  });
}
// Keeps the page where it was while a save re-draws a section (a list briefly emptied can clamp the scroll position).
const keepScroll = async f => {
  const x = window.scrollX, y = window.scrollY;
  try { return await f(); } finally { if (Math.abs(window.scrollY - y) > 40) requestAnimationFrame(() => window.scrollTo(x, y)); }
};
const busy = async (btn, f) => { if (btn) btn.disabled = true; try { await keepScroll(f); } catch (e) { banner(e.message, "bad"); } finally { if (btn) btn.disabled = false; } };
// No form on these pages may navigate (a native submit reloads the page at the top); every form is handled in script.
document.addEventListener("submit", e => { if ((e.target.getAttribute("method") || "").toLowerCase() !== "dialog") e.preventDefault(); });
const val = id => $("#" + id)?.value.trim();
// [2026-11-22] Polling pages set a label only when its English text changed. Comparing with textContent doesn't work
// once the page is translated (textContent holds the translation), so every poll rewrote the label and the translator
// had to redo it.
function setText(n, t) { if (!n || n._srcText === t) return false; n._srcText = t; n.textContent = t; return true; }

// Connection icons (player list): Ethernet for wired, Wi-Fi for Wi-Fi. Tooltip + aria text, no text badges.
// [2026-11-22] An unknown connection type shows no icon and no word (only the bars): "unknown" read as a problem.
const ICONS = {
  wired: ["Wired", "M7 3h10v5h2v7h-4v6H9v-6H5V8h2V3zm2 2v3h6V5H9zm-2 5v3h10v-3H7zm4 5v4h2v-4h-2z"],
  wifi: ["Wi-Fi", "M12 18.5a1.75 1.75 0 1 1 0 3.5 1.75 1.75 0 0 1 0-3.5zM12 13c2 0 3.8.8 5.1 2.1l-1.5 1.5A5.1 5.1 0 0 0 12 15c-1.4 0-2.7.6-3.6 1.6l-1.5-1.5A7.1 7.1 0 0 1 12 13zm0-4.5c3.2 0 6.1 1.3 8.2 3.4l-1.5 1.5A9.5 9.5 0 0 0 12 10.5c-2.6 0-5 1-6.7 2.9l-1.5-1.5A11.6 11.6 0 0 1 12 8.5zM12 4c4.4 0 8.4 1.8 11.3 4.7l-1.5 1.5A13.9 13.9 0 0 0 12 6 13.9 13.9 0 0 0 2.2 10.2L.7 8.7A15.9 15.9 0 0 1 12 4z"],
};
function connIcon(kind) {
  const k = kind === "wired" || kind === "ethernet" ? "wired" : kind === "wifi" || kind === "wi-fi" ? "wifi" : null;
  if (!k) return null;
  const [label, d] = ICONS[k];
  const ns = "http://www.w3.org/2000/svg", svg = document.createElementNS(ns, "svg"), p = document.createElementNS(ns, "path");
  svg.setAttribute("viewBox", "0 0 24 24"); svg.setAttribute("aria-hidden", "true"); p.setAttribute("d", d); p.setAttribute("fill", "currentColor"); svg.append(p);
  return el("span", { class: "conn conn-" + k, title: label, role: "img", "aria-label": label }, svg);
}
window.exvs2ConnIcon = connIcon;

// [2026-11-20 quality] Connection bars next to names (own SVG, like fighting-game signal bars). 1-5 bars come from the
// matchmaker's probes (median RTT, jitter, loss; Wi-Fi capped); 0 = not measured yet (all bars dim). Other players only
// ever see the bars, the wired / Wi-Fi icon and (2026-11-22) the last ping to the matchmaker; jitter and loss are shown to
// the card's own owner on My card.
const BARTIER = b => b >= 4 ? "good" : b === 3 ? "ok" : b >= 1 ? "poor" : "none";
const BARWORD = { good: "Good", ok: "Fair", poor: "Poor", none: "Not measured yet" };
const KINDWORD = { wired: "Wired", wifi: "Wi-Fi" };
const kindOf = k => k === "wired" || k === "ethernet" ? "wired" : k === "wifi" || k === "wi-fi" ? "wifi" : null;
function barsSvg(bars) {
  const ns = "http://www.w3.org/2000/svg", svg = document.createElementNS(ns, "svg");
  svg.setAttribute("viewBox", "0 0 22 16"); svg.setAttribute("aria-hidden", "true");
  for (let i = 0; i < 5; i++) {
    const r = document.createElementNS(ns, "rect"), h = 3 + i * 3;
    r.setAttribute("x", String(i * 4.5)); r.setAttribute("y", String(16 - h)); r.setAttribute("width", "3.2"); r.setAttribute("height", String(h)); r.setAttribute("rx", "0.8");
    r.setAttribute("class", i < bars ? "on" : "off"); svg.append(r);
  }
  return svg;
}
// [2026-11-22 ping] nums: the owner's full numbers (My card), or just the matchmaker's last probe round trip in ms
// ("3 of 5 bars · Good · Wired · 42 ms to server"); left out when not measured.
function barsText(bars, kind, nums) {
  const k = kindOf(kind), t = BARTIER(bars);
  let s = (bars ? `${bars} of 5 bars · ${BARWORD[t]}` : BARWORD.none) + (k ? ` · ${KINDWORD[k]}` : "");
  const rtt = typeof nums === "number" ? nums : null;
  if (rtt != null && bars && Number.isFinite(rtt) && rtt > 0) s += ` · ${Math.round(rtt)} ms to server`;
  else if (nums && typeof nums === "object" && bars) s += ` · ${nums.rttMs ?? "?"} ms to the server, jitter ${nums.jitterMs ?? "?"} ms, loss ${nums.lossPercent ?? "?"} %`;
  return s + ". Measured by the matchmaking server.";
}
// bars + wired/Wi-Fi glyph (none when the type is unknown); hover shows the tooltip, tap toggles it (phones have no hover)
// [2026-12-10 bars] The player's server doesn't measure connection bars: a dash instead of dim bars.
const BARS_NOT_MEASURED = "This server doesn't measure connection quality";
function qNone() {
  const text = BARS_NOT_MEASURED;
  const tip = el("span", { class: "qtip", role: "tooltip", text });
  const wrap = el("span", { class: "qicon q-unmeasured", tabindex: "0", role: "img", "aria-label": text, title: text, "data-bars": "none" },
    el("span", { class: "qbars qdash", text: "\u2013" }), tip);
  const side = () => wrap.classList.toggle("qr", wrap.getBoundingClientRect().left > window.innerWidth / 2);
  wrap.addEventListener("pointerenter", side); wrap.addEventListener("focus", side);
  const toggle = e => { side(); e.stopPropagation(); document.querySelectorAll(".qicon.open").forEach(x => x !== wrap && x.classList.remove("open")); wrap.classList.toggle("open"); };
  wrap.addEventListener("click", toggle);
  wrap.addEventListener("keydown", e => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); toggle(e); } });
  return wrap;
}
// measured: false = the server doesn't measure bars (dash); true or unknown = bars as before
function qIcon(bars, kind, nums, measured) {
  if (measured === false) return qNone();
  bars = Math.max(0, Math.min(5, Number(bars) || 0));
  const t = BARTIER(bars), text = barsText(bars, kind, nums);
  const tip = el("span", { class: "qtip", role: "tooltip", text });
  const wrap = el("span", { class: `qicon q-${t}`, tabindex: "0", role: "img", "aria-label": text, title: text, "data-bars": String(bars) },
    el("span", { class: "qbars" }, barsSvg(bars)), connIcon(kindOf(kind)), tip);
  const side = () => wrap.classList.toggle("qr", wrap.getBoundingClientRect().left > window.innerWidth / 2);
  wrap.addEventListener("pointerenter", side); wrap.addEventListener("focus", side);
  const toggle = e => { side(); e.stopPropagation(); document.querySelectorAll(".qicon.open").forEach(x => x !== wrap && x.classList.remove("open")); wrap.classList.toggle("open"); };
  wrap.addEventListener("click", toggle);
  wrap.addEventListener("keydown", e => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); toggle(e); } });
  return wrap;
}
document.addEventListener("click", () => document.querySelectorAll(".qicon.open").forEach(x => x.classList.remove("open")));
window.exvs2QIcon = qIcon;
window.exvs2QNone = qNone;   // [2026-12-10 bars]
window.exvs2BarsText = barsText;
// [2026-11-21 region] The player's own or Auto-detected region (docs/REGIONS.md). Never the matchmaking server's
// region on this chip; that is a separate "via TWN" label. Unknown codes and "none" show nothing.
const REGIONS = { NA: "North America", CAM: "Central America", SA: "South America", EU: "Europe", RU: "Russia / CIS", ME: "Middle East", AF: "Africa", IN: "South Asia", CN: "Mainland China", HK: "Hong Kong / Macau", TWN: "Taiwan", KR: "Korea", JP: "Japan", SEA: "Southeast Asia", AUS: "Australia", OCE: "Oceania" };
function regionChip(code) {
  code = String(code || "").toUpperCase();
  if (!REGIONS[code]) return null;
  const t = `Region: ${REGIONS[code]}`;
  return el("span", { class: "rchip r-" + code.toLowerCase(), title: t, "aria-label": t, text: code });
}
function viaChip(code) {
  code = String(code || "").toUpperCase();
  if (!REGIONS[code]) return null;
  const t = `Playing via ${REGIONS[code]}`;
  return el("span", { class: "rchip r-via r-" + code.toLowerCase(), title: t, "aria-label": t, text: "via " + code });
}
window.exvs2RegionChip = regionChip;
window.exvs2ViaChip = viaChip;
window.exvs2Regions = REGIONS;

// [2026-11-21 player region] The player's own region picker. One component, used on My card, My card > Player settings >
// Region and the Setup page; all edit the same per-card value (/api/card/region, signed-in card owner only) and stay in
// sync: a save anywhere reloads every other picker on the page. "auto" (default, also former "Not set") = detect from
// this PC's public IP on the matchmaker; "none" = no chip; a code = manual.
const regionPickers = new Set();
function regionPicker({ selectClass = "", wrap = s => s } = {}) {
  let choice = "auto", server = "", auto = "", regions = [], name = "";
  const sel = el("select", { class: "rp-select " + selectClass, "aria-label": "Region" });
  const preview = el("div", { class: "rp-prev" });
  const desc = el("div", { class: "hint rp-desc" });
  const drawPreview = () => {
    const shown = choice === "none" ? "" : (choice === "auto" || !choice) ? auto : choice;
    const r = regions.find(x => x.code === shown);
    const chip = shown ? regionChip(shown) : null;
    // [2026-11-22] Just the name and its tag, as others see it: no "no region shown" / "via XX" wording (the server's
    // region is not the player's). Auto before the matchmaker has looked the IP up: the name and a muted "detecting…".
    const waiting = (choice === "auto" || !choice) && !auto;
    preview.replaceChildren(el("span", { class: "rp-name", text: name || "Your name" }), ...(chip ? [" ", chip] : waiting ? [" ", el("span", { class: "rp-wait", text: "detecting…" })] : []));
    desc.textContent = choice === "none" ? "Others see no region next to your name."
      : choice && choice !== "auto" ? `Others see ${choice} (${r ? r.name : choice}${r && r.covers !== r.name ? ": " + r.covers : ""}).`
      : auto ? `Auto: others see ${auto} (${r ? r.name : auto}), from this PC's public IP. The IP itself is never shown or stored.`
      : "Auto: your region is detected from this PC's public IP once the matchmaker can look it up. The IP itself is never shown or stored.";
  };
  const fill = () => {
    const autoLabel = auto ? `Auto (detected: ${auto})` : "Auto (detect from this PC's public IP)";
    sel.replaceChildren(
      el("option", { value: "auto", text: autoLabel }),
      el("option", { value: "none", text: "None (show no region)" }),
      ...regions.map(x => el("option", { value: x.code, text: `${x.code} · ${x.name}` })));
    sel.value = choice === "" ? "auto" : choice;
    drawPreview();
  };
  sel.addEventListener("change", () => { choice = sel.value; drawPreview(); });
  const node = el("div", { class: "rp" }, wrap(sel), preview, desc);
  const me = {
    node,
    load: async () => {
      const r = await api("/api/card/region");
      choice = r.region || "auto"; server = r.serverRegion || ""; auto = r.autoRegion || r.shown || ""; regions = r.regions || []; name = r.name || "";
      if (choice === "") choice = "auto";
      fill(); return r;
    },
    save: async () => {
      const r = await api("/api/card/region", { region: sel.value });
      choice = r.region || "";
      for (const p of [...regionPickers]) { if (!p.node.isConnected) { regionPickers.delete(p); continue; } if (p !== me) p.load().catch(() => { }); }
      await me.load(); return r;
    },
    reset: () => { choice = "auto"; fill(); },
    get: () => sel.value,
  };
  regionPickers.add(me);
  return me;
}
window.exvs2RegionPicker = regionPicker;
function barsLegend() {
  const row = (b, k, t) => el("li", {}, qIcon(b, k), el("span", { text: t }));
  return el("details", { class: "qlegend" }, el("summary", { text: "What do the bars mean?" }),
    el("ul", {},
      row(5, "wired", "5 bars: about 40 ms or less to the server, steady."),
      row(4, "wired", "4 bars: about 80 ms or less (a clean Wi-Fi link tops out here)."),
      row(3, "wifi", "3 bars: about 130 ms or less, or a link that looks wireless."),
      row(2, "", "2 bars: about 200 ms or less."),
      row(1, "", "1 bar: slower, or heavy jitter / packet loss."),
      row(0, "", "No bars lit: not measured yet (the server checks for about 10 seconds)")),
    el("p", { class: "muted", text: "Jitter and packet loss take bars off. The wired / Wi-Fi icon is what the server believes after its own check, not just what the PC says; with no icon the type isn't known." }));
}
window.exvs2BarsLegend = barsLegend;
// Live rows from the matchmaker's player list (this Client's players + the server's), by unique name, for icons on
// pages that only know a name (friends, leaderboards, seat map). Cached 15 s; duplicate names get no icon.
let liveCache = null, liveAt = 0;
async function liveByName() {
  if (liveCache && Date.now() - liveAt < 15000) return liveCache;
  const m = new Map(), dup = new Set();
  try {
    const r = await api("/api/players");
    for (const p of [...(r.here || []), ...(r.server?.players || r.remote || [])]) {
      if (!p.name) continue;
      if (m.has(p.name) && (m.get(p.name).bars !== p.bars || m.get(p.name).connection !== p.connection || (m.get(p.name).region || "") !== (p.region || ""))) dup.add(p.name);
      m.set(p.name, p);
    }
  } catch { /* no list: no icons */ }
  dup.forEach(n => m.delete(n));
  liveCache = m; liveAt = Date.now();
  return m;
}
// Adds the icon after every [data-pname] element that matches a live player (once).
async function decorateNames(root = document) {
  const els = [...root.querySelectorAll("[data-pname]")].filter(x => x.dataset.pname && !x.querySelector(":scope > .qicon"));
  if (!els.length) return;
  const m = await liveByName();
  for (const x of els) {
    const p = m.get(x.dataset.pname);
    if (!p || x.querySelector(":scope > .qicon")) continue;
    x.append(" ", qIcon(p.bars, p.connection));
    const rc = regionChip(p.region); if (rc) x.append(" ", rc);
    const vc = viaChip(p.via); if (vc) x.append(" ", vc);
  }
}
window.exvs2DecorateNames = decorateNames;

// [2026-11-22 profiles] Read-only player profiles. Any player name marked with data-pkey (an opaque profile key),
// data-pname or data-profile (a name) opens one in a VS Mobile style panel: this Client's own cards from their own
// data, other players from what their matchmaker shares. Nothing here edits a card; the card's owner gets a link
// to their own editor. A card on this Client shows its Friend ID (the pilot id). No card ids or addresses are shown.
// [2026-11-23] data-ppilot (a pilot id, Friends / Teams) opens the profile by pilot, so duplicate or unknown names still
// open the right player; data-plabel is just the heading shown while it loads or when nothing is shared.
const PROFILE_SEL = "[data-pkey]:not([data-pkey='']), [data-pname]:not([data-pname='']), [data-profile]:not([data-profile='']), [data-ppilot]:not([data-ppilot=''])";
const profileArgs = (x) => ({ key: x.dataset.pkey || "", name: x.dataset.pname || x.dataset.profile || "", pilot: x.dataset.ppilot || "", label: x.dataset.plabel || "" });
const PF_MODES = { "class-solo": "Class solo", "class-team": "Class team", free: "Free", fes: "Fes", shuffle: "Shuffle", offline: "Offline", cpu: "CPU", practice: "Practice", stage: "Stage", tournament: "Tournament", training: "Training", private: "Private", online: "Online" };
// [2026-11-28] the recorded game modes as words (Match history and Replays "Game mode" filter)
window.exvs2ModeName = m => PF_MODES[m] || m;
function markProfileLinks(root = document) {
  const list = root.matches?.(PROFILE_SEL) ? [root] : [];
  for (const x of [...list, ...(root.querySelectorAll ? root.querySelectorAll(PROFILE_SEL) : [])]) {
    if (x.classList.contains("pf-link") || x.closest(".pf")) continue;
    x.classList.add("pf-link");
    if (!x.hasAttribute("tabindex")) x.setAttribute("tabindex", "0");
    if (!x.hasAttribute("role")) x.setAttribute("role", "button");
    if (!x.title) x.title = "View profile";
  }
}
function profileTarget(e) {
  const x = e.target.closest?.(PROFILE_SEL);
  if (!x || x.closest(".pf") || e.target.closest("a, button, input, select, textarea, label")) return null;
  return x;
}
document.addEventListener("click", e => { const x = profileTarget(e); if (!x) return; e.preventDefault(); openProfile(profileArgs(x)); });
document.addEventListener("keydown", e => {
  if (e.key !== "Enter" && e.key !== " ") return;
  const x = profileTarget(e); if (!x || document.activeElement !== x) return;
  e.preventDefault(); openProfile(profileArgs(x));
});
let pfObs = 0;
if (typeof MutationObserver === "function") new MutationObserver(() => { if (pfObs) return; pfObs = requestAnimationFrame(() => { pfObs = 0; markProfileLinks(document); }); })
  .observe(document.documentElement, { childList: true, subtree: true });
async function openProfile({ key = "", name = "", pilot = "", label = "" } = {}) {
  document.querySelector("dialog.pf")?.remove();
  const body = el("div", { class: "pf-body" }, el("p", { class: "muted mo-loading", text: "Loading…" }));
  const close = el("button", { type: "button", class: "ghost pf-close", text: "Close", onclick: () => d.close() });
  const d = el("dialog", { class: "pf pfx", "aria-label": "Player profile", "data-nodirty": "" }, body, el("div", { class: "row end pf-foot" }, close));
  d.addEventListener("close", () => d.remove());
  d.addEventListener("click", e => { if (e.target === d) d.close(); });
  document.body.append(d); d.showModal();
  // [2026-12-13 inline profile] the same load and render, shared by the popup and the inline profile (My card, Stats)
  await fillProfile(body, { key, name, pilot, label });
}
// [2026-11-23] "1 battle" / "2 battles": the ending sits in a glued placeholder ("{0} battle{1}"), which i18n.js empties
// for every other language, so translations stay one string.
const battlesText = (n) => `${n} battle${Number(n) === 1 ? "" : "s"}`;
// [2026-12-08 profile] The shared picture helper (card-pics.js, also used by the card editor) gives the path lists for the imported
// level, badge, cost and mastery pictures; it is loaded on first use so every page can open a profile. If it can't be loaded the same
// folder layout is used directly, so the popup never depends on it.
let pfPicsLoad = null, pfMasteryRows = null;
function pfLoadPics() {
  if (window.exvs2CardPics) return pfLoadMastery();
  pfPicsLoad ||= new Promise(res => {
    const s = document.createElement("script");
    s.src = "/card-pics.js"; s.onload = () => res(); s.onerror = () => res();
    document.head.append(s);
  });
  return pfPicsLoad.then(pfLoadMastery);
}
function pfLoadMastery() {
  if (!window.exvs2CardPics || pfMasteryRows) return Promise.resolve();
  return fetch("/api/catalog/mastery/MobileSuitFamiliarity.json", { credentials: "same-origin" })
    .then(r => r.ok ? r.json() : []).then(rows => { pfMasteryRows = Array.isArray(rows) ? rows : []; }, () => { pfMasteryRows = []; });
}
const pfPaths = {
  level: n => window.exvs2CardPics ? window.exvs2CardPics.paths.playerLevel(n) : ["/api/img/player_level/0/" + Number(n) + ".webp"],
  badge: id => window.exvs2CardPics ? window.exvs2CardPics.paths.badge(id) : ["/api/img/Badge/" + Number(id) + ".png", "/api/img/badges/" + Number(id) + ".webp"],
  cost: c => window.exvs2CardPics ? window.exvs2CardPics.paths.cost(c) : ["/api/img/cost/" + Number(c) + ".webp"],
  mastery: id => window.exvs2CardPics ? window.exvs2CardPics.paths.mastery(id) : [],
};
// [2026-12-08 profile] A picture from the player's own image files (never bundled): tries each path in order and, when none is
// there, shows the plain text instead. Paths follow the folder layout of the imported picture pack (player_level/<variant>/<level>,
// Badge/<id>.png, cost/<value>.webp, grades/<class>_<grade>.webp); the older badges/<id>.webp is tried after Badge/.
function pfPic(paths, text, cls) {
  const wrap = el("span", { class: "pfx-pic " + (cls || ""), title: text || null });
  const img = el("img", { alt: text || "", loading: "lazy", decoding: "async" });
  let i = 0;
  const next = () => {
    if (i >= paths.length) { wrap.classList.add("nopic"); wrap.replaceChildren(text ? el("span", { class: "pfx-pictext", text }) : ""); return; }
    img.setAttribute("src", paths[i++]);
  };
  img.addEventListener("error", next);
  wrap.append(img); next();
  return wrap;
}
let pfGradeMissing = false;   // the image pack has no grade pictures: ask once per page, then show the text chip
function pfGrade(c) {
  const text = window.exvs2ClassName(c.classId) + (c.grade >= 1 && c.grade <= 10 ? " " + c.grade : "");
  const chip = el("span", { class: "pfx-grade c" + Number(c.classId), translate: "no", text });
  if (pfGradeMissing || !(c.grade >= 1 && c.grade <= 10)) return chip;
  const img = el("img", { class: "pfx-gradepic", alt: text, title: text, loading: "lazy", decoding: "async", src: "/api/img/grades/" + Number(c.classId) + "_" + Number(c.grade) + ".webp" });
  const wrap = el("span", { class: "pfx-gradewrap" }, img);
  img.addEventListener("error", () => { pfGradeMissing = true; wrap.replaceWith(chip); }, { once: true });
  return wrap;
}
// The card's badge in the profile banner, as the Players list names it (the operator's label from data/playerlist-labels.json,
// else "Badge #id"): picture first, label chip when there is none.
function profileBadge(p) {
  const id = Number(p && p.badgeId);
  if (!Number.isFinite(id) || id <= 0) return null;
  const label = p.badgeName || `Badge #${id}`;
  const chip = el("span", { class: "pf-badge", title: label });
  const pic = pfPic(pfPaths.badge(id), "", "pfx-badgepic");
  chip.append(pic, el("span", { class: "pf-badge-name", translate: p.badgeName ? "no" : null, text: label }));
  return chip;
}
const pfRelTime = (ms, now = Date.now()) => {
  const t = typeof ms === "number" ? ms : Date.parse(ms);
  if (!Number.isFinite(t)) return "";
  const s = Math.max(0, Math.round((now - t) / 1000));
  if (s < 90) return "Just now";
  const m = Math.round(s / 60); if (m < 60) return m + " min ago";
  const h = Math.round(m / 60); if (h < 36) return h + (h === 1 ? " hour ago" : " hours ago");
  const dd = Math.round(h / 24); if (dd < 45) return dd + " days ago";
  return new Date(t).toLocaleDateString();
};
const pfPct = (n) => (Math.round(Number(n) * 10) / 10) + "%";
const pfSvg = (tag, attrs = {}) => { const e = document.createElementNS("http://www.w3.org/2000/svg", tag); for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, String(v)); return e; };
// A small line of the class rate after each recent class match (needs 3 or more points; the server never sends fewer).
function pfSpark(points, label) {
  const pts = (points || []).filter(Number.isFinite);
  if (pts.length < 3) return null;
  const W = 160, H = 40, pad = 4, lo = Math.min(...pts), hi = Math.max(...pts), span = hi - lo || 1;
  const xy = pts.map((v, i) => [pad + i * (W - 2 * pad) / (pts.length - 1), H - pad - (v - lo) / span * (H - 2 * pad)]);
  const svg = pfSvg("svg", { viewBox: `0 0 ${W} ${H}`, class: "pfx-spark", role: "img", "aria-label": `${label} rate over your last ${pts.length} class matches: ${Math.round(pts[0])} to ${Math.round(pts[pts.length - 1])}` });
  svg.append(pfSvg("polyline", { class: "pfx-sparkline", points: xy.map(([x, y]) => x.toFixed(1) + "," + y.toFixed(1)).join(" ") }));
  const [lx, ly] = xy[xy.length - 1];
  svg.append(pfSvg("circle", { class: "pfx-sparkdot", cx: lx.toFixed(1), cy: ly.toFixed(1), r: 2.8 }));
  const t = pfSvg("title"); t.textContent = `${pts.length} class matches: ${Math.round(Math.min(...pts))} to ${Math.round(Math.max(...pts))}`; svg.append(t);
  return svg;
}
// A cost picture for a suit when the Client knows its cost (the data catalog) and has the picture; the text "Cost 3000" otherwise.
function pfCost(id) {
  const c = window.exvs2SuitCost?.(id);
  if (![1500, 2000, 2500, 3000].includes(c)) return null;
  return pfPic(pfPaths.cost(c), String(c), "pfx-cost");
}
// Suit mastery from how often this player used the suit (the same table the card editor uses): picture plus its word, nothing when
// the table or the picture is not there.
function pfMastery(uses) {
  const cp = window.exvs2CardPics;
  const row = cp && pfMasteryRows?.length ? cp.masteryRowForUses(uses, pfMasteryRows) : null;
  if (!row) return null;
  const label = row.Description || "Mastery " + (row.Id ?? "");
  return el("span", { class: "pfx-mastery", title: `${label} · used ${uses} time${Number(uses) === 1 ? "" : "s"}` },
    pfPic(pfPaths.mastery(Number(row.Id ?? row.ID ?? 0)), "", "pfx-masterypic"), el("span", { class: "pfx-masteryt", text: label }));
}
const PFX_STATE = { searching: "Searching", in_match: "In match", online: "Online", offline: "Offline" };
const PF_PILOT = /^[1-9][0-9]{0,9}$/;
function pfPilotNumber(v) { const s = String(v ?? ""); return PF_PILOT.test(s) ? s : ""; }
// [2026-12-17 profile] Friend ID of a card on this Client, or the pilot the click already carried (Friends, Teams, Match history).
function pfPilotRow(id) {
  if (!id) return null;
  const code = el("code", { text: id, translate: "no" });
  const note = el("span", { class: "pfx-copynote", role: "status" });
  const btn = el("button", { type: "button", class: "ghost pfx-copy", text: "Copy", "aria-label": "Copy Friend ID" });
  btn.addEventListener("click", async () => {
    note.textContent = "";
    try {
      await navigator.clipboard.writeText(id);
      note.textContent = "Copied.";
    } catch {
      note.textContent = "Couldn't copy here; select it and copy by hand.";
      try {
        const range = document.createRange(); range.selectNodeContents(code);
        const sel = window.getSelection(); sel.removeAllRanges(); sel.addRange(range);
      } catch { /* the number stays selected by hand */ }
    }
  });
  return el("div", { class: "pfx-idrow" }, el("span", { class: "pfx-idk", text: "Friend ID" }), code, btn, note);
}
// Relationship with one pilot, from the lists the Friends page already loads. Nothing here is guessed: a pilot that
// isn't on those lists can be asked, and a list we couldn't finish reading is an error instead of "Add friend".
async function friendLinkOf(pilot) {
  const id = String(pilot);
  const tabs = ["friends", "incoming", "outgoing", "blocked"];
  let me = 0, enabled = true, configured = true, downMsg = "";
  const hit = {};
  const read = async (tab) => {
    let pages = 1;
    for (let page = 1; page <= pages && page <= 8; page++) {
      const d = await api(`/api/card/friends?tab=${tab}&page=${page}`);
      if (!d || d.enabled === false) { enabled = false; return; }
      me = Number(d.me && d.me.friendId) || me;
      if (d.configured === false) { configured = false; return; }
      if (d.down) { downMsg = d.rejectedMessage || "The matchmaker's friend list didn't answer. Try again in a moment."; return; }
      const p = d.page;
      if (!p) return;
      pages = Number(p.totalPages) || 1;
      const row = (p.items || []).find(x => String(x.pilotId) === id);
      if (row) {
        const k = row.kind === "incoming" || row.kind === "outgoing" || row.kind === "blocked" ? row.kind : "friends";
        hit[k] = true; return;
      }
      if (!(p.items || []).length) return;
    }
    if (pages > 8) hit.unknown = true;
  };
  await Promise.all(tabs.map(read));
  if (!enabled || !configured || (me && String(me) === id)) return { hide: true };
  if (downMsg) return { error: downMsg };
  if (hit.unknown) return { error: "Couldn't check whether you're already friends." };
  const state = hit.friends ? "friends" : hit.outgoing ? "outgoing" : hit.incoming ? "incoming" : hit.blocked ? "blocked" : "none";
  return { state };
}
function pfFriendActions(pilot) {
  if (!pilot) return null;
  const row = el("div", { class: "pfx-friend" });
  const slot = el("span", { class: "pfx-friendslot" });
  const err = el("p", { class: "pfx-frienderr", role: "status" });
  row.append(slot, err);
  const tell = (btn, fn) => btn.addEventListener("click", async () => {
    btn.disabled = true; err.textContent = "";
    try { await fn(); }
    catch (e) { err.textContent = e.message || "Couldn't send that friend request."; }
    finally { if (btn.parentNode) btn.disabled = false; }
  });
  const refreshBadge = () => document.dispatchEvent(new CustomEvent("exvs2:friend-counts-refresh"));
  const paint = (state) => {
    err.textContent = "";
    if (state === "friends") slot.replaceChildren(el("span", { class: "pfx-friendstate", text: "Already friends" }));
    else if (state === "outgoing") slot.replaceChildren(el("span", { class: "pfx-friendstate", text: "Request sent" }));
    else if (state === "blocked") slot.replaceChildren(el("span", { class: "pfx-friendstate", text: "You blocked this player." }));
    else if (state === "incoming") {
      const b = el("button", { type: "button", class: "pfx-add", text: "Accept" });
      tell(b, async () => {
        const r = await api("/api/card/friends/act", { op: "accept", pilotIds: [Number(pilot)] });
        const one = r && r.results && r.results[0];
        if (one && one.ok) { paint("friends"); refreshBadge(); }
        else err.textContent = (one && one.message) || (r && r.message) || "Couldn't accept that request.";
      });
      slot.replaceChildren(el("span", { class: "pfx-friendstate", text: "Sent you a request" }), b);
    } else {
      const b = el("button", { type: "button", class: "pfx-add", text: "Add friend" });
      tell(b, async () => {
        const r = await api("/api/card/friends/request", { friendId: String(pilot) });
        if (r && r.ok && (r.result === "Sent" || r.result === "AlreadyPending")) { paint("outgoing"); return; }
        if (r && r.ok && (r.result === "BecameFriends" || r.result === "AlreadyFriends" || r.result === "Accepted")) { paint("friends"); refreshBadge(); return; }
        err.textContent = (r && r.message) || "Couldn't send that friend request.";
      });
      slot.replaceChildren(b);
    }
  };
  friendLinkOf(pilot).then(s => {
    if (!row.parentNode) return;
    if (!s || s.hide) { row.remove(); return; }
    if (s.error) { err.textContent = s.error; return; }
    paint(s.state || "none");
  }).catch(e => {
    if (!row.parentNode) return;
    if (e && (e.status === 401 || e.status === 403 || e.status === 404)) { row.remove(); return; }
    err.textContent = (e && e.message) || "Couldn't send that friend request.";
  });
  return row;
}
function pfStatus(pr) {
  if (!pr) return null;
  const room = pr.room;
  let text = PFX_STATE[pr.state] || "Online", cls = pr.state;
  if (pr.state === "online" && room) { text = "In a custom room"; cls = "room"; }
  if (pr.state === "searching" && room) text = "Searching in a custom room";
  const mode = pr.state === "searching" && pr.mode && PF_MODES[pr.mode] ? " · " + PF_MODES[pr.mode] : "";
  return el("span", { class: "pfx-status s-" + cls, title: pr.state === "offline" ? "Not on your server's player list right now." : null }, el("i", { class: "pfx-dot", "aria-hidden": "true" }), text + mode);
}
function pfJoin(pr, onJoined) {
  if (!pr?.joinable || pr.room?.kind !== "public") return null;
  const r = pr.room, msg = el("span", { class: "muted pfx-joinmsg", role: "status" });
  const btn = el("button", { type: "button", class: "pfx-join", text: "Join room" });
  btn.addEventListener("click", async () => {
    btn.disabled = true; msg.className = "muted pfx-joinmsg"; msg.textContent = "Joining…";
    try {
      await api("/api/card/rooms/join-public", { roomId: r.id });
      msg.textContent = `Joined${r.name ? ' "' + r.name + '"' : ""}. It is your room now.`; btn.hidden = true; onJoined?.();
    } catch (err) { msg.className = "bad pfx-joinmsg"; msg.textContent = err.message || "Couldn't join that room."; btn.disabled = false; }
  });
  const size = r.members != null && r.limit ? ` (${r.members}/${r.limit})` : "";
  return el("span", { class: "pfx-joinrow" }, el("span", { class: "pfx-roomname", translate: "no", text: (r.name || "Public room") + size }), btn, msg);
}
// A player named in a match: a suit picture and a name that opens their profile (a CPU, a hidden or an unknown player is plain text).
function pfWho(x) {
  const name = x.name || "";
  const open = !x.cpu && name && name !== "Hidden player";
  const label = x.cpu ? "CPU" : name || "Unknown player";
  const who = open
    ? el("button", { type: "button", class: "pfx-who", translate: "no", text: label, title: "View profile", onclick: () => openProfile({ key: x.key || "", name: x.key ? "" : name }) })
    : el("span", { class: "pfx-who plain", translate: "no", text: label });
  const pic = x.suitId && window.exvs2GamePic ? window.exvs2GamePic("suit", x.suitId, window.exvs2SuitDisplay?.(x.suitId, x.suitName) || "") : null;
  return el("span", { class: "pfx-pl" }, pic, who);
}
function profileView(p, asked, fromPilot) {
  const suitLabel = (id, nm) => window.exvs2SuitDisplay ? window.exvs2SuitDisplay(id, nm) : nm || "MS #" + id;
  const pilotId = pfPilotNumber(p && p.pilotId) || pfPilotNumber(fromPilot);
  const idRow = pfPilotRow(pilotId);
  const friend = p.mine ? null : pfFriendActions(pilotId);
  const sec = (title, ...kids) => el("section", { class: "pf-sec pfx-sec" }, el("h3", { class: "pf-title", text: title }), el("div", { class: "pf-content" }, ...kids));
  const suit = (id, nm, extra) => window.exvs2SuitPics ? window.exvs2SuitPics(id, nm || "", { compact: true, extra }) : el("span", { text: nm || "MS #" + id });
  const topFav = p.favorites?.[0] || p.topSuits?.[0] || null;
  const banner = el("header", { class: "pfx-banner" });
  if (topFav && window.exvs2GamePic) banner.append(el("span", { class: "pfx-bannerart", "aria-hidden": "true" }, pfPic(["/api/img/mobile_suits/" + Number(topFav.id) + ".webp", "/api/img/mobilesuit/" + Number(topFav.id) + "_0.webp"], "", "pfx-bgpic")));
  const face = topFav && window.exvs2GamePic ? window.exvs2GamePic("pilot", topFav.id, "") : null;
  const status = pfStatus(p.presence);
  const join = pfJoin(p.presence);
  // Native append turns a missing portrait into the text "null". Only add the face when there is one.
  if (face) banner.append(el("div", { class: "pfx-face" }, face));
  banner.append(
    el("div", { class: "pfx-id" },
      el("div", { class: "pfx-line" },
        el("h2", { class: "pf-name", translate: "no", text: p.name || asked || "Player" }),
        p.region ? regionChip(p.region) : null, profileBadge(p)),
      p.title ? el("div", { class: "pf-titletext", translate: "no", text: p.title }) : null,
      el("div", { class: "pfx-line" }, status, join),
      idRow, friend));
  if (!p.found) return [el("div", { class: "pf-head" }, el("h2", { class: "pf-name", translate: "no", text: p.name || asked || "Player" }), idRow, friend),
    el("p", { class: "muted", text: "No profile to show. This player isn't online right now." })];

  // ---- left: who they are
  const left = [];
  if (p.level || p.prestige) left.push(sec("Player level", el("div", { class: "pf-stats pfx-level" },
    p.level ? pfPic(pfPaths.level(p.level), "", "pfx-levelpic") : null,
    p.level ? el("span", { class: "pf-big", text: "Level " + p.level }) : null,
    p.prestige ? el("span", { class: "pill", text: "Prestige " + p.prestige }) : null)));
  const clsCard = (label, c) => {
    if (!c) return null;
    const spark = pfSpark(c.history, label);
    return el("div", { class: "pfx-class" },
      el("span", { class: "pfx-classlabel muted", text: label }),
      pfGrade(c),
      el("span", { class: "pfx-rate", text: c.rate != null ? "Rate " + Math.round(c.rate * 10) / 10 : "" }),
      spark);
  };
  if (p.classSolo || p.classTeam) left.push(sec("Class", el("div", { class: "pfx-classes" }, clsCard("Solo", p.classSolo), clsCard("Team", p.classTeam))));
  if (p.favorites?.length) left.push(sec("Favorite suits", el("div", { class: "pf-suits pfx-favs" }, ...p.favorites.map(f => suit(f.id, f.name)))));
  if (p.gaugeId) {
    const pic = el("span", { class: "pf-gauge" });
    const img = el("img", { src: "/api/img/gauges/" + Number(p.gaugeId) + ".webp", alt: p.gaugeName || "Gauge", loading: "lazy" });
    img.addEventListener("error", () => img.remove(), { once: true });
    pic.append(img);
    left.push(sec("Gauge", el("div", { class: "pf-stats" }, pic, el("span", { translate: p.gaugeName ? "no" : null, text: p.gaugeName || "Gauge #" + p.gaugeId }))));
  }

  // ---- right: record, versus, suits, history
  const right = [];
  if (p.record || p.streak) {
    const st = p.streak;
    right.push(sec("Record", el("div", { class: "pfx-record" },
      p.record ? el("div", { class: "pfx-big3" },
        el("div", {}, el("b", { class: "ok-t", text: String(p.record.wins) }), el("span", { class: "muted", text: "Wins" })),
        el("div", {}, el("b", { class: "bad-t", text: String(p.record.losses) }), el("span", { class: "muted", text: "Losses" })),
        el("div", {}, el("b", { text: pfPct(p.record.winRate) }), el("span", { class: "muted", text: "Win rate" }))) : null,
      st ? el("span", { class: "pill " + (st.win ? "ok" : "bad"), title: "Results in a row, newest first", text: (st.win ? "Winning streak: " : "Losing streak: ") + st.count }) : null)));
  }
  if (p.modes?.length) right.push(sec("Win rate by mode", el("div", { class: "pfx-bars" }, ...p.modes.map(m => {
    const fill = el("span", { class: "pfx-fill" });
    fill.style.width = Math.max(0, Math.min(100, Number(m.winRate) || 0)) + "%";
    return el("div", { class: "pfx-bar", title: `${m.wins} wins, ${m.losses} losses` },
      el("span", { class: "pfx-barname", text: PF_MODES[m.mode] || m.mode }),
      el("span", { class: "pfx-track" }, fill),
      el("span", { class: "pfx-barval", text: pfPct(m.winRate) }),
      el("span", { class: "muted pfx-barwl", text: `${m.wins}W ${m.losses}L` }));
  }))));
  if (p.versus || p.partner) {
    const rec = (r) => r && r.wins + r.losses > 0 ? `${r.wins}W ${r.losses}L (${pfPct(r.winRate)})` : "Not played yet";
    right.push(sec("You versus " + (p.name || "them"), el("div", { class: "pfx-vs" },
      p.versus ? el("div", { class: "pfx-vsrow" }, el("span", { class: "muted", text: "Against them" }), el("b", { text: rec(p.versus.against) })) : null,
      p.versus ? el("div", { class: "pfx-vsrow" }, el("span", { class: "muted", text: "As teammates" }), el("b", { text: rec(p.versus.together) })) : null,
      p.partner ? el("div", { class: "pfx-vsrow" }, el("span", { class: "muted", text: "Most frequent partner" }),
        el("span", {}, pfWho({ name: p.partner.name, key: p.partner.key }), el("span", { class: "muted", text: ` · ${p.partner.matches} matches, ${p.partner.wins} won` }))) : null)));
  }
  if (p.topSuits?.length) right.push(sec("Suit stats", el("div", { class: "pfx-suitgrid" }, ...p.topSuits.map(s => {
    const hasWl = s.wins != null && s.losses != null;
    const art = window.exvs2GamePic ? window.exvs2GamePic("suit", s.id, suitLabel(s.id, s.name)) : null;
    return el("div", { class: "pfx-suitcard" },
      el("div", { class: "pfx-suitart" }, art, pfCost(s.id)),
      el("div", { class: "pfx-suitname", translate: "no", text: suitLabel(s.id, s.name) }),
      el("div", { class: "muted pf-uses", text: battlesText(s.uses) }),
      pfMastery(s.uses),
      hasWl ? el("div", { class: "pfx-suitwl" }, el("span", { class: "ok-t", text: s.wins + "W" }), " ", el("span", { class: "bad-t", text: s.losses + "L" }),
        s.winRate != null ? el("b", { text: " · " + pfPct(s.winRate) }) : null) : null);
  }))));
  if (p.recent?.length) right.push(sec("Recent matches", el("ul", { class: "pf-recent pfx-recent" }, ...p.recent.map(r => {
    const foes = (r.foes || []);
    return el("li", { class: "pfx-match" },
      el("div", { class: "pfx-matchtop" },
        el("span", { class: "pill " + (r.win ? "ok" : "bad"), text: r.win ? "Win" : "Lose" }),
        el("span", { text: PF_MODES[r.mode] || r.mode }),
        r.server ? el("span", { class: "pfx-server", translate: "no", title: "Server", text: r.server }) : null,
        r.playedAt ? el("span", { class: "muted pfx-when", title: new Date(r.playedAt).toLocaleString(), text: pfRelTime(r.playedAt) }) : null),
      el("div", { class: "pfx-matchmid" },
        r.suitId ? suit(r.suitId, r.suitName) : null),
      (r.mate || foes.length) ? el("div", { class: "pfx-matchwho" },
        r.mate ? el("span", { class: "pfx-grp" }, el("span", { class: "muted", text: "With" }), pfWho(r.mate)) : null,
        foes.length ? el("span", { class: "pfx-grp" }, el("span", { class: "muted", text: "Against" }), ...foes.map(pfWho)) : null) : null);
  }))));
  const notes = [];
  // [2026-12-08 profiles] every profile is shared; a player with no summary (an older Client that doesn't send one)
  // just has no more details yet
  if (!p.shared && !p.mine) notes.push("No more details are available for this player yet.");
  notes.push("Profiles are read-only.");
  const foot = el("div", { class: "pf-notes" }, ...notes.map(t => el("p", { class: "muted", text: t })),
    p.mine ? el("p", {}, el("a", { href: "/card", text: "Edit my card" })) : null);
  const cols = el("div", { class: "pfx-cols" + (right.length ? "" : " solo") },
    el("div", { class: "pfx-left" }, ...left),
    right.length ? el("div", { class: "pfx-right" }, ...right) : null);
  return [banner, cols, foot];
}
window.exvs2OpenProfile = openProfile;
// [2026-12-13 inline profile] Loads one profile (/api/profile) and draws it with profileView, the same view the popup shows.
async function fillProfile(body, { key = "", name = "", pilot = "", label = "" } = {}) {
  try {
    const q = new URLSearchParams(); if (key) q.set("key", key); if (name) q.set("name", name);
    if (/^[1-9][0-9]{0,9}$/.test(String(pilot))) q.set("pilot", String(pilot));
    const [p] = await Promise.all([api("/api/profile?" + q.toString()), window.exvs2LoadSuitNames?.(), pfLoadPics()]);
    body.replaceChildren(...profileView(p, name || label, pilot));
  } catch (err) { body.replaceChildren(el("p", { class: "bad", text: err.message || String(err) })); }
}
// [2026-12-13 inline profile] Draws a profile straight into a page (no popup): the signed-in card's own profile with
// { mine: true } (its profile key comes from /api/card/profile-share, else its name), or any player by key / name.
// The wrapper carries the popup's "pf pfx" classes so the profile looks the same as other players see it.
async function renderProfile(host, { key = "", name = "", pilot = "", label = "", mine = false } = {}) {
  if (!host) return;
  host.classList.add("pf", "pfx", "pf-inline");
  const body = el("div", { class: "pf-body" }, el("p", { class: "muted mo-loading", text: "Loading…" }));
  host.replaceChildren(body);
  if (mine && !key) {
    try { key = (await api("/api/card/profile-share")).key || ""; } catch { /* fall back to the name */ }
    if (!key && !name) { try { name = (await api("/api/card/me")).name || ""; } catch { } }
  }
  if (!key && !name && !/^[1-9][0-9]{0,9}$/.test(String(pilot))) {
    body.replaceChildren(el("p", { class: "muted", text: "Sign in with your card on My card to see your profile here." }));
    return;
  }
  await fillProfile(body, { key, name: key ? "" : name, pilot, label });
}
window.exvs2RenderProfile = renderProfile;
window.exvs2MarkProfileLinks = markProfileLinks;

// 2026-11-19: ONE nav for every page (order and Play button the same everywhere). The static <nav> in each page is a
// fallback copy of this list; this replaces it at load. Event mode lives under Settings (and highlights Settings).
// Player pages (My card, Custom rooms, Friends, Teams, Replays, Stats) live in a left sidebar; Friends and Teams
// deep-link to the matching tabs on My card (#friends / #teams, or ?tab=).
// [2026-11-22] Game folders, Controls, Hook settings, Updates and Log are Settings sub-tabs (/settings/<tab>); Cabs stays.
// [2026-12-01] Home: what the old Client window showed (lights, Play, LM, cabs, log); the operator's start page.
// [2026-12-04] Status was retired; its cards now live on Home. Old / and /index URLs redirect there.
// [2026-12-08] Servers is the Server tab of Players now (one page, one nav item; /servers redirects there).
const TOP_NAV = [
  ["/home", "Home", true, "home"], ["/room", "Current room", false, "room"], ["/players", "Players", false, "playersrv"],
  ["/cabs", "Cabs", true, "cabs"], ["/settings", "Settings", true, "settings"],
];
// [2026-11-23] Looks: the sidebar shows a short line under each page name (and an icon; see skins.js).
const SIDE_NAV = [
  ["/card", "My card", false, "card", "Pilot profile & card"], ["/history", "Match history", false, "history", "Recent battles"],
  ["/friends", "Friends", false, "friends", "Friends & requests"], ["/friends#teams", "Teams", false, "teams", "Fixed partners"],
  ["/rooms", "Custom rooms", false, "rooms", "Private lobbies"], ["/replays", "Replays", false, "replays", "Saved battles"],
  ["/leaderboards", "Leaderboards", false, "lb", "Rankings"], ["/stats", "Stats", false, "stats", "Win rates & suits"],
];
const NAV_ALIAS = { "/servers": "/players", "/event": "/settings", "/setup": "/settings", "/index": "/home", "/": "/home", "/games": "/cabs",
  "/binds": "/settings", "/patches": "/settings", "/updates": "/settings", "/logs": "/settings" };
function navHere() {
  const path = NAV_ALIAS[location.pathname] || (/^\/(setup|settings)\//.test(location.pathname || "") ? "/settings" : location.pathname);
  if (path === "/friends" || path === "/card") {
    const q = (new URLSearchParams(location.search).get("tab") || "").toLowerCase();
    const h = (location.hash || "").replace(/^#/, "").toLowerCase();
    const t = h || q;
    if (t === "teams") return "/friends#teams";
    if (t === "friends" || t === "requests" || t === "blocked" || path === "/friends") return "/friends";
  }
  return path;
}
const SVGNS = "http://www.w3.org/2000/svg";
function navIcon(name) {
  const paths = window.exvs2Skins?.icons?.[name]; if (!paths) return null;
  const svg = document.createElementNS(SVGNS, "svg");
  svg.setAttribute("class", "i"); svg.setAttribute("viewBox", "0 0 24 24"); svg.setAttribute("aria-hidden", "true");
  svg.innerHTML = paths;   // our own static icon paths (skins.js), never page or server text
  return svg;
}
function navLink([href, text, op, icon, sub], here, side) {
  // [2026-11-23] icon + label (top bar), icon + label + short line (sidebar). Text nodes stay plain for i18n.js.
  const a = el("a", { href }, navIcon(icon), side ? el("span", {}, el("b", { text }), sub ? el("small", { text: sub }) : null) : el("span", { text }));
  if (side) a.append(el("i", { class: "sw", "aria-hidden": "true" }));
  if (op) a.setAttribute("data-op", "");
  if (href === here) { a.classList.add("on"); a.setAttribute("aria-current", "page"); }
  if (op && status && !status.operatorAccess) a.hidden = true;
  return a;
}
// [2026-11-23] Looks: the parts of the header and sidebar that differ per look (logo, decoration, readout, sidebar
// heading) come from skins.js and are redrawn live when the look changes (theme.js fires "exvs2:skin").
function skinParts() { const S = window.exvs2Skins, k = document.documentElement.getAttribute("data-skin") || "vsm"; return S?.parts?.[k] || S?.parts?.vsm || null; }
function setHtml(node, html) { if (node.dataset.html !== html) { node.innerHTML = html; node.dataset.html = html; } }
// [2026-12-06 perf] True when a block must be rebuilt: what it shows (key) differs from the last time. The status refresh (every
// 2-3 s on Home and Settings) rebuilt the same lights, health checklist, Fix buttons and versions table each time.
function drawKeyChanged(node, key) { if (!node) return false; if (node.__drawKey === key) return false; node.__drawKey = key; return true; }
function setTextIfChanged(node, text) { if (node && node.textContent !== text) node.textContent = text; }
function renderSkinChrome() {
  const top = $("header.top"), p = skinParts(); if (!top) return;
  const k = document.documentElement.getAttribute("data-skin") || "vsm";
  let deco = $(".skin-deco", top);
  if (!deco) { deco = el("div", { class: "skin-deco", "aria-hidden": "true" }); top.prepend(deco); }
  const brand = $(".brand", top);
  if (brand) {
    let logo = $(".logo", brand); if (!logo) { logo = el("span", { class: "logo" }); brand.prepend(logo); }
    logo.setAttribute("aria-hidden", "true");
    let bt = $(".bt", brand);
    if (!bt) {
      bt = el("span", { class: "bt" });
      const old = $("#srvname", brand), name = el("b", { id: "srvname", text: old ? old.textContent : "EXVS2 Client" });
      if (old) old.replaceWith(bt); else brand.append(bt);
      bt.append(name, el("small", { text: "Card server · Stand-in LM" }));
    }
    if (p) setHtml(logo, p.logo);
  }
  let hud = $(".hud", top);
  if (!hud) { hud = el("div", { class: "hud" }); top.append(hud); }
  let readout = $(".skin-hud", hud);
  if (!readout) { readout = el("div", { class: "skin-hud", "aria-hidden": "true" }); hud.prepend(readout); }
  for (const id of ["who", "themepick", "langtop"]) { const n = document.getElementById(id); if (n && n.parentNode !== hud) hud.append(n); }
  const aside = $("aside.side");
  if (aside) {
    let inner = $(".side-in", aside);
    if (!inner) { inner = el("div", { class: "side-in" }); inner.append(...[...aside.childNodes]); aside.append(inner); }
    let sdeco = $(".skin-side", aside);
    if (!sdeco) { sdeco = el("div", { class: "skin-deco skin-side", "aria-hidden": "true" }); aside.prepend(sdeco); }
    let h = $(".side-h", inner);
    if (!h) { h = el("div", { class: "side-h", "aria-hidden": "true" }); inner.prepend(h); }
    if (p) { setHtml(sdeco, p.sidedeco); if (h.dataset.title !== p.title) { h.textContent = p.title; h.dataset.title = p.title; } }   // compared by key: i18n.js may have translated the text
    $("#side-account")?.classList.add("side-foot");
  }
  if (p) { setHtml(deco, p.deco); setHtml(readout, p.hud); }
  top.dataset.skin = k;
  const pick = document.getElementById("themepick");
  if (pick && window.exvs2Theme) pick.value = window.exvs2Theme.value();
}
window.addEventListener("exvs2:skin", () => { renderSkinChrome(); renderSkinPickers(); });
// The top-bar menu: Default (id vsm) in Light / Dark / System, or one of the Gundam looks (this browser only).
function themeMenu() {
  const pick = el("select", { id: "themepick", class: "themepick", title: "Look and colors for this browser" });
  pick.setAttribute("aria-label", "Theme");
  const vsm = el("optgroup", { label: "Default", "data-i18n-attr": "label:extra.skin_vsm" });
  for (const [v, t] of [["system", "System"], ["light", "Light"], ["dark", "Dark"]]) vsm.append(el("option", { value: "vsm-" + v, text: t }));
  const gundam = el("optgroup", { label: "Gundam looks" });
  for (const [v, t] of SKIN_NAMES.slice(1)) gundam.append(el("option", { value: v, text: t, "data-i18n": "extra.skin_" + v }));
  pick.append(vsm, gundam);
  pick.value = window.exvs2Theme.value();
  pick.addEventListener("change", () => window.exvs2Theme.setValue(pick.value));
  return pick;
}
const SKIN_NAMES = [["vsm", "Default"], ["fed", "Federation"], ["zeon", "Zaku"], ["hud", "Cockpit HUD"], ["frame", "Frame Glow"], ["neo", "Zeon"]];
// <div data-skin-picker> (Settings > Language & look): the Client's default look, saved on the server
// (POST /api/op/ui-skin). Picking one here also drops this browser's own pick, so the page shows it at once.
function renderSkinPickers() {
  $$("[data-skin-picker]").forEach(box => {
    const T = window.exvs2Theme; if (!T) return;
    if (!box.dataset.built) {
      box.dataset.built = "1";
      const grid = el("div", { class: "skin-grid", role: "radiogroup", "aria-label": "Look" });
      for (const [v, t] of SKIN_NAMES) {
        const id = "skin-" + v;
        const input = el("input", { type: "radio", name: "uiskin", id, value: v });
        input.addEventListener("change", () => saveSkin(box, v));
        grid.append(el("label", { class: "skin-tile", for: id, "data-skin-tile": v }, input,
          el("span", { class: "skin-sw", "aria-hidden": "true" }, el("i"), el("i"), el("i")), el("b", { text: t, "data-i18n": "extra.skin_" + v })));
      }
      box.replaceChildren(grid,
        el("p", { class: "hint", text: "The look for every browser that hasn't picked its own in the top-bar menu. Default follows Light / Dark / System; the Gundam looks have their own colors." }),
        el("p", { class: "muted skin-own", hidden: true }),
        el("p", { class: "muted skin-msg", "aria-live": "polite" }));
    }
    const srv = T.serverSkin();
    $$("input[name=uiskin]", box).forEach(i => { i.checked = i.value === srv; });
    const own = T.ownSkin(), ownP = $(".skin-own", box);
    ownP.hidden = !own || own === srv;
    if (own && own !== srv && ownP.dataset.own !== own) { ownP.textContent = "This browser uses its own pick from the top-bar menu: " + (SKIN_NAMES.find(x => x[0] === own)?.[1] || own) + "."; ownP.dataset.own = own; }
  });
}
async function saveSkin(box, v) {
  const msg = $(".skin-msg", box);
  try {
    await api("/api/op/ui-skin", { skin: v });
    window.exvs2Theme.setServerSkin(v);
    window.exvs2Theme.setSkin(null);
    msg.textContent = "Saved.";
  } catch (e) { msg.textContent = "Couldn't save the look: " + (e.message || e); renderSkinPickers(); }
}
// [2026-11-24] Animations: Auto / On / Off. <div data-motion-picker> (Settings > Language & look) saves the Client's
// default (POST /api/op/ui-motion) and also holds this browser's own pick. theme.js applies it (window.exvs2Motion),
// motion.css / motion.js do the animating.
function motionNames() {
  const tt = (k, fb) => (window.t ? t(k) : fb);
  return [["auto", tt("extra.motion_auto", "Auto")], ["on", tt("extra.motion_on", "On")], ["off", tt("extra.motion_off", "Off")]];
}
function renderMotionPickers() {
  const M = window.exvs2Motion; if (!M) return;
  const names = motionNames();
  const tt = (k, fb) => (window.t ? t(k) : fb);
  $$("[data-motion-picker]").forEach(box => {
    if (!box.dataset.built) {
      box.dataset.built = "1";
      const grid = el("div", { class: "motion-grid", role: "radiogroup", "aria-label": tt("extra.motion_title", "Animations") });
      for (const [v, lab] of names) {
        const input = el("input", { type: "radio", name: "uimotion", id: "motion-" + v, value: v });
        input.addEventListener("change", () => saveMotion(box, v));
        grid.append(el("label", { class: "check", for: "motion-" + v }, input, " ", el("span", { "data-motion-lab": v, text: lab })));
      }
      const own = el("select", { class: "motion-own", "aria-label": tt("extra.motion_browser_title", "Animations in this browser") },
        el("option", { value: "", class: "motion-def", text: tt("extra.motion_use_default", "Use the Client's default") }),
        ...names.map(([v, lab]) => el("option", { value: v, "data-motion-lab": v, text: lab })));
      own.addEventListener("change", () => M.set(own.value || null));
      box.replaceChildren(grid,
        el("p", { class: "hint motion-hint", text: tt("extra.motion_hint", "Auto: follow this device. On: play the full animations even if the device asks to reduce motion. Off: no animation at all.") }),
        el("label", { class: "inline" }, el("span", { class: "motion-this", text: tt("extra.motion_this_browser", "This browser") }), " ", own),
        el("p", { class: "muted motion-dev", hidden: true, text: tt("extra.motion_device", "This device asks for reduced motion, so Auto uses short fades only. Choose On to play the full animations anyway.") }),
        el("p", { class: "muted motion-msg", "aria-live": "polite" }));
    }
    $$("[data-motion-lab]", box).forEach(n => {
      const v = n.getAttribute("data-motion-lab");
      const lab = names.find(x => x[0] === v);
      if (lab) n.textContent = lab[1];
    });
    const def = $(".motion-def", box); if (def) def.textContent = tt("extra.motion_use_default", "Use the Client's default");
    const hint = $(".motion-hint", box); if (hint) hint.textContent = tt("extra.motion_hint", hint.textContent);
    const th = $(".motion-this", box); if (th) th.textContent = tt("extra.motion_this_browser", th.textContent);
    const dev = $(".motion-dev", box); if (dev) dev.textContent = tt("extra.motion_device", dev.textContent);
    $$("input[name=uimotion]", box).forEach(i => { i.checked = i.value === M.server(); });
    $(".motion-own", box).value = M.own() || "";
    $(".motion-dev", box).hidden = !M.deviceReduced();
  });
}
async function saveMotion(box, v) {
  const msg = $(".motion-msg", box);
  const tt = (k, fb) => (window.t ? t(k) : fb);
  try {
    await api("/api/op/ui-motion", { motion: v });
    window.exvs2Motion.setServer(v);
    msg.textContent = "Saved.";
  } catch (e) { msg.textContent = tt("extra.motion_save_failed", "Couldn't save the animation setting: {0}").replace("{0}", e.message || e); renderMotionPickers(); }
}
window.addEventListener("exvs2:motion", () => renderMotionPickers());
function ensureShell() {
  if ($(".shell")) return;
  const shell = el("div", { class: "shell" });
  const page = el("div", { class: "page" });
  let side = $("aside.side");
  if (!side) { side = el("aside", { class: "side", "aria-label": "Player pages" }); side.append(el("nav", { class: "sidenav" })); }
  const main = $("main"), foot = $("footer");
  const anchor = main || foot;
  if (anchor) anchor.parentNode.insertBefore(shell, anchor);
  else document.body.append(shell);
  if (side.parentNode !== shell) shell.append(side);
  shell.append(page);
  if (main) page.append(main);
  if (foot) page.append(foot);
}
// [2026-12-17] Incoming friend requests, next to Friends. The count is the one the friends list already returns.
let friendIncoming = 0;
function paintFriendBadge(n) {
  friendIncoming = n > 0 ? Math.min(99, Math.floor(n)) : 0;
  const a = document.querySelector("nav.sidenav a[href='/friends']") || document.querySelector("a[href='/friends']");
  if (!a) return;
  let b = a.querySelector(".nav-badge");
  if (!friendIncoming) { b?.remove(); return; }
  if (!b) { b = el("em", { class: "nav-badge", title: "Incoming friend requests" }); a.append(b); }
  const text = String(friendIncoming);
  if (b.textContent !== text) b.textContent = text;
}
function watchFriendRequests() {
  if (watchFriendRequests.started) return;
  watchFriendRequests.started = true;
  const pull = async () => {
    try {
      const d = await api("/api/card/friends?tab=incoming&page=1");
      paintFriendBadge(d && d.enabled !== false && d.page && d.page.counts ? Number(d.page.counts.incoming) || 0 : 0);
    } catch (e) {
      if (e && (e.status === 401 || e.status === 403 || e.status === 404)) paintFriendBadge(0);
    }
  };
  document.addEventListener("exvs2:friend-counts", e => {
    const n = Number(e.detail && e.detail.incoming);
    if (Number.isFinite(n)) paintFriendBadge(n);
  });
  document.addEventListener("exvs2:friend-counts-refresh", () => { pull(); });
  if (window.pollVisible) window.pollVisible(pull, 15000, 60000);
  pull();
}
function renderNav() {
  const top = $("header.top"); if (!top) return;
  ensureShell();
  let nav = $("nav", top);
  if (!nav) { nav = el("nav"); top.append(nav); }
  let side = $("nav.sidenav") || $("aside.side nav");
  if (!side) { const wrap = $("aside.side") || el("aside", { class: "side", "aria-label": "Player pages" }); if (!wrap.parentNode) ($(".shell") || document.body).prepend(wrap); side = el("nav", { class: "sidenav" }); wrap.prepend(side); }
  const here = navHere();
  // [2026-11-22] rebuilt only when the page or operator access changed: loadStatus runs this every 3 s on Status, and
  // replacing the links each time dropped keyboard focus and hover from the nav (and re-ran the translation).
  const navKey = here + "|" + (status ? (status.operatorAccess ? "op" : "player") : "?");
  if (nav.dataset.key !== navKey) { nav.replaceChildren(...TOP_NAV.map(item => navLink(item, here, false))); nav.dataset.key = navKey; }
  if (side.dataset.key !== navKey) { side.replaceChildren(...SIDE_NAV.map(item => navLink(item, here, true))); side.dataset.key = navKey; }
  nav.classList.add("topnav");
  // [2026-11-19] item 31: Dark / Light / System in the shared bar (saved in this browser; System follows the device live).
  // [2026-11-23] Same menu, now with the looks: Default (System / Light / Dark) or a Gundam look.
  if (!$("#themepick", top) && window.exvs2Theme) {
    const pick = themeMenu();
    const who = $("#who", top); who ? who.after(pick) : top.append(pick);
  }
  if (!$("#play", top)) { const b = el("button", { type: "button", id: "play", class: "play", text: "Play" }); b.setAttribute("data-op", ""); b.hidden = true; nav.before(b); }
  renderSkinChrome();
  renderShellBar();
  renderSkinPickers();
  renderMotionPickers();
  watchFriendRequests();
  paintFriendBadge(friendIncoming);
}
// [2026-12-01] Back / Reload / Open in browser at the foot of the sidebar, only inside the Client's own window.
const SHELL_ICONS = {
  back: "<path d=\"M15 5l-7 7 7 7\"/>",
  reload: "<path d=\"M19.5 12a7.5 7.5 0 1 1-2.2-5.3\"/><path d=\"M19.5 4v4h-4\"/>",
  browser: "<path d=\"M14 4h6v6\"/><path d=\"M20 4l-9 9\"/><path d=\"M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5\"/>",
};
function shellButton(id, label, icon, run) {
  const b = el("button", { type: "button", id, class: "shellbtn", title: label, "aria-label": label });
  const svg = document.createElementNS(SVGNS, "svg");
  svg.setAttribute("class", "i"); svg.setAttribute("viewBox", "0 0 24 24"); svg.setAttribute("aria-hidden", "true");
  svg.innerHTML = SHELL_ICONS[icon];   // our own static paths, never page or server text
  b.append(svg);
  b.addEventListener("click", run);
  return b;
}
function shellOpenInBrowser() {
  return api("/api/op/client/open-browser", { path: location.pathname + location.search + location.hash }).catch(e => banner(e.message, "bad"));
}
function renderShellBar() {
  if (!SHELL) return;
  const aside = $("aside.side"); if (!aside) return;
  const inner = $(".side-in", aside) || aside;
  let bar = $("#shellbar");
  if (!bar) {
    bar = el("div", { id: "shellbar", class: "shellbar", role: "toolbar", "aria-label": "Window" },
      shellButton("shell-back", "Back (Alt+Left)", "back", () => history.back()),
      shellButton("shell-reload", "Reload (F5)", "reload", () => location.reload()),
      shellButton("shell-browser", "Open in browser", "browser", shellOpenInBrowser));
  }
  if (bar.parentNode !== inner || inner.lastElementChild !== bar) inner.append(bar);   // last: under the signed-in card
  $("#shell-browser").hidden = !!(status && !status.operatorAccess);
}
if (SHELL) document.addEventListener("keydown", e => {
  if (e.defaultPrevented) return;
  if (e.altKey && !e.ctrlKey && !e.shiftKey && e.key === "ArrowLeft") { e.preventDefault(); history.back(); }
  else if (e.key === "F5" || ((e.ctrlKey || e.metaKey) && !e.altKey && (e.key === "r" || e.key === "R"))) { e.preventDefault(); location.reload(); }
});
window.exvs2RenderNav = renderNav;
window.addEventListener("hashchange", () => renderNav());
// [2026-11-19] Declared before the first renderNav() call: renderNav reads it, and reading a `let` before its
// declaration throws (that broke every page's script, so no Save / Skip / Preview button did anything).
let status = null;
renderNav();

async function loadStatus(fresh) {
  status = await api(fresh === true ? "/api/status?fresh=1" : "/api/status");   // fresh: skip the Client's 1 s reuse (Check again)
  setTextIfChanged($("#srvname"), status.name);
  { const t = document.title.replace(/· .*$/, "· " + status.name); if (t !== document.title) document.title = t; }
  $$("[data-op]").forEach(n => n.hidden = !status.operatorAccess);
  updateWho();
  renderNav();
  if (status.signedInCard && !status.cardName) {
    try { const me = await api("/api/card/me"); status.cardName = me.name; } catch { }
    updateWho();
  }
  renderAccount();
  renderUpdateUi(status);
  if (status.restartNeeded && $("#banner")?.hidden !== false) banner("Some changes need the card server to restart.", "warn");
  // [2026-11-20] without the boot tables a cab crashes right after picking a mode on the VERSUS select screen.
  // [2026-11-22] One plain warning card with the fix in it (import from an earlier Client, or pick the file), shown on
  // every page including Setup; the full path is only in a details row. Not a toast, so a failed save can't replace it.
  if (status.tablesMissing) showTablesWarning(status.tablesMissing, status.tablesImport || []);
  else document.getElementById("tables-import")?.remove();
  if (status.operatorAccess && status.hookTest) showHookTestWarning(status.hookTest);
  else document.getElementById("hook-test-warn")?.remove();
  showModerationBanner(status.moderation);
  showBanOfflineBanner(status.banOffline);
  showIntegrityBanner(status.operatorAccess ? status.integrity : null);
  showNetcodeBanner(status.operatorAccess ? status.netcode : null);
  if (status.hookRequired && status.hookRequired.message) showHookRequiredWarning(status.hookRequired.message);
  else document.getElementById("hook-required-warn")?.remove();
  if (status.operatorAccess) showHttpsFallbackAsk(status.httpsFallbackAsk);
  else document.getElementById("https-fallback-ask")?.remove();
  if (status.operatorAccess) showHttpsReconnecting(status.httpsReconnecting);
  else document.getElementById("https-reconnecting")?.remove();
  if (status.operatorAccess) { showLanHint(status.lanHint); showLmHealth(status.lmHealth); }
  else document.getElementById("lan-hint")?.remove();
  ensurePlayButton();
  updatePlayButton(status);
  // [2026-11-19] Browse shows for every operator: the native picker on this PC, the in-page browser anywhere else.
  addBrowseButtons();
  $$(".browse, .browse-old, .browse-any").forEach(n => n.hidden = !status.operatorAccess);
  $$(".native-only").forEach(n => n.hidden = !(status.operatorAccess && status.oldServerPicker));
  const foot = $("footer");
  if (foot && status.client) {
    foot.dataset.base ??= foot.textContent;
    setTextIfChanged(foot, `${foot.dataset.base} · ${status.client.version} · game ${status.client.game}`);
  }
  return status;
}


// ---- [2026-12-02] Update notification bar + the update card -------------------------------------------------------------
// One renderer for the slim bar under the top bar (every page except Status and Updates, which show the same panel as a card,
// and never inside a Settings tab frame) and for those cards. It says what is new (Client and/or hook, with the changelog), offers
// Update / Later, names what must be closed first (cabs, the LM, other Clients), and offers "Wait until closed". It also shows the
// matchmaker's "update required to match" verdict. Everything is built with el()/textContent; nothing from the feed is HTML.
const UP_DISMISS = "exvs2.update.dismissed";
// [2026-12-04] set once an install or "go back" was accepted: the Client is closing, so the buttons stay off
const UPDATING_TEXT = "Updating, the Client will restart…";
let clientUpdating = false;
// Presses a Client install / go-back button once: it stays disabled after the Client accepts (it restarts),
// and comes back only if the Client says no (with its plain one-line reason).
async function updateOnce(btn, path, text) {
  if (clientUpdating || (btn && btn.disabled)) return;
  if (btn) btn.disabled = true;
  clientUpdating = true;
  try { await api(path, {}); banner(text || UPDATING_TEXT); if (btn) btn.textContent = "Updating…"; }
  catch (err) { clientUpdating = false; if (btn) btn.disabled = false; banner(err.message || String(err), "bad"); }
}
let upSig = "", upPoll = 0;
function upItems(u) {
  const live = ["available", "downloading", "ready", "installing", "failed"];
  const items = [];
  if (u && u.available && live.includes(u.state)) items.push({ kind: "client", label: "Client " + u.available + (u.prerelease ? " (pre-release)" : ""), notes: u.notes, state: u.state, message: u.message });
  const h = u && u.hook;
  if (h && h.available && ["available", "downloading", "ready", "installing"].includes(h.state)) items.push({ kind: "hook", label: "Hook " + h.available + (h.prerelease ? " (pre-release)" : ""), notes: h.notes, state: h.state, message: h.message });
  return items;
}
async function upApply(u, btn) {
  const hookReady = u.hook && u.hook.state === "ready", clientReady = u.state === "ready";
  if (!hookReady && !clientReady) return;
  const what = hookReady && clientReady ? "the Client and the hook" : clientReady ? "the Client" : "the hook";
  if (!confirm(`Install ${what} now? ${clientReady ? "The Client restarts. " : ""}Cabs, the LM and other Clients must be closed.`)) return;
  if (hookReady) await api("/api/op/update/hook/install", {});
  if (clientReady) { await updateOnce(btn, "/api/op/update/install"); if (clientUpdating) return; }
  else banner("Hook updated. It is used the next time a cab starts.");
  await loadStatus();
}
function renderUpdatePanel(box, st, card) {
  if (!box) return false;
  const u = st.update, items = upItems(u), compat = st.hookCompat;
  const op = !!st.operatorAccess, notify = !u || u.notify !== false;
  const key = items.map(i => i.kind + i.label).join("|") + "|" + (compat ? compat.state + compat.message : "");
  const dismissed = !card && localStorage.getItem(UP_DISMISS) === key;
  const show = (items.length > 0 && (card || notify) && !dismissed) || (!!compat && !dismissed);
  if (!show) { box.hidden = true; box.replaceChildren(); box.dataset.sig = ""; return false; }
  const bl = u && u.blockers, procs = (bl && bl.processes) || [];
  const sig = JSON.stringify([items, compat, u && u.waiting, procs, bl && bl.other, op, card, u && u.hook && u.hook.previous, clientUpdating]);
  box.hidden = false;
  if (box.dataset.sig === sig) return true;
  box.dataset.sig = sig;
  const rows = [];
  if (items.length) {
    const ready = items.some(i => i.state === "ready");
    const head = el("div", { class: "uprow" },
      el("b", { text: card ? "Update available" : "Update available:" }), el("span", { class: "upwhat", text: " " + items.map(i => i.label).join(" · ") }));
    const acts = el("div", { class: "upacts" });
    if (op && ready && !(u && u.waiting)) {
      const blocked = procs.length > 0 || !!(bl && bl.other);
      const go = el("button", { type: "button", class: "upgo", text: clientUpdating ? "Updating…" : "Update", disabled: blocked || clientUpdating });
      go.addEventListener("click", e => { const b = e.currentTarget; if (b.disabled || clientUpdating) return; upApply(u, b).catch(err => banner(err.message || String(err), "bad")); });
      acts.append(go);
      if (blocked) {
        const wt = el("button", { type: "button", class: "ghost", text: "Wait until closed" });
        wt.addEventListener("click", e => busy(e.target, async () => { await api("/api/op/update/wait", { on: true }); await loadStatus(); }));
        acts.append(wt);
      }
    }
    if (op && u && u.waiting) {
      const cn = el("button", { type: "button", class: "ghost", text: "Cancel waiting" });
      cn.addEventListener("click", e => busy(e.target, async () => { await api("/api/op/update/wait", { on: false }); await loadStatus(); }));
      acts.append(cn);
    }
    if (!card) {
      const later = el("button", { type: "button", class: "ghost uplater", text: "Later", title: "Hide this until a newer version comes out" });
      later.addEventListener("click", () => { localStorage.setItem(UP_DISMISS, key); box.hidden = true; });
      acts.append(later);
    }
    head.append(acts);
    rows.push(head);
    if (clientUpdating && !(u && u.state === "installing")) rows.push(el("p", { class: "uphint", text: UPDATING_TEXT }));
    else if (!ready) rows.push(el("p", { class: "uphint", text: items.map(i => i.message).filter(Boolean).join(" ") }));
    if (u && u.waiting) rows.push(el("p", { class: "uphint upwait", text: "Waiting: it will update by itself as soon as every cab, the LM and other Clients are closed." }));
    else if (op && ready && (procs.length || (bl && bl.other))) {
      const list = el("ul", { class: "upblock" });
      for (const p of procs) list.append(el("li", { text: p.text }));
      if (bl.other) list.append(el("li", { text: bl.other }));
      rows.push(el("p", { class: "uphint", text: "Close these first, or wait until they are closed:" }), list);
    }
    const notes = items.filter(i => i.notes);
    if (notes.length) {
      const d = el("details", { class: "upnotes" }, el("summary", { text: "What's new" }));
      for (const i of notes) d.append(el("pre", { class: "notes", text: (items.length > 1 ? i.label + "\n" : "") + i.notes }));
      if (card) d.open = true;
      rows.push(d);
    }
  }
  if (compat && !dismissed) {
    const c = el("div", { class: "upcompat" }, el("b", { text: compat.state === "conflict" ? "Hook mismatch: " : "Heads-up: " }), el("span", { text: compat.message }));
    if (!card && !items.length) {
      const x = el("button", { type: "button", class: "ghost uplater", text: "Hide" });
      x.addEventListener("click", () => { localStorage.setItem(UP_DISMISS, key); box.hidden = true; });
      c.append(x);
    }
    rows.push(c);
  }
  box.replaceChildren(...rows);
  return true;
}
// [2026-12-05 hook lock] Matchmaking pairs only cabs on the same hook build, so an old hook in a game folder gets one plain line and a
// one-click Update (installs this Client's hook in every closed cab). Not on Setup or inside frames.
function renderHookStale(st) {
  let b = document.getElementById("hookstale");
  const n = st && st.operatorAccess ? st.hookStale : null;
  const page = document.body.dataset.page || "";
  if (!n || !n.message || window.top !== window.self || ["setup", "anim-preview"].includes(page)) { b?.remove(); return; }
  if (b && b.dataset.sig === n.message + n.fix) return;
  if (!b) {
    const main = document.querySelector("main"); if (!main) return;
    b = el("section", { id: "hookstale", class: "updatebar", role: "status" });
    main.prepend(b);
  }
  b.dataset.sig = n.message + n.fix;
  const go = el("button", { type: "button", class: "upgo", text: "Update" });
  go.addEventListener("click", () => busy(go, async () => {
    if (n.fix === "updates") { location.href = "/updates.html"; return; }
    const r = await api("/api/op/hook/update-now", {});
    banner(r.message || "Online play files updated.");
    await loadStatus();
  }));
  b.replaceChildren(el("div", { class: "uprow" }, el("span", { text: n.message }), el("div", { class: "upacts" }, go)));
}
// [2026-12-05 hook lock] Before Play: when the Client or hook is out of date, ask first (Update / Play anyway). It never holds Play up:
// the check reads only cached state, and with no answer within 1.5 s the cabs start as usual. Resolves true = go ahead with Play.
async function playGate() {
  let c = null;
  try { c = await Promise.race([api("/api/op/play-check"), new Promise(r => setTimeout(() => r(null), 1500))]); } catch { c = null; }
  if (!c || !c.message) return true;
  return outOfDateDialog(c);
}
function outOfDateDialog(c) {
  return new Promise(resolve => {
    const d = el("dialog", { class: "oodlg" });
    const msg = el("p", { text: c.message });
    const acts = el("div", { class: "row" });
    let open = true;
    const done = v => { if (!open) return; open = false; d.close(); d.remove(); resolve(v); };
    if (c.fix) {
      const up = el("button", { type: "button", text: "Update" });
      up.addEventListener("click", async () => {
        if (c.fix === "updates") { done(false); location.href = "/updates.html"; return; }
        up.disabled = true; setText(up, "Updating…");
        try { const r = await api("/api/op/hook/update-now", {}); banner(r.message || "Online play files updated."); done(true); }
        catch (e) { setText(msg, e.message); up.remove(); }
      });
      acts.append(up);
    }
    const play = el("button", { type: "button", class: "ghost", text: "Play anyway" });
    play.addEventListener("click", () => done(true));
    acts.append(play);
    d.addEventListener("cancel", e => { e.preventDefault(); done(false); });
    d.append(msg, acts);
    document.body.append(d);
    d.showModal();
  });
}
function renderUpdateUi(st) {
  if (!st) return;
  showTopUpdateBanner(st);
  const page = document.body.dataset.page || "";
  const card = $("#update");                       // Status and Updates pages
  if (card) renderUpdatePanel(card, st, true);
  const bar = document.getElementById("updatebar");
  // [2026-12-10 update banner] while the big top banner shows the new Client version, the slim bar leaves the Client out
  const slim = topUpdateShown && st.update ? { ...st, update: { ...st.update, available: null } } : st;
  if (window.top !== window.self || card || ["setup", "anim-preview"].includes(page)) { bar?.remove(); }
  else {
    let b = bar;
    if (!b) {
      b = el("section", { id: "updatebar", class: "updatebar", role: "status", hidden: true });
      const main = document.querySelector("main"); if (!main) return;
      main.prepend(b);
    }
    renderUpdatePanel(b, slim, false);
  }
  renderHookStale(st);
  // while something is waiting to be applied, refresh the blockers every 5 s (cheap: one small call) so the list and "waiting" stay true
  const pending = upItems(st.update).length > 0;
  if (pending && st.operatorAccess && !upPoll) {
    upPoll = setInterval(async () => {
      try {
        const r = await api("/api/op/update");
        if (!status || !r.view) return;
        status.update = r.view; renderUpdateUi(status);
        if (!upItems(status.update).length) { clearInterval(upPoll); upPoll = 0; }
      } catch { }
    }, 5000);
  } else if (!pending && upPoll) { clearInterval(upPoll); upPoll = 0; }
}


// [2026-12-10 update banner] One big banner across the very top of every page when the start-up check (or a later check) found a
// newer Client release: "A new version of the Client is available (vX.Y.Z)", one Update button (the existing install flow) and a
// small Dismiss for this Client run only (the Client remembers it in memory, so it comes back at the next start). Copies that can't
// replace themselves (AppImage, Flatpak, AUR / distro package, developer build) get one plain line on how to update instead.
// The slim update bar below the top bar leaves the Client out while this banner shows it, so it isn't said twice.
let topUpdateShown = "";
// [2026-12-10 update banner] the start-up check finishes a few seconds after the page opens: refresh the status every 15 s (only
// while the tab shows) so the banner appears on pages that don't poll the status themselves.
let topUpdateTimer = 0;
function topUpdateLoop() {
  if (topUpdateTimer || !status || window.top !== window.self) return;
  topUpdateTimer = 1;
  window.pollVisible(async () => { try { await loadStatus(); } catch { } }, 15000, 60000);
}
// [2026-12-10] a viewer's own Dismiss: kept in sessionStorage, so it lasts for this browser tab only and is gone when the tab closes
const TOP_UPDATE_LOCAL = "exvs2.update.banner.tab-dismissed";
function topUpdateLocalDismissed(version) { try { return sessionStorage.getItem(TOP_UPDATE_LOCAL) === version; } catch { return false; } }
function topUpdateLocalDismiss(version) { try { sessionStorage.setItem(TOP_UPDATE_LOCAL, version); } catch { } }
function topUpdateHowTo(b) {
  if (b.how === "flatpak") return tx("updates.package_flatpak", "This copy is a Flatpak. Update it with: {0}", b.command || "flatpak update org.serveromega.Exvs2Client");
  if (b.how === "appimage") return tx("updates.package_appimage", "This copy is an AppImage. Download a new AppImage to update it; this file can't replace itself.");
  if (b.how === "pacman") return tx("updates.package_pacman", "This copy is the Arch / CachyOS package (AUR). Update it with: {0}", b.command || "pacman -Syu exvs2-client");
  if (b.how === "system") return tx("updates.package_system", "This copy is installed in a read-only folder. Use your system's package manager to update it.");
  return tx("extra.update_banner_dev", "This copy can't update itself. Get the new version from the release page.");
}
function placeTopUpdateBanner(box) {
  // above the page header; under the red file-check banner when that one shows
  const red = document.getElementById("integrity-banner");
  const want = red && red.parentNode === document.body ? red.nextSibling : document.body.firstChild;
  if (want !== box && (box.parentNode !== document.body || box.nextSibling !== want)) document.body.insertBefore(box, want);
}
function showTopUpdateBanner(st) {
  // [2026-12-10] everyone who opens the web UI sees the banner; only the operator gets Update and the Client-side Dismiss
  const b = st ? st.updateBanner : null;
  const op = !!(st && st.operatorAccess);
  let box = document.getElementById("top-update-banner");
  const page = document.body.dataset.page || "";
  if (!b || !b.show || (!b.version && !b.offline) || window.top !== window.self || page === "anim-preview" || (!op && !b.offline && topUpdateLocalDismissed(b.version))) {
    box?.remove(); topUpdateShown = ""; return;
  }
  if (!box) box = el("section", { id: "top-update-banner", class: "top-update-banner", role: "status", "aria-live": "polite", "data-nodirty": "" });
  placeTopUpdateBanner(box);
  const u = st.update;
  const sig = JSON.stringify([b, op, u && u.blockers, u && u.waiting, clientUpdating]);
  if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  // [2026-12-13] a Client that is out of date plays offline: say so, and it can't be dismissed (offline play still works)
  const text = el("p", { class: "top-update-text", text: b.offline
    ? (b.version ? tx("extra.update_banner_offline", "A new version of the Client is out (v{0}). Online play is off until you update. Offline play still works.", b.version)
      : tx("extra.update_banner_offline_nover", "This Client is out of date. Online play is off until you update. Offline play still works."))
    : tx("extra.update_banner_text", "A new version of the Client is available (v{0})", b.version) });
  const acts = el("div", { class: "top-update-acts" });
  const lines = [text];
  if (b.action === "update" && op) {
    const go = el("button", { type: "button", class: "top-update-go", text: clientUpdating ? tx("extra.update_banner_updating", "Updating…") : tx("extra.update_banner_button", "Update"), disabled: clientUpdating });
    go.addEventListener("click", async () => {
      if (go.disabled || clientUpdating) return;
      const ready = u && u.state === "ready";
      const q = ready ? tx("extra.update_banner_confirm", "Update to v{0} now? The Client restarts. Cabs, the LM and other Clients must be closed.", b.version)
        : tx("extra.update_banner_confirm_download", "Download and install v{0}? The Client restarts when it is installed. Cabs, the LM and other Clients must be closed.", b.version);
      if (!confirm(q)) return;
      if (ready) { await updateOnce(go, "/api/op/update/install"); return; }
      // not downloaded yet: the existing check downloads and verifies it (signed), then install it through the existing flow
      go.disabled = true; setText(go, tx("extra.update_banner_downloading", "Downloading…"));
      try {
        const st = await api("/api/op/update/check", {});
        if (st && st.state === "ready") { go.disabled = false; await updateOnce(go, "/api/op/update/install"); }
        else banner((st && st.message) || tx("extra.update_banner_not_ready", "The update isn't downloaded yet. Try again in a moment."), "warn");
      } catch (err) { banner(err.message || String(err), "bad"); }
      finally { if (!clientUpdating) { go.disabled = false; setText(go, tx("extra.update_banner_button", "Update")); } await loadStatus().catch(() => { }); }
    });
    acts.append(go);
  } else if (b.action === "updates") {
    acts.append(el("a", { class: "top-update-go", href: "/updates.html", text: tx("extra.update_banner_open_updates", "Open Updates") }));
  } else if (b.action === "wait") {
    lines.push(el("p", { class: "top-update-how", text: tx("extra.update_banner_installing", "Updating, the Client will restart…") }));
  } else if (b.action === "instructions") {
    lines.push(el("p", { class: "top-update-how", text: topUpdateHowTo(b) }));
    if (b.page) acts.append(el("a", { class: "top-update-go", href: b.page, target: "_blank", rel: "noopener noreferrer", text: tx("extra.update_banner_release_page", "Open the release page") }));
  }
  // (action "update" seen by someone who isn't the operator: just the text and their own Dismiss)
  if (b.offline) { /* no Dismiss: online play stays off until the Client is updated */ }
  else if (op) {
    const x = el("button", { type: "button", class: "top-update-dismiss", text: tx("extra.update_banner_dismiss", "Dismiss"), title: tx("extra.update_banner_dismiss_title", "Hide this until the Client starts again") });
    x.addEventListener("click", async () => {
      x.disabled = true;
      try { const r = await api("/api/op/update/banner/dismiss", { version: b.version }); if (status) { status.updateBanner = r.updateBanner; renderUpdateUi(status); } }
      catch { x.disabled = false; }
    });
    acts.append(x);
  } else {
    // not the operator: Dismiss only hides it in this browser tab (sessionStorage only, so it is gone when the tab closes), and never calls the Client
    const x = el("button", { type: "button", class: "top-update-dismiss", text: tx("extra.update_banner_dismiss", "Dismiss"), title: tx("extra.update_banner_dismiss_tab_title", "Hide this in this browser tab") });
    x.addEventListener("click", () => { topUpdateLocalDismiss(b.version); box.remove(); topUpdateShown = ""; });
    acts.append(x);
  }
  box.replaceChildren(el("div", { class: "top-update-lines" }, ...lines), acts);
  topUpdateShown = b.version;
}

// [2026-12-03] Matchmaker refused this Client's hook (RequireApprovedHook). Show the server's message as-is.
// [2026-12-06 integrity gate] One big red banner across the very top, one plain line per cab file that fails the check (game exe, hook
// file, bngrw.dll). It is drawn from the Client's own answer on every status and on its own 5 s poll. Dismiss hides the lines it shows
// right now; the Client keeps that in memory only, and shows a line again at the next fresh check that still finds the file bad (the cab
// booting, Play or any start of that cab, a Client restart) or at once for any other problem. The cab row and Play keep their warnings.
// [2026-12-07] Wrap each SHA-256 in <code> so the player can select and copy the full hash.
function integrityHashText(text) {
  const frag = document.createDocumentFragment();
  const src = String(text || "");
  const re = /([0-9A-Fa-f]{64})/g;
  let last = 0, m;
  while ((m = re.exec(src))) {
    if (m.index > last) frag.append(document.createTextNode(src.slice(last, m.index)));
    frag.append(el("code", { class: "cab-hash", text: m[1].toUpperCase(), title: m[1].toUpperCase() }));
    last = m.index + m[1].length;
  }
  if (last < src.length) frag.append(document.createTextNode(src.slice(last)));
  return frag;
}
function integrityCopyHash(btn, text) {
  const label = () => tx("common.copy", "Copy");
  const done = () => { const prev = btn.textContent; setText(btn, tx("app.copied", "Copied.").replace(/\.$/, "")); setTimeout(() => setText(btn, prev || label()), 1200); };
  try { navigator.clipboard.writeText(text).then(done).catch(() => { try { banner(tx("integrity.select_hash", "Select the hash and copy it."), "warn"); } catch { } }); }
  catch { try { banner(tx("integrity.select_hash", "Select the hash and copy it."), "warn"); } catch { } }
}
function integrityHashBit(label, value) {
  const isHash = /^[0-9A-F]{64}$/i.test(value);
  const hex = isHash ? value.toUpperCase() : value;
  const code = el("code", { class: "cab-hash", text: hex, title: isHash ? hex : "" });
  if (!isHash) return el("span", {}, label ? label + " " : "", code);
  const btn = el("button", { type: "button", class: "ghost cab-hash-copy", text: tx("common.copy", "Copy"), title: tx("integrity.copy_sha256", "Copy this SHA-256"), onclick: ev => { ev.preventDefault(); ev.stopPropagation(); integrityCopyHash(ev.currentTarget, hex); } });
  return el("span", { class: "cab-hash-bit" }, label ? label + " " : "", code, " ", btn);
}
// [2026-12-07] Under a failing cab row (Home and Cabs): relative file, found SHA-256, approved SHA-256(s). Always visible.
function fillIntegrityHashes(box, hashes) {
  if (!box) return;
  const list = Array.isArray(hashes) ? hashes.filter(h => h && (h.text || h.found || h.file || (h.approved || []).length)) : [];
  if (!list.length) { box.hidden = true; box.replaceChildren(); return; }
  const heading = el("div", { class: "cab-hashes-title", text: tx("integrity.file_hashes", "File hashes") });
  const rows = list.map(h => {
    const approved = Array.isArray(h.approved) ? h.approved : [];
    const found = h.found || tx("integrity.not_found", "Not found");
    const isHash = /^[0-9A-F]{64}$/i.test(found);
    const foundBit = isHash ? integrityHashBit(tx("integrity.found", "Found"), found.toUpperCase()) : el("span", { text: found });
    const parts = [foundBit];
    approved.forEach((a, i) => parts.push(el("span", { text: i === 0 ? " · " + tx("integrity.approved", "Approved") + " " : ", " }), integrityHashBit("", a)));
    return el("div", { class: "cab-hash-line" }, (h.file || h.label || "File") + ": ", ...parts);
  });
  box.replaceChildren(heading, ...rows);
  box.hidden = false;
}
// [2026-12-16] A ban or timeout from the matchmaker, across the top of every page. The sentence names the reason, and a
// timeout says when it ends in this browser's local time. It stays until the server says the block is gone. An older
// server (no check, no headers) leaves this empty, so play is unchanged and no ban is shown.
function moderationReason(raw) {
  const s = String(raw || "").replace(/[^\x20-\x7e]/g, " ").replace(/ +/g, " ").trim();
  if (!s) return "No reason was given.";
  const last = s.charAt(s.length - 1);
  return last === "." || last === "!" || last === "?" ? s : s + ".";
}
function moderationWhen(iso) {
  const d = new Date(iso);
  if (!iso || isNaN(d.getTime())) return "";
  const months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
  let h = d.getHours();
  const am = h < 12 ? "AM" : "PM";
  h = h % 12;
  if (h === 0) h = 12;
  const min = String(d.getMinutes()).padStart(2, "0");
  return months[d.getMonth()] + " " + d.getDate() + ", " + d.getFullYear() + ", " + h + ":" + min + " " + am;
}
function moderationLine(row) {
  if (!row) return "";
  const why = moderationReason(row.reason);
  const error = String(row.error || "");
  const kind = String(row.kind || "");
  const master = row.scope === "master" || error.indexOf("master_") === 0;
  const where = master ? " on the master server list" : "";
  const timeout = kind === "card-timeout" || error.indexOf("card_timeout") >= 0;
  const ip = kind === "ip-ban" || error.indexOf("ip_banned") >= 0;
  const card = kind === "card-ban" || error.indexOf("card_banned") >= 0;
  const tail = " Reason: " + why + " Offline play still works.";
  if (timeout) {
    const when = moderationWhen(row.until);
    const held = when ? "you are timed out" + where + " until " + when : "you are timed out" + where;
    return tx("extra.ban_timeout", "You can't play online: {0}.{1}", held, tail);
  }
  if (ip) return tx("extra.ban_ip", "You can't play online: this PC's connection is banned{0}.{1}", where, tail);
  if (card) return tx("extra.ban_card", "You can't play online: this card is banned{0}.{1}", where, tail);
  const text = String(row.text || "").trim();
  return text;
}
function showModerationBanner(view) {
  const rows = (view && view.blocked && view.lines) || [];
  let box = document.getElementById("moderation-banner");
  const page = document.body.dataset.page || "";
  if (!rows.length || window.top !== window.self || page === "anim-preview") { box?.remove(); return; }
  const lines = rows.map(moderationLine).filter(Boolean);
  if (!lines.length) { box?.remove(); return; }
  const sig = lines.join("\n");
  if (!box) box = el("section", { id: "moderation-banner", class: "moderation-banner", role: "alert", "aria-live": "assertive", "data-nodirty": "" });
  if (box.parentNode !== document.body || document.body.firstChild !== box) document.body.insertBefore(box, document.body.firstChild);
  if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  box.replaceChildren(el("div", { class: "moderation-lines" }, ...lines.map(t => el("p", { text: t }))));
}
function placeUnderModeration(box) {
  const ban = document.getElementById("ban-offline-banner");
  const mod = document.getElementById("moderation-banner");
  const after = ban && ban.parentNode === document.body ? ban : (mod && mod.parentNode === document.body ? mod : null);
  if (box.parentNode === document.body && box.previousSibling === after) return;
  document.body.insertBefore(box, after ? after.nextSibling : document.body.firstChild);
}
function showIntegrityBanner(view) {
  const items = (view && view.items) || ((view && view.lines) || []).map(text => ({ key: "", text }));
  let box = document.getElementById("integrity-banner");
  if (!items.length) { box?.remove(); return; }
  const sig = items.map(i => i.key + "\t" + i.text + "\t" + (i.approvedLine || "")).join("\n");
  if (!box) box = el("section", { id: "integrity-banner", class: "integrity-banner", role: "alert", "data-nodirty": "" });
  placeUnderModeration(box);
  const want = items.length + items.filter(i => i.approvedLine).length;
  if (box.dataset.sig === sig && box.querySelectorAll("p").length === want) return;
  box.dataset.sig = sig;
  const dismiss = el("button", { type: "button", class: "integrity-dismiss", text: "Dismiss", title: "Hide this warning for now. It comes back if the file is still wrong the next time it is checked." });
  dismiss.addEventListener("click", async () => {
    const keys = items.map(i => i.key).filter(Boolean);
    dismiss.disabled = true;
    try { showIntegrityBanner(await api("/api/op/integrity/dismiss", { keys })); }
    catch { dismiss.disabled = false; }
  });
  const nodes = [];
  for (const i of items) {
    const main = el("p");
    main.append(integrityHashText(i.text));
    nodes.push(main);
    if (i.approvedLine) {
      const sub = el("p", { class: "integrity-approved" });
      sub.append(integrityHashText(i.approvedLine));
      nodes.push(sub);
    }
  }
  box.replaceChildren(el("div", { class: "integrity-lines" }, ...nodes), dismiss);
}
// [2026-12-15] Offline cab mode for netcode: one big red banner at the very top (under the file-check banner) for each cab whose netcode
// settings aren't the standard settings. It names each setting, the cab's value and the standard value, and says how to fix it in one line.
// No Dismiss: it goes away by itself once the settings match (the Client puts them back when the cab starts or the Client restarts).
// Ban offline cab mode: one big red banner while the matchmaker says this card or this PC is banned.
// Independent of the netcode banner: clearing one does not hide the other.
function showBanOfflineBanner(view) {
  const text = view && String(view.text || "").trim();
  let box = document.getElementById("ban-offline-banner");
  const page = document.body.dataset.page || "";
  if (!text || window.top !== window.self || page === "anim-preview") { box?.remove(); return; }
  if (!box) box = el("section", { id: "ban-offline-banner", class: "integrity-banner ban-offline-banner", role: "alert", "aria-live": "assertive", "data-nodirty": "" });
  const mod = document.getElementById("moderation-banner");
  const want = mod && mod.parentNode === document.body ? mod.nextSibling : document.body.firstChild;
  if (box.parentNode !== document.body || (box !== want && box.previousSibling !== mod)) document.body.insertBefore(box, want);
  if (box.dataset.sig === text) return;
  box.dataset.sig = text;
  box.replaceChildren(el("div", { class: "integrity-lines" }, el("p", { text })));
}
function showNetcodeBanner(view) {
  const cabs = (view && view.cabs) || [];
  let box = document.getElementById("netcode-banner");
  if (!cabs.length) { box?.remove(); return; }
  const sig = JSON.stringify(cabs);
  const red = document.getElementById("integrity-banner");
  const want = red && red.parentNode === document.body ? red.nextSibling : document.body.firstChild;
  if (!box) box = el("section", { id: "netcode-banner", class: "integrity-banner netcode-banner", role: "alert", "data-nodirty": "" });
  if (box.parentNode !== document.body || (box !== want && box.previousSibling !== red)) document.body.insertBefore(box, want);
  if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  const nodes = [];
  for (const c of cabs) {
    nodes.push(el("p", { class: "netcode-heading", text: c.heading }));
    const rows = (c.items || []).map(i => el("li", {},
      el("b", { text: i.setting }), document.createTextNode(": yours is "), el("b", { class: "netcode-yours", text: i.current }),
      document.createTextNode(", the standard is "), el("b", { text: i.standard }), document.createTextNode("."),
      el("span", { class: "netcode-key", text: " (" + i.key + ")" })));
    if (rows.length) nodes.push(el("ul", { class: "netcode-list" }, ...rows));
    nodes.push(el("p", { class: "netcode-fix", text: c.fix }));
  }
  box.replaceChildren(el("div", { class: "integrity-lines" }, ...nodes));
}
let integrityTimer = 0;
function integrityLoop() {
  if (integrityTimer || !status?.operatorAccess) return;
  integrityTimer = 1;
  window.pollVisible(async () => {
    if (!status?.operatorAccess) return;
    try { showIntegrityBanner(await api("/api/op/integrity")); } catch { }
    try { showNetcodeBanner(await api("/api/op/netcode")); } catch { }
  }, 5000);
}

// [2026-12-10 team-up status] One plain line per card that waits for its tag-team partner, and one "please update" line when the
// matchmaker says this cab can't take part in every room. Fed by GET /api/op/teamup (every few seconds while the tab shows).
// Nothing is shown (and nothing is polled for players who aren't the operator) when there is nothing to say.
const TEAMUP_TEXT = {
  partner_in_team_up: ["extra.teamup_partner_in_team_up", "Your partner is waiting in Team Up. Leave this search and join them there."],
  partner_not_searching: ["extra.teamup_waiting_partner", "Waiting for your partner to start searching"],
  partner_other_mode: ["extra.teamup_other_mode", "Your partner is searching in a different mode. Pick the same mode to pair up."],
  paired: ["extra.teamup_paired", "Partner found. You're paired up."],
  // [2026-12-14] shown while searching when the netcode settings differ from the defaults (own cab, from its files) or the matchmaker says some players are kept apart for it
  own_netcode_differs: ["extra.netcode_search_differs", "Your netcode settings aren't the defaults, so you may not find other players. Close the game and start it again from the Client to fix them."],
  own_netcode_unlocked: ["extra.netcode_search_unlocked", "Your netcode settings are unlocked and differ from the defaults, so you may not find other players. Lock them again under Advanced."],
  kept_apart_netcode: ["extra.netcode_search_kept_apart", "Some players can't be matched with you because their netcode settings differ from yours. They need to restart their game from the Client."],
};
function teamUpLineText(state, card, many) {
  const row = TEAMUP_TEXT[state];
  if (!row) return "";
  const line = tx(row[0], row[1]);
  return many && card ? tx("extra.teamup_card_line", "{0}: {1}", card, line) : line;
}
function showTeamUpStatus(view) {
  const lines = view && Array.isArray(view.lines) ? view.lines : [];
  const many = lines.length > 1;
  const texts = lines.map(l => teamUpLineText(l.state, l.card, many)).filter(Boolean);
  const id = "teamup-status";
  if (!texts.length) { document.getElementById(id)?.remove(); }
  else {
    let box = document.getElementById(id);
    if (!box) {
      box = el("section", { id, class: "banner", role: "status", "aria-live": "polite" });
      const bannerEl = document.getElementById("banner");
      (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
    }
    const sig = texts.join("\n");
    if (box.dataset.sig !== sig) { box.dataset.sig = sig; box.replaceChildren(...texts.map(t => el("p", { text: t }))); }
  }
  const uid = "update-needed-warn";
  if (!view || !view.update) { document.getElementById(uid)?.remove(); return; }
  let ub = document.getElementById(uid);
  if (!ub) {
    ub = el("section", { id: uid, class: "banner warn", role: "status" });
    const go = el("button", { type: "button", class: "ghost", text: tx("extra.teamup_update_button", "Update") });
    go.addEventListener("click", () => { location.href = "/updates.html"; });
    ub.append(el("p", { text: tx("extra.teamup_update_needed", "Your setup is out of date and can't connect to some players. Please update the Client.") }), el("div", { class: "row" }, go));
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(ub, bannerEl ? bannerEl.nextSibling : null);
  }
}
let teamUpTimer = 0;
function teamUpLoop() {
  if (teamUpTimer || !status?.operatorAccess) return;
  teamUpTimer = 1;
  window.pollVisible(async () => {
    if (!status?.operatorAccess) { showTeamUpStatus(null); return; }
    try { showTeamUpStatus(await api("/api/op/teamup")); } catch { }
  }, 5000, 15000);
  api("/api/op/teamup").then(showTeamUpStatus).catch(() => { });
}

function showHookRequiredWarning(message) {
  const text = (message || "").trim();
  if (!text) { document.getElementById("hook-required-warn")?.remove(); return; }
  let box = document.getElementById("hook-required-warn");
  if (!box) {
    box = el("section", { id: "hook-required-warn", class: "banner warn", role: "status" });
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  }
  box.replaceChildren(el("p", { text }));
}
// Auto HTTPS stayed down: ask before using plain HTTP. Stays until the player chooses; a poll keeps it in view on every page.
function showHttpsFallbackAsk(ask) {
  const id = "https-fallback-ask";
  if (!ask || !ask.id || !ask.message) { document.getElementById(id)?.remove(); return; }
  let box = document.getElementById(id);
  if (!box) {
    box = el("section", { id, class: "banner warn", role: "alertdialog", "aria-live": "polite" });
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  }
  const msg = String(ask.message);
  const sig = ask.id + "\n" + msg;
  if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  const go = el("button", { type: "button", text: tx("extra.connect_anyway", "Connect anyway") });
  const later = el("button", { type: "button", class: "ghost", text: tx("extra.not_now", "Not now") });
  const answer = anyway => busy(anyway ? go : later, async () => {
    const r = await api("/api/op/servers/" + encodeURIComponent(ask.id) + "/https-fallback", { anyway: anyway ? "true" : "false" });
    if (status) status.httpsFallbackAsk = r.httpsFallbackAsk || null;
    showHttpsFallbackAsk(r.httpsFallbackAsk);
    if (r.httpsNote) banner(r.httpsNote, anyway ? "warn" : "");
  });
  go.addEventListener("click", () => answer(true));
  later.addEventListener("click", () => answer(false));
  box.replaceChildren(el("p", { text: msg }), el("div", { class: "row" }, go, later));
}
// A saved HTTPS server is not answering for a passing reason (restart, timeout, reset): one plain line, no choice to make.
function showHttpsReconnecting(text) {
  const id = "https-reconnecting";
  if (!text || document.getElementById("https-fallback-ask")) { document.getElementById(id)?.remove(); return; }
  if (document.getElementById(id)) return;
  const box = el("section", { id, class: "banner", role: "status", "aria-live": "polite" });
  const bannerEl = document.getElementById("banner");
  (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  box.replaceChildren(el("p", { text: tx("extra.reconnecting", String(text)) }));
}
function watchHttpsFallbackAsk() {
  if (watchHttpsFallbackAsk.on) return;
  watchHttpsFallbackAsk.on = true;
  pollVisible(async () => {
    try {
      const s = await api("/api/status");
      if (status) status.httpsFallbackAsk = s.httpsFallbackAsk || null;
      if (s.operatorAccess) showHttpsFallbackAsk(s.httpsFallbackAsk);
      if (s.operatorAccess) showHttpsReconnecting(s.httpsReconnecting);
    } catch { }
  }, 5000);
}

function showHookTestWarning(msg) {
  let box = document.getElementById("hook-test-warn");
  if (!box) {
    box = el("section", { id: "hook-test-warn", class: "banner warn", role: "status" });
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  }
  const text = msg || "A test hook override is active (data/dev-hook-override.json). Hashes listed there may go online, and Play will not replace a cab hook whose SHA-256 is on that list.";
  if (box.dataset.msg !== text) {
    box.dataset.msg = text;
    box.replaceChildren(el("p", { "data-i18n": "hook.test_override_active", text }));
  }
}

function showTablesWarning(path, list) {
  let box = document.getElementById("tables-import");
  if (!box) {
    box = el("section", { id: "tables-import", class: "card tables-import tables-warn", role: "alert", "data-nodirty": "" });   // no style="": the CSP drops it
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  }
  // [2026-11-22] same path and list as last time: keep the box (the Status page calls this every 3 s; rebuilding it closed
  // an open folder list and reset the pick before it could be used)
  const sig = JSON.stringify([path, list.map(c => [c.path, c.name, c.written])]);
  if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  const done = async r => {
    banner(r.message || "Done.", r.tablesMissing ? "warn" : "");
    if (!r.tablesMissing) box.remove();
    await loadStatus();
  };
  const parts = [
    el("h2", { text: "Game tables file needed" }),
    el("p", { text: "This Client needs gamedata-defaults.json, the mode-select tables file (suit lists and class and rank match rules). It isn't included with the Client. Without it, cabs crash after a player picks a mode on the VERSUS select screen." }),
  ];
  const actions = el("div", { class: "row tables-actions" });
  if (list.length) {
    const pick = el("select", { "aria-label": "Earlier Client folder" },
      ...list.map(c => el("option", { value: c.path || c.name, text: c.name + (c.written ? " · " + new Date(c.written).toLocaleString() : "") })));
    const btn = el("button", { type: "button", text: "Import from an earlier Client" });
    btn.addEventListener("click", e => busy(e.target, async () => {
      const opt = pick.selectedOptions[0];
      if (!opt) return;
      if (!confirm(`Import gamedata-defaults.json from ${opt.text}? Cards and settings already in this Client stay as they are.`)) return;
      await done(await api("/api/op/data/import", { path: pick.value, name: list[pick.selectedIndex]?.name }));
    }));
    actions.append(pick, btn, el("span", { class: "muted", text: "or" }));
  } else {
    parts.push(el("p", { class: "muted", text: "No earlier Client with this file was found next to this one." }));
  }
  const file = el("input", { type: "file", accept: ".json,application/json", hidden: "" });
  const choose = el("button", { type: "button", class: list.length ? "ghost" : "", text: "Choose a gamedata-defaults.json file" });
  choose.addEventListener("click", () => file.click());
  file.addEventListener("change", () => busy(choose, async () => {
    const f = file.files[0];
    file.value = "";
    if (!f) return;
    await done(await api("/api/op/data/tables-file", { json: await f.text() }));
  }));
  actions.append(choose, file);
  parts.push(actions);
  const where = el("details", { class: "muted tables-where" }, el("summary", { text: "Where the file goes" }),
    el("code", { text: path, translate: "no" }));
  parts.push(where, el("p", { class: "muted", text: "Importing from an earlier Client also brings its cards and settings, but only if this Client doesn't have them yet." }));
  box.replaceChildren(...parts);
}

function lanFolderHint(hint, f) {
  if (!hint || !hint.any) return null;
  const bits = [];
  if (hint.addAddressCommand && (hint.folder === f.name || !hint.folder)) bits.push(el("pre", { translate: "no" }, el("code", { translate: "no", text: hint.addAddressCommand })));
  const cmds = (hint.firewall && hint.firewall.commands) || [];
  if (cmds.length) bits.push(el("pre", { translate: "no" }, el("code", { translate: "no", text: cmds.join("\n") })));
  return bits.length ? el("div", { class: "lanhint" }, ...bits) : null;
}

// [2026-11-28] The network banner can be dismissed. The dismissal is kept in this browser per cab (game folder) and per
// the exact situation it was dismissed for: that cab's IP, this PC's addresses and the other conditions in the banner. When
// any of them changes the banner shows again.
const LAN_DISMISS_KEY = "exvs2.lanHintDismissed";
const lanDismissSig = hint => JSON.stringify([hint.currentCabIp || "", hint.suggestedCabIp || "", hint.suggestedLmIp || "", hint.adapter || "", hint.localAddresses || [], !!hint.lmNeedsSecondAddress, !!hint.firewall, !!hint.noCabHello, !!hint.cabNotSeen]);
const lanDismissed = () => { try { const o = JSON.parse(localStorage.getItem(LAN_DISMISS_KEY) || "{}"); return o && typeof o === "object" && !Array.isArray(o) ? o : {}; } catch { return {}; } };

function showLanHint(hint) {
  let box = document.getElementById("lan-hint");
  if (!hint || !hint.any) { box?.remove(); return; }
  const dismissKey = hint.folder || "", dismissSig = lanDismissSig(hint);
  if (lanDismissed()[dismissKey] === dismissSig) { box?.remove(); return; }
  const sig = JSON.stringify([hint.messages, hint.addAddressCommand, hint.firewall && hint.firewall.commands, hint.suggestedCabIp, hint.suggestedLmIp, hint.useThisPcAddress, hint.noCabHello, hint.cabNotSeen, hint.title, hint.canAutoSetLmAddress]);
  if (!box) {
    box = el("section", { id: "lan-hint", class: "banner warn", role: "status" });
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  } else if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  const x = el("button", { type: "button", class: "lan-dismiss", text: "Dismiss", "data-i18n": "extra.lan_hint_dismiss", "data-i18n-attr": "title:extra.lan_hint_dismiss_title aria-label:extra.lan_hint_dismiss_title", title: "Hide this notice. It comes back if this cab's IP or this PC's addresses change." });
  x.addEventListener("click", () => {
    try { const o = lanDismissed(); o[dismissKey] = dismissSig; localStorage.setItem(LAN_DISMISS_KEY, JSON.stringify(o)); } catch { }
    document.getElementById("lan-hint")?.remove();
  });
  // [2026-12-14] A game the card server never saw is not a network change: the server sends its own short heading then.
  const parts = [x, el("b", { text: hint.title || "This PC's network needs a change before the cab can reach the LM." })];
  for (const m of hint.messages || []) parts.push(el("p", { text: m }));
  if (hint.addAddressCommand) parts.push(el("pre", { translate: "no" }, el("code", { translate: "no", text: hint.addAddressCommand })));
  if (hint.suggestedLmIp) parts.push(el("p", { class: "muted", text: "The LM's own address will be " + hint.suggestedLmIp + " after that command. Then press Start LM (or it moves itself if no cab is connected)." }));
  const cmds = (hint.firewall && hint.firewall.commands) || [];
  if (cmds.length) parts.push(el("pre", { translate: "no" }, el("code", { translate: "no", text: cmds.join("\n") })));
  if (hint.canAutoSetLmAddress) {
    // [2026-11-28] Linux: add the LM's address through NetworkManager (no sudo), keep it after a reboot, then point the cab folders' lmnfig.ini at it.
    const abtn = el("button", { type: "button", text: hint.autoSetLmAddressButton || "Set up the LM address" });
    const aout = el("div");
    abtn.addEventListener("click", () => busy(abtn, async () => {
      if (!confirm(hint.autoSetLmAddressWarning)) return;
      let r;
      try { r = await api("/api/op/lan/lm-address/apply", {}); }
      catch (e) { aout.replaceChildren(el("p", { class: "bad", text: e.message || String(e) })); return; }
      const bits = [el("p", { text: r.message })];
      if (r.detail) bits.push(el("p", { class: "muted", translate: "no", text: r.detail }));
      if (r.command) bits.push(el("pre", { translate: "no" }, el("code", { translate: "no", text: r.command })));
      aout.replaceChildren(...bits);
      banner(r.message, r.ok ? "" : "bad");
      await loadStatus();
    }));
    parts.push(el("p", { class: "muted", text: hint.autoSetLmAddressWarning }), el("div", { class: "row" }, abtn), aout);
  }
  if (hint.useThisPcAddress) {
    const btn = el("button", { type: "button", text: hint.button || "Use this PC's address" });
    const out = el("div");
    btn.addEventListener("click", () => busy(btn, async () => {
      const p = await api("/api/op/games/use-pc-ip/preview", {});
      const rows = (p.preview && p.preview.rows) || [];
      out.replaceChildren(
        el("p", { text: "Preview (files are backed up on apply):" }),
        el("ul", {}, ...rows.map(r => el("li", { text: `${r.file || ""} ${r.setting || ""}: ${r.before || "(empty)"} → ${r.after || ""}` })))
      );
      if (!rows.length) { out.append(el("p", { class: "muted", text: "No file changes to apply." })); return; }
      const apply = el("button", { type: "button", text: "Apply and back up" });
      apply.addEventListener("click", () => busy(apply, async () => {
        const r = await api("/api/op/games/use-pc-ip/apply", { id: p.preview.id });
        banner(r.message || "Saved.", r.ok ? "" : "bad");
        await loadStatus();
        if (typeof draw === "function" && document.body.dataset.page === "games") { /* games page redraws on its own */ }
      }));
      out.append(apply);
    }));
    parts.push(el("div", { class: "row" }, btn), out);
  }
  box.replaceChildren(...parts);
}

function ensurePlayButton() {
  const btn = $("#play");
  if (!btn || btn.dataset.bound) return;
  btn.dataset.bound = "1";
  // [2026-11-19] Items 28/29: Play starts only the cabs ticked "with Play" (saved per folder on the server); while any
  // configured cab runs, the same button is a red Stop that closes those cabs (each by its own pid) after a confirm.
  // The card server and LM keep running.
  // [2026-11-24] Start on pointerdown so a status poll cannot replace the label between mousedown and mouseup (that
  // swallowed the first click). Immediate Starting… / Stopping… feedback; a second press or the click that follows
  // pointerdown is ignored while dataset.busy is set.
  // [2026-11-24] Play and Stop are explicit intents. Re-check live play state (and again after the confirm) so a stale
  // Stop never starts cabs and a stale Play never stops them.
  let fromPointer = false;
  const livePlaying = async () => { try { const s = await api("/api/status"); return !!(s.play && s.play.state === "playing"); } catch (err) { return null; } };
  const runPlay = async () => {
    if (btn.dataset.busy) return;
    const wantStop = btn.dataset.mode === "stop" || btn.textContent === "Stop" || btn.textContent === "Stopping…";
    btn.dataset.busy = "1";
    try {
      if (!wantStop) { setText(btn, "Starting…"); btn.disabled = true; }   // instant feedback; finally restores on a mismatch
      const playing = await livePlaying();
      if (playing === null || wantStop !== playing) { await loadStatus(); return; }
      if (wantStop) {
        if (!confirm("Stop the running cabs? Each cab is force-quit; a match in progress on them is lost. The card server and LM keep running.")) return;
        if (await livePlaying() !== true) { await loadStatus(); return; }
        setText(btn, "Stopping…");
        btn.disabled = true;
        const r = await api("/api/op/cabs/stop-all", {});
        const lines = (r.results || []).map(x => x.name + ": " + x.message);
        banner(lines.length ? lines.join(" ") : "No cab was running.", (r.results || []).some(x => !x.ok) ? "warn" : "");
      } else {
        if (!await playGate()) return;
        const r = await api("/api/op/cabs/play", {});
        const lines = (r.results || []).map(x => x.name + ": " + x.message);
        playBanner(r.results, r.notice || r.hint || (lines.length ? lines.join(" ") : "Started."), r.hint || (r.results && r.results.some(x => !x.started)) ? "warn" : "");
      }
      await loadStatus();
    } catch (e) { if (e.code === "fix_addresses") fixBanner(e.message); else banner(e.message, "bad"); }
    finally { btn.dataset.busy = ""; if (status) updatePlayButton(status); }
  };
  btn.addEventListener("pointerdown", e => { if (e.button !== 0) return; fromPointer = true; runPlay(); });
  btn.addEventListener("click", () => { if (fromPointer) { fromPointer = false; return; } runPlay(); });
}

function updatePlayButton(s) {
  const b = $("#play"); if (!b) return;
  b.hidden = !s.operatorAccess;
  if (b.dataset.busy) return;
  const st = s.play && s.play.state;
  const stop = st === "playing";
  const label = st === "starting" ? "Starting…" : stop ? "Stop" : "Play";
  setText(b, label);
  b.disabled = st === "starting";
  b.dataset.mode = stop ? "stop" : "play";
  b.classList.toggle("danger", stop);
  b.title = stop ? "Stop the running cabs (the card server and LM keep running)" : "Start the cabs ticked \"with Play\" (card server and LM first)";
  // [2026-12-06 integrity gate] a cab with a modified file: Play still starts it for local play, and says online play is off for it
  const bad = s.play && s.play.integrity;
  b.classList.toggle("integrity-bad", !!bad);
  if (bad) b.title += " — " + bad;
}

// [2026-11-19] The picker is a window of the Client program, so it can open behind the browser. After a few seconds with no
// answer, say where to look; a picker that came back at once (it never showed) or a second picker gets the server's message.
const PICKER_HINT = "The folder picker didn't open. Check behind your browser, or type the path.";
async function withPickerHint(f) {
  const t = setTimeout(() => banner("Waiting for the picker… " + PICKER_HINT.replace("didn't open", "may be open in the Client window") , "warn"), 6000);
  try { return await f(); } finally { clearTimeout(t); }
}
function pickerCancelled(r) { if (r.quick || r.busy) banner(r.message || PICKER_HINT, "warn"); else banner(""); }
// [2026-11-19] In-page path browser (the fallback when no native picker can open: another device, or the Client
// window isn't up). Lists one folder at a time from /api/op/fs/list; click folders to go in, a file (or "Use this
// folder") to pick. Resolves to the picked path, or null when closed.
function pathDialog({ mode = "dir", exts = [], start = "", title = "Choose a folder" } = {}) {
  return new Promise(resolve => {
    const d = el("dialog", { class: "pathdlg" });
    const where = el("input", { spellcheck: "false", autocomplete: "off", "aria-label": "Folder", value: start });
    const list = el("ul", { class: "pathlist" }), msg = el("p", { class: "hint" });
    const useDir = el("button", { type: "button", text: "Use this folder" });
    const close = v => { d.close(); d.remove(); resolve(v); };
    const extOk = n => !exts.length || exts.some(x => n.toLowerCase().endsWith(x));
    let cur = "";
    const go = async p => {
      msg.textContent = "Loading…";
      try {
        const r = await api("/api/op/fs/list?path=" + encodeURIComponent(p || ""));
        cur = r.path; where.value = r.path; msg.textContent = r.message || (r.truncated ? "Showing the first entries only." : "");
        useDir.disabled = !r.path || mode === "file";
        const rows = [];
        if (r.parent != null) rows.push(el("li", {}, el("button", { type: "button", class: "ghost", text: "⬆ Up", onclick: () => go(r.parent) })));
        for (const e of r.entries) {
          if (e.dir) rows.push(el("li", {}, el("button", { type: "button", class: "ghost dir", text: "📁 " + e.name, onclick: () => go(e.path) })));
          else if (mode !== "dir" && extOk(e.name)) rows.push(el("li", {}, el("button", { type: "button", class: "ghost file", text: e.name, onclick: () => close(e.path) })));
        }
        if (!rows.length) rows.push(el("li", { class: "muted", text: "Empty folder." }));
        list.replaceChildren(...rows);
      } catch (err) { msg.textContent = err.message || String(err); }
    };
    where.addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); go(where.value); } });
    useDir.addEventListener("click", () => close(cur));
    d.addEventListener("cancel", e => { e.preventDefault(); close(null); });
    d.append(el("h2", { text: title }), el("div", { class: "row" }, where, el("button", { type: "button", class: "ghost", text: "Go", onclick: () => go(where.value) })),
      list, msg, el("div", { class: "row end" }, mode === "file" ? null : useDir, el("button", { type: "button", class: "ghost", text: "Cancel", onclick: () => close(null) })));
    document.body.append(d); d.showModal();
    go(start);
  });
}
const BROWSE_KINDS = {
  dir: { mode: "dir", title: "Choose a folder" },
  db: { mode: "any", exts: [".db", ".sqlite", ".sqlite3"], title: "Choose the old card server's folder or database file" },
  json: { mode: "file", exts: [".json"], title: "Choose server.json" },
  patch: { mode: "file", exts: [], title: "Choose a patch file" },
  any: { mode: "any", title: "Choose a file or folder" },
  zip: { mode: "file", exts: [".zip"], title: "Choose a server or pictures .zip" },
  bngrw: { mode: "file", exts: [".dll"], title: "Choose a supported bngrw.dll" },
  dll: { mode: "file", exts: [".dll"], title: "Choose a supported bngrw.dll" },
};
async function browseInPage(input, kind) {
  const o = BROWSE_KINDS[kind] || BROWSE_KINDS.any;
  const p = await pathDialog({ ...o, start: input?.value || "" });
  if (p && input) { input.value = p; input.dispatchEvent(new Event("input", { bubbles: true })); input.dispatchEvent(new Event("change", { bubbles: true })); }
  return !!p;
}
// Every <input data-browse="dir|db|json|patch|any"> gets a Browse… button next to it (operators only; once).
// On the Windows Client (pathPicker), the native folder or file dialog opens; elsewhere the in-page browser is used.
function addBrowseButtons() {
  $$("input[data-browse]").forEach(inp => {
    if (inp.dataset.browseReady) return; inp.dataset.browseReady = "1";
    const b = el("button", { type: "button", class: "ghost browse-any", text: "Browse…", hidden: true });
    b.addEventListener("click", e => { e.preventDefault(); busy(b, () => browsePath(inp, inp.dataset.browse)); });
    inp.after(b);
  });
}
// Try the Client window's native picker now (don't trust a stale status.folderPicker from page load: the
// window may have appeared after Setup's first /api/status). Fall back to the in-page browser when this
// isn't the Client PC (403) or there is no window (available:false). Works in Firefox/Zen and Chromium.
async function tryNativeBrowse(call) {
  try {
    const r = await withPickerHint(call);
    if (r && r.available) return r;
  } catch (e) {
    if (e.status !== 403 && e.code !== "local_only") throw e;
  }
  return null;
}
async function browsePath(input, kind) {
  const box = typeof input === "string" ? $("#" + input) : input;
  const r = await tryNativeBrowse(() => api("/api/op/fs/browse", { kind }));
  if (!r) return browseInPage(box, kind);
  if (r.cancelled) { pickerCancelled(r); return false; }
  banner("");
  if (box) { box.value = r.path; box.dispatchEvent(new Event("input", { bubbles: true })); box.dispatchEvent(new Event("change", { bubbles: true })); }
  if (r.warning) banner(r.warning, "warn");
  return true;
}
async function browseFolder(inputId) {
  const r = await tryNativeBrowse(() => api("/api/op/games/browse", {}));
  if (!r) return browseInPage($("#" + inputId), "dir");
  if (r.cancelled) return pickerCancelled(r);
  banner("");
  const input = $("#" + inputId);
  if (input) input.value = r.path;
  if (r.warning) banner(r.warning, "warn");
}

// Old card server import: native .db file picker (or folder picker) on this PC. Elsewhere the path box is typed.
async function browseOldServer(inputId, kind) {
  const r = await tryNativeBrowse(() => api("/api/op/import/browse", { kind }));
  if (!r) return browseInPage($("#" + inputId), "db");
  if (r.cancelled) { pickerCancelled(r); return false; }
  banner("");
  const input = $("#" + inputId);
  if (input) input.value = r.path;
  if (r.warning) banner(r.warning, "warn");
  return true;
}

// [2026-12-06] Pick a bngrw.dll already on this PC (native picker on this PC, in-page browser otherwise).
async function pickCardReaderFile() {
  const r = await tryNativeBrowse(() => api("/api/op/fs/browse", { kind: "bngrw" }));
  if (r) {
    if (r.cancelled) { pickerCancelled(r); return null; }
    return r.path || null;
  }
  return await pathDialog({ mode: "file", exts: [".dll"], title: "Choose a supported bngrw.dll" });
}

// [2026-12-06] Cab-row actions: use a supported card reader already on this PC, or restore the player's own file.
function fillCardReaderActions(host, id, info, refresh) {
  if (!host) return;
  const o = info || {};
  if (!o.needed && !o.canRestore) { host.hidden = true; host.replaceChildren(); return; }
  host.hidden = false;
  const kids = [];
  if (o.needed) {
    const use = el("button", { type: "button", class: "ghost", text: "Use an allowed card reader", title: "Copy a supported bngrw.dll from another game folder on this PC. Your current file is backed up first." });
    use.addEventListener("click", ev => { ev.stopPropagation(); busy(use, async () => {
      if (!confirm("Use a supported card reader in this folder? Your current one is backed up and can be restored. Card files in this folder are left as they are.")) return;
      const r = await api("/api/op/card-reader/swap", { folder: id });
      banner(r.message || "Done.", r.ok ? "" : "warn");
      if (refresh) await refresh();
    }); });
    const pick = el("button", { type: "button", class: "ghost", text: "Choose a file…", title: "Pick a supported bngrw.dll already on this PC. Your current file is backed up first." });
    pick.addEventListener("click", ev => { ev.stopPropagation(); busy(pick, async () => {
      const path = await pickCardReaderFile();
      if (!path) return;
      if (!confirm("Use this file as the card reader in this folder? Your current one is backed up and can be restored. Card files in this folder are left as they are.")) return;
      const r = await api("/api/op/card-reader/swap", { folder: id, path });
      banner(r.message || "Done.", r.ok ? "" : "warn");
      if (refresh) await refresh();
    }); });
    kids.push(use, pick);
  }
  if (o.canRestore) {
    const rest = el("button", { type: "button", class: "ghost", text: "Restore my card reader", title: "Put your original bngrw.dll back. The one in use now is backed up first." });
    rest.addEventListener("click", ev => { ev.stopPropagation(); busy(rest, async () => {
      if (!confirm("Put your original card reader back? The one in use now is backed up first. Card files in this folder are left as they are.")) return;
      const r = await api("/api/op/card-reader/restore", { folder: id });
      banner(r.message || "Done.", r.ok ? "" : "warn");
      if (refresh) await refresh();
    }); });
    kids.push(rest);
  }
  host.replaceChildren(...kids);
}

// Matchmaking address + port (the matchmaking step). The port box (default 28090) is used when the address has no port
// and no http(s):// in it; a full URL is kept exactly as typed.
function joinMatchUrl(addr, port) {
  addr = (addr || "").trim(); if (!addr) return "";
  if (addr.includes("://")) return addr;
  const hostPart = addr.split("/")[0];
  const hasPort = hostPart.startsWith("[") ? /\]:\d+$/.test(hostPart) : /:\d+$/.test(hostPart);
  if (hasPort) return addr;
  const p = +port || 28090, rest = addr.slice(hostPart.length);
  return `${hostPart}:${p}${rest}`;
}
function splitMatchUrl(url) {
  if (!url) return { addr: "", port: 28090 };
  try {
    const u = new URL(url);
    if ((u.protocol === "http:" || u.protocol === "https:") && (u.pathname === "/match" || u.pathname === "/") && !u.search) {
      if (u.protocol === "https:") {
        const port = u.port || "443";
        return { addr: "https://" + u.hostname + (u.port ? ":" + u.port : ""), port: +port };
      }
      if (u.port) return { addr: u.hostname, port: +u.port };
    }
  } catch { }
  return { addr: url, port: 28090 };
}

// "Import from old card server" (setup step and Settings). Preview first; Import is enabled only for the previewed
// path and options. Everything shown comes from the server already masked (names and counts, never ids or secrets).
function importPanel({ setup = false, onDone = null } = {}) {
  if (!$("#imppath")) return;
  let previewed = null, previewOk = false, ready = null;
  // [2026-11-20] Import is on only when the preview found cards AND every "when you can import" row is green.
  const goWhy = (() => { let p = $("#impgowhy"); if (!p) { p = el("p", { id: "impgowhy", class: "impgo-why", role: "status" }); $("#impgo").closest(".row").after(p); } return p; })();
  const gate = () => {
    const blocked = ready && !ready.ok;
    $("#impgo").disabled = !previewOk || !!blocked || !ready;
    goWhy.className = "impgo-why" + (!blocked && previewOk && ready ? " ok" : "");
    goWhy.textContent = blocked ? "Import is off: " + (ready.reason || "see “When you can import”.") : !previewOk ? "Press Preview first; Import turns on after a preview that finds cards." : !ready ? "Checking whether an import can run…" : "Ready to import.";
  };
  const drawReady = r => {
    ready = r; const ul = $("#impchecks"); if (!ul) return gate();
    ul.replaceChildren(...r.checks.map(c => el("div", { class: "chk " + (c.ok ? "ok" : "bad"), role: "listitem", "data-id": c.id },
      el("span", c.ok || c.retryInSeconds == null ? { class: "mark", "aria-hidden": "true" } : { class: "mark time", "data-s": c.retryInSeconds + "s", "aria-hidden": "true" }),
      el("span", {}, el("b", { text: c.label }), el("small", { text: c.detail })))));
    const note = $("#impreqnote"); if (note) note.textContent = `A closed cab is still counted by the LM for ${r.idleSeconds} s after its last packet (Settings › LM idle timeout). Import turns on by itself when every row is OK.`;
    gate();
  };
  // [2026-12-06 perf] The checklist is only redrawn when the answer changed, and an idle page asks less often: every 2 s at
  // first, then 4 s once the answer has stayed the same for a while. A countdown row (retryInSeconds) keeps the fast rate. Any
  // click, key press, focus or coming back to the tab asks again at once and goes back to every 2 s.
  let readyTimer = 0, readyQuiet = 0, readyKey = null, readyBusy = false, readyLast = 0;
  const pollReady = async () => {
    clearTimeout(readyTimer);
    if (!document.body.contains($("#impgo"))) return;
    if (!document.hidden && !readyBusy) {
      readyBusy = true; readyLast = Date.now();
      try {
        const r = await api("/api/op/import/ready"), k = JSON.stringify(r);
        if (k !== readyKey || !ready) { readyKey = k; drawReady(r); readyQuiet = 0; }
        else if (!r.checks.some(c => c.retryInSeconds != null)) readyQuiet++; else readyQuiet = 0;
      } catch { } finally { readyBusy = false; }
    }
    readyTimer = setTimeout(pollReady, readyQuiet >= 4 ? 4000 : 2000);
  };
  const kickReady = () => { readyQuiet = 0; if (Date.now() - readyLast > 1000) pollReady(); else { clearTimeout(readyTimer); readyTimer = setTimeout(pollReady, 2000); } };
  ["pointerdown", "keydown"].forEach(ev => document.addEventListener(ev, kickReady, true));
  document.addEventListener("visibilitychange", () => { if (!document.hidden) kickReady(); });
  window.addEventListener("focus", kickReady);
  pollReady();
  const req = () => ({ path: val("imppath"), serverId: val("impid") ? +val("impid") : null, oldConfig: val("impcfg") || null, overwrite: $("#impover").checked });
  const key = () => JSON.stringify(req());
  const invalidate = () => { previewed = null; previewOk = false; gate(); };
  ["imppath", "impid", "impcfg", "impover"].forEach(id => $("#" + id).addEventListener("input", invalidate));
  $("#impover").addEventListener("change", invalidate);
  $("#impoverhint").textContent = setup ? "(during setup any card can be replaced; normally cards are skipped)" : "(after setup this only refreshes cards an earlier import made that nobody has played since)";
  // Native API can't pick a folder and a .db in one dialog: Browse… opens the folder picker (the usual case);
  // "Pick a database file…" is the file dialog. A typed .db path in the box still works. Off this PC, Browse… uses the in-page browser (folder or .db).
  $("#impbrowse")?.addEventListener("click", e => busy(e.target, async () => { if (await browseOldServer("imppath", "folder")) invalidate(); }));
  $("#impbrowsedir")?.addEventListener("click", e => busy(e.target, async () => { if (await browseOldServer("imppath", "file")) invalidate(); }));
  const n = (label, v) => el("span", {}, label + ": ", el("b", { text: String(v) }));
  const draw = (r) => {
    const o = $("#impout"); o.hidden = false; o.replaceChildren();
    o.append(el("p", {}, el("b", { text: r.dryRun ? "Preview: nothing has been written yet." : "Import finished." }),
      ` ${r.sourceFile} · ${r.format || (r.kind === "this-server" ? "an earlier build of this Client" : "previous card server")}` + (r.serverId != null ? ` · ServerId ${r.serverId} (${r.serverIdFrom})` : "")));
    // [2026-11-20] Your cabs' cards: in this database or not (masked to the last 4), and other folders that have them.
    if (r.cabCards?.length) {
      const miss = r.cabCards.filter(c => !c.found);
      o.append(el("p", { class: "banner " + (miss.length ? "bad" : ""), text: miss.length
        ? `Your cab's card ${miss.map(c => c.code + " (" + c.cab + ")").join(", ")} is NOT in this database. Importing it won't make that card work.` + (r.otherFolders?.length ? " These folders have it:" : " No other old server folder next to this one has it either.")
        : `Your cab's card${r.cabCards.length > 1 ? "s are" : " is"} in this database: ${r.cabCards.map(c => c.code + " (" + c.cab + ")").join(", ")}.` }));
      if (miss.length && r.otherFolders?.length) o.append(el("ul", { class: "impother" }, r.otherFolders.map(f => el("li", {},
        el("button", { type: "button", class: "ghost small", text: "Use this folder", onclick: () => { $("#imppath").value = f.path; invalidate(); $("#imppreview").click(); } }), " ",
        el("code", { text: f.path }), ` · ${f.cards} card(s)` + (f.serverId != null ? ` · ServerId ${f.serverId}` : "") + ` · has ${f.has.join(", ")}`))));
    }
    if (r.cardList?.length) o.append(el("details", { class: "impcards", open: r.cardList.length <= 12 }, el("summary", { text: `Cards in this database (${r.cards}${r.cards > r.cardList.length ? ", first " + r.cardList.length + " shown" : ""})` }),
      el("table", {}, el("thead", {}, el("tr", {}, el("th", { text: "Name" }), el("th", { text: "Access code" }), el("th", { text: "ServerId" }))),
        el("tbody", {}, r.cardList.map(c => el("tr", {}, el("td", { text: c.name }), el("td", { class: "code", text: c.code }), el("td", { text: r.serverId != null ? String(r.serverId) : "?" })))))));
    o.append(el("div", { class: "nums" }, n("Cards in the old database", r.cards), n("Players with a name", r.players),
      n(r.dryRun ? "Will be imported" : "Imported", r.import), n("Already here (skipped)", r.alreadyHere - (r.overwriteRefused || 0)),
      r.overwrite || r.overwriteRefused ? n(r.dryRun ? "Will be overwritten" : "Overwritten", r.overwrite) : null,
      r.overwriteRefused ? n("Not allowed to overwrite", r.overwriteRefused) : null,
      n("Match history rows", r.battles), r.kind === "old-server" ? n("Tag teams", r.tagTeams) : null,
      r.invalid ? n("Unreadable cards", r.invalid) : null, r.pilotIdConflicts ? n("Pilot id clashes", r.pilotIdConflicts) : null,
      n("Stats check", r.parityOk ? "OK" : "MISMATCH"), n("Old database unchanged", r.originalUnchanged ? "yes" : "NO")));
    if (r.backup) o.append(el("p", { class: "hint", text: `This Client's database was backed up first (data/backups/${r.backup}). Use "Undo last import" to go back.` }));
    o.append(el("h3", { text: "What carries over" }), el("table", {}, el("thead", {}, el("tr", {}, el("th", { text: "Data" }), el("th", { text: "Rows" }), el("th", { text: "" }))),
      el("tbody", {}, r.categories.map(c => el("tr", {}, el("td", { text: c.name }), el("td", { text: String(c.rows) }),
        el("td", { class: "st-" + c.status, text: (c.status === "imported" ? "✓ imported" : c.status === "kept" ? "kept with the card (not used yet)" : c.status === "not-carried" ? "not carried over" : "missing") + (c.detail ? " · " + c.detail : "") }))))));
    if (r.conflicts.length) o.append(el("h3", { text: "Cards that are already here" }), el("ul", {}, r.conflicts.map(c =>
      el("li", { text: `${c.oldName || "(no name)"} → here as ${c.existingName || "(no name)"} [${c.hint}…]` + (r.dryRun && $("#impover").checked ? (c.canOverwrite ? " · will be overwritten" : ` · kept (${c.why})`) : c.canOverwrite ? "" : ` · ${c.why}`) }))));
    o.append(el("h3", { text: "Not carried over" }), el("ul", {}, r.notCarried.map(x => el("li", { text: x }))));
    if (r.keptNotUsed?.length) o.append(el("details", {}, el("summary", { text: `Kept with the card, not used yet (${r.keptNotUsed.length} tables)` }), el("ul", {}, r.keptNotUsed.map(x => el("li", { text: x })))));
    if (r.warnings.length) o.append(el("h3", { text: "Warnings" }), el("ul", {}, r.warnings.map(x => el("li", { text: x }))));
  };
  const undoDraw = async () => {
    const u = await api("/api/op/import/undo");
    $("#impundo").hidden = !u.available; $("#impundoinfo").hidden = !u.available;
    if (u.available) $("#impundoinfo").textContent = `Last import: ${u.summary || ""} on ${new Date(u.importedAt).toLocaleString()}.` + (u.cardsChangedSince ? ` ${u.cardsChangedSince} card(s) were played since; undo puts them back to before the import.` : "");
    return u;
  };
  // [2026-11-19] Preview always answers inside the panel: the result, why Import stays off, or the error.
  const panelMsg = (text, kind) => { const o = $("#impout"); o.hidden = false; o.replaceChildren(el("p", { class: "banner " + (kind || ""), text })); };
  $("#imppreview").addEventListener("click", e => {
    const btn = e.currentTarget;
    if (!val("imppath")) return panelMsg("Type or browse to the old card server's folder or its database file first.", "warn");
    btn.disabled = true; panelMsg("Reading a copy of the old database…", "");
    (async () => {
      try {
        // [2026-11-22] the key of what was sent, not of the boxes after the answer: a path typed while the preview ran
        // must not turn Import on for a path nobody previewed
        const sent = key(), r = await api("/api/op/import/preview", req()); draw(r);
        if (key() !== sent) { invalidate(); return; }
        previewed = sent; const can = r.import + r.overwrite > 0 && r.parityOk; previewOk = can; gate();
        const why = can ? `Ready: press Import to bring in ${r.import + r.overwrite} card(s).`
          : !r.parityOk ? "Import stays off: the stats check didn't match (see Warnings)."
          : r.alreadyHere > 0 ? "Nothing new to import: these cards were already imported."
          : "Nothing to import: no cards with a name were found in that database.";
        $("#impout").prepend(el("p", { class: "banner " + (can ? "" : "warn"), text: why }));
      } catch (err) { panelMsg("Preview failed: " + (err.message || String(err)), "bad"); }
      finally { btn.disabled = false; }
    })();
  });
  $("#impgo").addEventListener("click", e => busy(e.target, async () => {
    if (previewed !== key()) { invalidate(); return banner("Preview again first: the path or options changed.", "warn"); }
    if (!confirm("Import the cards now? This Client's database is backed up first, and the old database is not changed.")) return;
    if (ready && !ready.ok) return banner("Not now: " + (ready.reason || "see “When you can import”."), "warn");
    const r = await api("/api/op/import", { ...req(), apply: true }); draw(r); invalidate();
    banner(`Imported ${r.import} card(s)` + (r.overwrite ? `, overwrote ${r.overwrite}` : "") + "." +
      (r.freshCards ? " Your progress was imported onto a new card on this Client, so it won't clash with anyone else online. Your usual access code still signs you in to it." +
        (r.swappedCabs?.length ? " A closed cab with your old card file now uses it." : " To use it in a cab, press Swap on Cabs.") : ""));
    await undoDraw(); if (onDone) onDone(r);
  }));
  // [2026-12-06] "Link my old access codes": cards imported by an earlier build learn their old access code again
  $("#implink")?.addEventListener("click", e => busy(e.target, async () => {
    const r = await api("/api/op/import/link", req());
    const parts = [r.linked ? `Linked ${r.linked} old access code(s).` : r.unmatched ? "Nothing was linked: those old cards don't match the imported ones." : r.notImported ? "None of those cards were imported on this Client, so there is nothing to link." : "Nothing new to link: your old access codes already work."];
    if (r.linked && r.unmatched) parts.push(`${r.unmatched} card(s) couldn't be matched.`);
    if (r.swapped?.length) parts.push("A closed cab with your old card file now uses it.");
    if (r.open) parts.push("A cab with your old card file is open. Close it and press this again to give it the card.");
    banner(parts.join(" "), r.linked || !r.unmatched ? "" : "warn");
  }));
  $("#impundo").addEventListener("click", e => busy(e.target, async () => {
    const u = await undoDraw(); if (!u.available) return;
    if (!confirm("Undo the last import? This Client's database goes back to how it was before it." + (u.cardsChangedSince ? ` ${u.cardsChangedSince} card(s) played since then lose that progress.` : "") + " The current state is backed up first.")) return;
    const r = await api("/api/op/import/undo", { force: u.cardsChangedSince > 0 });
    banner(`Import undone. The state before the undo was saved as data/backups/${r.savedCurrentAs}.`); $("#impout").hidden = true; await undoDraw();
  }));
  undoDraw().catch(() => { });
}

// 2026-11-19: ONE Start/Stop LM button that follows the LM's state. Running / checking / blocked = Stop; off / error = Start.
// While a request is in flight: "Starting…" / "Stopping…" and disabled. Primary style only when it means Start.
function lmToggleView(state, pending) {
  if (pending === "start") return { label: "Starting…", action: null, primary: true, disabled: true };
  if (pending === "stop") return { label: "Stopping…", action: null, primary: false, disabled: true };
  const on = ["running", "checking", "blocked"].includes(String(state || "").toLowerCase());
  return on ? { label: "Stop LM", action: "stop", primary: false, disabled: false } : { label: "Start LM", action: "start", primary: true, disabled: false };
}

// Hub connection line for Status (and the LM line on Game folders). Local / Official / Lite / Off do not use a hub.
function hubStateText(lm) {
  if (!lm) return "";
  const mode = String(lm.mode || "").toLowerCase();
  if (mode !== "relay") return (typeof t === "function" ? t("index.hub_not_used") : "Hub: not used");
  if (lm.hub) {
    let s = typeof t === "function" ? t("index.hub_connected") : "Hub: connected";
    if (lm.hubLm) s += " · " + lm.hubLm;
    if (lm.rttMs != null && lm.rttMs !== "") s += " · " + Math.round(Number(lm.rttMs)) + " ms";
    return s;
  }
  if (lm.hubProblem) return lm.hubProblem + (String(lm.hubProblem).endsWith("no token") ? ". Add it in Settings → Stand-in LM (ask your hub operator), or pick Local LM." : "");
  return typeof t === "function" ? t("index.hub_connecting") : "Hub: connecting…";
}


// [2026-11-24] Shared player-counter tiles (Players page + Status). Updates in place so counts can tween;
// first paint snaps. Data comes from GET /api/op/servers/summary.
// [2026-12-08] opt.onPick(filter): the tiles become buttons that turn on the matching Players filter (Players page).
// In custom rooms / At the main menu come from newer matchmakers only: a dash when no server reports them.
const COUNT_FILTER = { online: "all", inMix: "mix", inClass: "classes", classPartner: "class-team", inCustom: "rooms", atMenu: "menu" };
window.exvs2MountPlayerCounts = function (host, opt = {}) {
  if (!host) return { refresh: async () => {}, stop() {} };
  if (host.dataset.countsMounted === "1") return { refresh: async () => { try { await api("/api/op/servers/summary"); } catch { } }, stop() {} };
  host.dataset.countsMounted = "1";
  const tiles = [
    ["online", "Players online", ""],
    ["inMix", "Matchmaking in Mix", ""],
    ["inClass", "Matchmaking in Class", ""],
    ["classPartner", "Searching for a partner in Class", ""],
    ["inCustom", "In custom rooms", ""],
    ["atMenu", "At the main menu", ""],
    ["searching", "Searching (all modes)", "muted"],
    ["inMatch", "Matched", "muted"],
  ];
  const noteFor = (answered) => !answered ? "No server is answering right now."
    : answered === 1 ? "On the 1 server that answered."
    : `Across ${answered} servers that answered.`;
  const ensure = () => {
    if (host.dataset.ready === "1") return;
    host.dataset.ready = "1";
    host.replaceChildren(
      ...tiles.map(([key, label, cls]) => {
        const pick = opt.onPick && COUNT_FILTER[key];
        const kids = [el("b", { "data-mo-count": "srvsum-" + label, text: "—" }), el("span", { text: label })];
        return pick
          ? el("button", { type: "button", class: "srvsum-tile pick" + (cls ? " " + cls : ""), "data-sum": key, "data-filter": pick, title: "Show only these players", onclick: () => opt.onPick(pick) }, ...kids)
          : el("div", { class: "srvsum-tile" + (cls ? " " + cls : ""), "data-sum": key,
            title: key === "inMatch" ? "The server assigned a room. Players may still be connecting or in practice; this does not confirm that a battle has started." : null }, ...kids);
      }),
      el("span", { class: "muted srvsum-note", "data-sum-note": "", text: "" }));
  };
  const paint = (j) => {
    ensure();
    for (const [key] of tiles) {
      const b = host.querySelector(`[data-sum="${key}"] b`);
      if (!b) continue;
      // classPartner is omitted by older matchmakers (and when no player list was returned): show a dash, not 0.
      if (key === "classPartner" || key === "inCustom" || key === "atMenu") b.textContent = j && j[key] != null ? String(j[key]) : "—";
      else b.textContent = String(j && j[key] != null ? j[key] : 0);
    }
    const n = host.querySelector("[data-sum-note]");
    if (n) n.textContent = noteFor(j && j.answered != null ? j.answered : 0);
  };
  let timer = 0, stopped = false;
  const refresh = async () => {
    if (stopped) return;
    try { paint(await api("/api/op/servers/summary")); }
    catch (e) { if (!host.dataset.ready) paint({ online: 0, inMix: 0, inClass: 0, searching: 0, inMatch: 0, answered: 0 }); }
  };
  const stop = () => { stopped = true; if (timer) clearInterval(timer); timer = 0; };
  refresh();
  timer = pollVisible(() => refresh(), 15000);
  return { refresh, stop };
};

// [2026-12-07] Home: one plain line per mode that has searchers, e.g. "3 of 4 players searching Mix Match", so waiting in
// practice doesn't look broken. Lines come from GET /api/op/servers/summary (searchLines). Nothing is shown (and no error)
// when the counts are unknown, the matchmaker is older, or this page isn't the operator's.
window.exvs2MountSearchLine = function (host) {
  if (!host || host.dataset.searchMounted === "1") return;
  host.dataset.searchMounted = "1";
  const paint = (j) => {
    const lines = j && Array.isArray(j.searchLines) ? j.searchLines.filter((x) => typeof x === "string" && x) : [];
    host.hidden = lines.length === 0;
    const key = lines.join("\n");
    if (host.dataset.key === key) return;   // unchanged: leave the page (and screen readers) alone
    host.dataset.key = key;
    host.replaceChildren(...lines.map((t) => el("li", { text: t })));
  };
  const refresh = async () => { try { paint(await api("/api/op/servers/summary")); } catch { paint(null); } };
  refresh();
  pollVisible(refresh, 10000);
};

const pages = {};
// [2026-12-04] Status cards now live on Home. These helpers fill Versions, the LM line, seats caption and
// operator sign-in, and bind Start/Stop LM, Restart card server and operator login (ids from the old Status page).
function drawStatusCards(s) {
  if (!s) return;
  // [2026-12-08] A status answer without the LM or matchmaking part (an older or partial reply) must not stop the
  // page with "Cannot read properties of undefined (reading 'label')": treat a missing part as empty.
  const lm = s.lm || {}, mm = s.matchmaking || {};
  const versions = $("#versions");
  if (versions && drawKeyChanged(versions, JSON.stringify([s.client, s.version, mm.label, mm.version, mm.state]))) {
    const c = s.client || {};
    versions.replaceChildren(
      el("tr", {}, el("th", { text: "This Client" }), el("td", { text: c.version || s.version || "—" })),
      el("tr", {}, el("th", { text: "Game" }), el("td", { text: (c.game || "—") + (c.gamePlaceholder ? " (automatic)" : " (set by the operator)") })),
      el("tr", {}, el("th", { text: "Matchmaking server" + (mm.label ? " · " + mm.label : "") }), el("td", { text: mm.version || (mm.state === "online" ? "not reported (older server)" : "—") })));
  }
  const lights = $("#lights") || $("#h-lights");
  if (lights && !s._skipLights && drawKeyChanged(lights, JSON.stringify([s.cardServer, lm.hubProblem, lm.state, lm.mode, lm.message, mm]))) {
    const lmDot = lm.hubProblem ? "bad" : ({ running: "ok", checking: "warn", blocked: "warn", error: "bad" }[lm.state] || "off");
    const mmDot = { online: "ok", checking: "warn", unreachable: "bad" }[mm.state] || "off";
    lights.replaceChildren(
      el("div", { class: "light" }, el("i", { class: "dot ok", "aria-hidden": "true" }), el("div", {}, el("b", { text: "Card server" }), el("span", { text: s.cardServer ? `Running on port ${s.cardServer.port ?? "?"} · ${s.cardServer.cards} card(s)` : "Card server" }))),
      el("div", { class: "light" }, el("i", { class: "dot " + lmDot, "aria-hidden": "true" }), el("div", {}, el("b", { text: lmModeTitle(lm.mode) }), el("span", { class: lm.hubProblem ? "bad" : "", text: lm.message || lm.state }))),
      el("div", { class: "light" }, el("i", { class: "dot " + mmDot, "aria-hidden": "true" }), el("div", {}, el("b", { text: "Matchmaking" + (mm.label ? " · " + mm.label : "") }), el("span", { "data-mo-count": "mm-line", text: mm.state === "online" ? `${mm.online ?? 0} online · ${mm.searching ?? 0} searching · ${mm.inMatch ?? 0} in a match${mm.version ? " · v" + mm.version : ""}` : mm.message }))));
  }
  { const ml = $("#lmmode-line"); if (ml) { ml.hidden = !lm.modeLine; ml.textContent = lm.modeLine ? lm.modeLine.text : ""; ml.className = "lmmode-line " + (lm.modeLine ? ({ single: "ok", thispc: "ok", lan: "ok", split: "bad", off: "muted" }[lm.modeLine.kind] || "muted") : ""); } }
  { const n = $("#lmnotice"); if (n) { n.hidden = !lm.networkNotice; n.textContent = lm.networkNotice || ""; } }
  const lmmsg = $("#lmmsg");
  if (lmmsg) {
    lmmsg.textContent = lm.cabs ? `${lm.cabs} cab(s) connected${lm.lanIp ? " · LM on " + lm.lanIp : ""}` : "";
    if (lm.perCab && lm.perCab.length) lmmsg.append(...lm.perCab.map(x => el("div", { class: "percab-line " + (x.state === "running" ? "ok" : x.state === "error" ? "bad" : "muted") },
      el("b", { text: x.folder + ": " }), document.createTextNode((x.state === "running" ? `Running · ${x.cabs} cab(s)` : x.message || x.state) + (x.lmIp ? " · LM on " + x.lmIp : "")))));
  }
  if ($("#seats")) $("#seats").replaceChildren(...(lm.seats?.length ? lm.seats.map(x => el("tr", {}, el("td", { text: x.label }), el("td", { text: new Date(x.since).toLocaleTimeString() })))
    : [el("tr", {}, el("td", { colspan: 2, class: "muted", text: "No cabs on the LM yet." }))]));
  const login = $("#oplogin"); if (login) login.hidden = s.operatorAccess || !s.passwordSet;
}
function bindStatusOperator() {
  if (bindStatusOperator.ready) return;
  bindStatusOperator.ready = true;
  let lmPending = null, lmState = status?.lm?.state;
  const lmButton = () => {
    const b = $("#lmtoggle"); if (!b) return;
    const v = lmToggleView(lmState, lmPending);
    b.textContent = v.label; b.disabled = v.disabled; b.dataset.action = v.action || "";
    b.classList.toggle("ghost", !v.primary);
  };
  const refresh = async () => {
    const s = await loadStatus();
    lmState = s.lm?.state;
    lmButton();
    drawStatusCards(s);
    return s;
  };
  bindStatusOperator.refresh = refresh;
  bindStatusOperator.sync = s => { lmState = s?.lm?.state; lmButton(); drawStatusCards(s); };
  if (status) { lmState = status.lm?.state; lmButton(); drawStatusCards(status); }
  $("#lmtoggle")?.addEventListener("click", async e => {
    const action = e.currentTarget.dataset.action; if (!action || lmPending) return;
    lmPending = action; lmButton();
    try { await (action === "stop" ? apiConfirm("/api/op/lm/stop") : api(`/api/op/lm/${action}`, {})); }
    catch (err) { if (err.code !== "cancelled") banner(err.message, "bad"); }
    finally { lmPending = null; try { await refresh(); } catch { lmButton(); } }
  });
  $("#csrestart")?.addEventListener("click", e => busy(e.target, async () => {
    const r = await api("/api/op/cardserver/restart-check");
    const session = r.cabSession && !(r.warnings || []).includes(r.cabSession) ? [el("li", { class: "bad", text: r.cabSession })] : []; const items = [...r.warnings.map(w => el("li", { text: w })), ...session]; $("#cswarn").replaceChildren(...items); $("#cswarn").hidden = items.length === 0; $("#csok").hidden = items.length > 0;
    $("#csgo").textContent = r.warnings.length ? "Restart anyway" : "Restart card server";
    $("#csdlg").showModal();
  }));
  $("#cscancel")?.addEventListener("click", () => $("#csdlg")?.close());
  $("#csgo")?.addEventListener("click", e => busy(e.target, async () => {
    await api("/api/op/cardserver/restart", { confirm: true }); $("#csdlg").close(); banner("Restarting the card server… this page reconnects in a few seconds.", "warn");
    await new Promise(r => setTimeout(r, 1500));
    for (let i = 0; i < 40; i++) { try { await refresh(); banner("Card server restarted."); return; } catch { await new Promise(r => setTimeout(r, 500)); } }
    banner("The card server hasn't come back yet. Check the log.", "bad");
  }));
  $("#opform")?.addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => { await api("/api/op/login", { password: $("#oppw").value }); location.reload(); }); });
}
pages.index = async () => {
  // Old Status URL: the server redirects to Home. If this page is still opened, show the same cards.
  bindStatusOperator();
  if (status.operatorAccess) window.exvs2MountPlayerCounts($("#srvsum"));
  pollVisible(async () => { (bindStatusOperator.refresh ? await bindStatusOperator.refresh() : drawStatusCards(await loadStatus())); }, 3000);
};


// [2026-11-19] Item 24: card server port (Settings and the setup wizard). Check → shows whether the port is free and which
// game folders' config.ini "Server" would move to it (each previewed and backed up on save) → Save restarts only the
// card server, then this page moves to the new address.
function mountPortEditor(box) {
  if (!box || box.dataset.bound) return; box.dataset.bound = "1";
  const input = el("input", { type: "number", min: 1024, max: 65535, "aria-label": "Card server port" });
  const out = el("div", { class: "portplan" });
  let plan = null;
  const check = () => busy(null, async () => {
    plan = await api("/api/op/settings/port?port=" + (+input.value || 0));
    const rows = plan.folders.map(f => el("label", { class: "check" }, el("input", { type: "checkbox", value: f.id, checked: f.willChange && !f.running, disabled: !f.willChange || !!f.running }),
      f.willChange ? `${f.name}: ${f.server} → ${f.newServer}` + (f.running ? " (running: close it first)" : "") : `${f.name}: ${f.server || "no address"} (not on port ${plan.current}; left as is)`));
    out.replaceChildren(
      el("p", { class: plan.free ? "" : "bad", text: plan.free ? (plan.port === plan.current ? `Port ${plan.port} is in use by this card server now.` : `Port ${plan.port} is free.`) : plan.problem }),
      ...(plan.folders.length && plan.port !== plan.current ? [el("p", { class: "muted", text: "Also point these game folders at the new port (each file is backed up first; Undo last save on Game folders puts it back):" }), ...rows] : []),
      el("button", { type: "button", disabled: !plan.free || plan.port === plan.current, onclick: e => save(e.target), text: "Save and restart the card server" }));
  });
  const save = btn => busy(btn, async () => {
    if (!confirm(`Restart the card server on port ${plan.port}? Cabs connected right now lose the card server for a few seconds.`)) return;
    const folders = [...out.querySelectorAll("input[type=checkbox]:checked")].map(i => i.value);
    const r = await apiConfirm("/api/op/settings/port", { port: plan.port, folders });
    out.replaceChildren(el("p", { text: r.message }), ...r.folderMessages.map(m => el("p", { class: "muted", text: m })));
    banner(r.message + " Moving this page there…");
    setTimeout(() => { location.href = r.webUrl.replace("127.0.0.1", location.hostname) + location.pathname + location.hash; }, 3000);
  });
  input.addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); check(); } });
  box.replaceChildren(el("div", { class: "row" }, el("label", { class: "inline" }, "Port ", input), el("button", { type: "button", class: "ghost", onclick: check, text: "Check" })), out);
  api("/api/op/settings/port").then(p => { input.value = p.current; }).catch(() => { box.hidden = true; });
}



function healthItem(i) {
  const li = el("li", { class: "health-item " + (i.level || ""), "data-id": i.id || "" });
  li.append(el("b", { text: (i.level === "ok" ? "OK" : i.level === "warn" ? "Check" : "Problem") + ": " }), i.message || "");
  return li;
}
function showLmHealth(report) {
  const card = document.getElementById("lmhealth-card");
  if (!card) return;
  if (!report) { card.hidden = true; return; }
  card.hidden = false;
  const list = document.getElementById("lmhealth");
  const msg = document.getElementById("lmhealth-msg");
  const actions = document.getElementById("lmhealth-actions");
  // [2026-12-02 item 27] One plain line (the first problem) and one Fix; the full checklist is under Details.
  const items = report.items || [];
  const first = items.find(i => i.level === "bad") || items.find(i => i.level === "warn");
  if (msg) { setTextIfChanged(msg, report.ready || !first ? "Ready to play." : first.message); const mc = first && first.level === "bad" ? "bad" : "muted"; if (msg.className !== mc) msg.className = mc; }
  if (list && drawKeyChanged(list, JSON.stringify(report.items || []))) list.replaceChildren(...(report.items || []).map(healthItem));
  if (!actions) return;
  // the buttons depend only on which fixes are offered (each click asks the Client again)
  if (!drawKeyChanged(actions, JSON.stringify([...new Set((report.items || []).map(i => i.fix).filter(Boolean))].sort()))) return;
  const btns = [];
  const recheck = el("button", { type: "button", class: "ghost", text: "Check again" });
  recheck.addEventListener("click", () => busy(recheck, () => loadStatus(true)));
  btns.push(recheck);
  const fixes = new Set((report.items || []).map(i => i.fix).filter(Boolean));
  if (fixes.has("start_lm")) {
    const b = el("button", { type: "button", text: "Start the stand-in LM" });
    b.addEventListener("click", () => busy(b, async () => { await api("/api/op/lm/start", {}); await loadStatus(); }));
    btns.push(b);
  }
  if (fixes.has("restart_card_server")) {
    const a = el("a", { class: "btn ghost", href: "#", text: "Restart card server" });
    a.addEventListener("click", ev => { ev.preventDefault(); document.getElementById("csrestart")?.click(); });
    btns.push(a);
  }
  if (["assign_ips", "write_server", "assign_seats", "unify_lm_ip"].some(x => fixes.has(x))) {
    const fix = el("button", { type: "button", text: "Fix" });
    fix.addEventListener("click", () => busy(fix, async () => {
      const r = await api("/api/op/lm/quick/fix", {});
      if (r.ok) banner(r.message || "Fixed. Press Play.");
      else { banner(r.message || "Couldn't fix it here.", "warn"); fixLink(r.fix, "Open Quick start"); }
      await loadStatus();
    }));
    btns.unshift(fix);
  } else if (fixes.has("apply_firewall")) {
    btns.push(el("a", { class: "btn", href: "/setup/quick", text: "Open Quick start" }));
  }
  actions.replaceChildren(...btns);
}

// [2026-12-03] Setup step 1 (Pick your game folder): picking a folder IS the setup. It adds the primary cab
// (sibling _P2.._Pn folders are listed but stay unticked), writes its seat and addresses, installs the hook and starts the built-in stand-in LM,
// all with the Quick start planner: backups first, at most one Windows prompt (firewall / address), nothing to type.
// Official, Lite, Custom and Relay LMs are in Settings only. The address plan stays under Details.
// [2026-12-06 EXV-90] One found cab folder: a checkbox, its name and path, then what it already has (cab IP, LM IP and its
// card, masked to the last 4) and where it was found. Used by Setup and by Cabs > Game folders. Reading only; nothing is changed.
function detectedFolderRow(f, onToggle) {
  const lab = el("label", { class: "inline qs-folder detfolder" });
  const cb = el("input", { type: "checkbox" });
  cb.checked = f.ticked !== false;
  cb.addEventListener("change", () => { f.ticked = cb.checked; onToggle?.(f); });
  const facts = el("span", { class: "detfacts" });
  const fact = (label, value) => facts.append(el("span", { class: "detfact" }, el("span", { class: "muted", text: label }), " ", el("b", { translate: "no", text: value })));
  if (f.cabIp) fact("Cab IP", f.cabIp);
  if (f.lmIp) fact("LM IP", f.lmIp);
  if (f.card) fact("Card", f.card); else facts.append(el("span", { class: "detfact muted", text: "No card file yet" }));
  if (f.previous) facts.append(el("span", { class: "pill ok", text: "From your previous Client" }));
  else if (f.reason) facts.append(el("span", { class: "pill", text: f.reason }));
  lab.append(cb, el("span", { class: "detmain" }, el("span", {}, el("b", { text: f.name || f.path }), " ", el("span", { class: "muted", translate: "no", text: f.path })), facts));
  return lab;
}

// [2026-12-06 EXV-90] Cabs > Game folders: "Find game folders on this PC" lists the cab folders that aren't added yet, ticked,
// and adds the ticked ones with the usual Add folder (files backed up first). The scan only reads.
function mountFolderFinder(opts) {
  const row = document.querySelector(".addfolder-row");
  if (!row || document.getElementById("detfind")) return;
  const find = el("button", { type: "button", class: "ghost", id: "detfind", text: "Find game folders on this PC" });
  row.insertBefore(find, row.querySelector("#rmmissing"));
  const box = el("div", { class: "detbox", id: "detbox", hidden: true });
  row.after(box);
  let found = [];
  const msg = el("p", { class: "stepmsg", role: "status" });
  const draw = () => {
    if (!found.length) { box.replaceChildren(el("p", { class: "muted", text: "No new game folders found on this PC. Press Add folder to pick one yourself." }), msg); return; }
    const n = found.filter(f => f.ticked !== false).length;
    const add = el("button", { type: "button", text: "Add selected folders" });
    add.disabled = n === 0;
    add.addEventListener("click", ev => busy(ev.target, async () => {
      const pick = found.filter(f => f.ticked !== false);
      if (!pick.length) { msg.textContent = "Tick at least one folder first."; return; }
      const lines = [];
      let ok = 0;
      for (const f of pick) {
        try { const r = await api("/api/op/games/add", { path: f.path }); ok++; if (r.addresses?.message) lines.push(f.name + ": " + r.addresses.message); }
        catch (e) { lines.push(f.name + ": " + (e.message || String(e))); }
      }
      banner((ok === pick.length ? (ok === 1 ? "Folder added." : "Folders added.") : "Some folders weren't added.") + (lines.length ? " " + lines.join(" ") : ""), ok === pick.length ? "" : "warn");
      box.hidden = true; found = [];
      if (opts?.afterAdd) await opts.afterAdd();
    }));
    const prev = found.filter(f => f.previous).length;
    const kids = [el("p", { class: "muted", text: found.length === 1 ? "Found 1 game folder that isn't added yet." : `Found ${found.length} game folders that aren't added yet.` })];
    if (prev && prev < found.length) {
      const only = el("button", { type: "button", class: "ghost", text: "Only the folders from my previous Client" });
      only.addEventListener("click", () => { found.forEach(f => { f.ticked = !!f.previous; }); draw(); });
      kids.push(el("div", { class: "row" }, only));
    }
    kids.push(el("div", { class: "qs-folders" }, ...found.map(f => detectedFolderRow(f, draw))), el("div", { class: "row" }, add), msg);
    box.replaceChildren(...kids);
  };
  find.addEventListener("click", ev => busy(ev.target, async () => {
    box.hidden = false;
    box.replaceChildren(el("p", { class: "muted", text: "Looking for cab folders on this PC…" }));
    try { found = ((await api("/api/op/games/detect")).folders || []).map(f => ({ ...f, ticked: true })); draw(); }
    catch (e) { box.replaceChildren(el("p", { class: "stepmsg bad", text: e.message || String(e) })); }
  }));
}

function mountQuickStart() {
  const box = $("#qs-folders");
  if (!box) return;
  const msg = $("#qs-detect-msg"), preview = $("#qs-preview"), out = $("#qs-msg"), health = $("#qs-health"), ready = $("#qs-ready");
  const pathInp = $("#qs-path"), fwRow = $("#qs-fw-row"), fw = $("#qs-fw"), dhcpRow = $("#qs-dhcp-row"), dhcp = $("#qs-dhcp"), apply = $("#qs-apply");
  const hint = $("#qs-mode-hint");
  let folders = [], listed = [];
  let lastPlan = null;
  // [2026-12-04] One step: adding the game folder is the whole setup. The Client picks the mode (one folder = this computer, one
  // cab; several = also other cabinets) and never asks for an address. "Only this computer" (loopback) is folded into those two
  // choices. The picker is only sent once the player touches it; until then it just shows what the Client chose.
  let modeTouched = false;
  const showAuto = p => {
    if (modeTouched || !p) return;
    const radio = document.getElementById(p.mode === "singleip" || p.mode === "thispconly" ? "qs-mode-single" : "qs-mode-lan");
    if (radio) radio.checked = true;
  };
  // Same choice as Settings > LM: when nothing is ticked yet, show how the stand-in LM is set up now.
  const showCurrent = () => {
    if (modeTouched) return;
    const k = status?.lm?.modeLine?.kind;
    const radio = document.getElementById(k === "lan" ? "qs-mode-lan" : "qs-mode-single");
    if (radio) radio.checked = true;
  };
  window.exvs2QuickStartApplied = false;
  const sameP = (a, b) => (a || "").replace(/[\\/]+$/, "").toLowerCase() === (b || "").replace(/[\\/]+$/, "").toLowerCase();
  const isListed = path => listed.some(f => sameP(f.path, path));
  const ticked = () => folders.filter(f => f.ticked !== false).map(f => f.path);
  const mode = () => modeTouched ? (($("input[name=qs-mode]:checked")?.value) || undefined) : undefined;
  const tt = (k, fb) => { try { return window.t ? window.t(k) : fb; } catch { return fb; } };
  const say = (text, kind = "") => { if (out) { out.className = "stepmsg" + (kind ? " " + kind : ""); out.textContent = text; } };
  async function drawReady() {
    try { listed = ((await api("/api/op/games")).folders || []).filter(f => f.id); } catch { }
    if (ready) ready.replaceChildren(...listed.map(f => {
      const missing = f.exists === false || f.looksLikeGame === false;
      const li = el("li", {},
        el("span", { class: "pill " + (missing ? "bad" : "ok"), text: missing ? "Missing" : "Ready" }),
        el("b", { text: f.name }),
        el("span", { class: "muted", translate: "no", text: f.path }));
      const rm = el("button", { type: "button", class: "ghost", text: "Remove" });
      if (f.running) {
        rm.disabled = true;
        rm.title = "Stop " + f.name + " first, then remove it.";
      } else {
        rm.title = "Remove this folder from the Client. Game files are not touched.";
        rm.addEventListener("click", ev => busy(ev.target, async () => {
          if (!await removeGameFolder(f.id, f.name)) return;
          await drawReady();
          renderFolders();
          try { paintHealth(await api("/api/op/lm/health")); } catch { }
          await refreshPreview();
        }));
      }
      li.append(rm);
      return li;
    }));
    if (listed.length) window.exvs2QuickStartApplied = true;
  }
  function renderFolders() {
    const todo = folders;
    const n = todo.filter(f => f.ticked !== false).length;
    if (apply) {
      apply.hidden = !todo.length;
      if (!n) apply.disabled = true;
      apply.textContent = n > 1 ? "Set up these game folders" : "Set up this game folder";
    }
    if (!todo.length) {
      box.replaceChildren(el("p", { class: "muted", text: "No game folder found yet. Press Browse for the game folder and pick the folder with the game in it." }));
      if (msg) msg.textContent = "No game folder found in the usual places on this PC.";
      return;
    }
    // Detected folders start unticked; the player ticks the ones they want. Browse / Add this path still start ticked.
    if (msg) msg.textContent = n === 0
      ? "Tick at least one game folder."
      : (todo.length === 1
        ? (isListed(todo[0].path) ? "This game folder is already set up. Press Set up this game folder again to change the mode or rewrite its addresses." : "Found your game folder. Press Set up this game folder.")
        : `Found ${todo.length} game folders. Tick the ones you want, then press Set up these game folders.`);
    const rows = todo.map(f => detectedFolderRow(f, () => { renderFolders(); refreshPreview(); }));
    // [2026-12-06 EXV-90] Folders a previous Client test build had: one click keeps just those.
    const prev = todo.filter(f => f.previous && !isListed(f.path)).length;
    if (prev && prev < todo.length) {
      const only = el("button", { type: "button", class: "ghost", text: "Only the folders from my previous Client" });
      only.addEventListener("click", () => { folders.forEach(f => { f.ticked = !!f.previous || isListed(f.path); }); renderFolders(); refreshPreview(); });
      rows.unshift(el("div", { class: "row" }, only));
    }
    box.replaceChildren(...rows);
  }
  function addPath(path, reason) {
    path = (path || "").trim();
    if (!path) return false;
    if (folders.some(f => sameP(f.path, path))) { const f = folders.find(x => sameP(x.path, path)); f.ticked = true; renderFolders(); return true; }
    const name = path.replace(/[\\/]+$/, "").split(/[\\/]/).pop();
    folders.push({ path, name, reason: reason || "Added here", listed: false, ticked: true });
    renderFolders();
    return true;
  }
  async function refreshPreview() {
    lastPlan = null;
    if (!ticked().length) {
      if (preview) { preview.hidden = true; preview.replaceChildren(); }
      if (fwRow) fwRow.hidden = true;
      if (dhcpRow) dhcpRow.hidden = true;
      const adm = $("#qs-admin");
      if (adm) { adm.hidden = true; adm.textContent = ""; }
      if (apply) apply.disabled = true;
      return null;
    }
    let p;
    try { p = await api("/api/op/lm/quick/preview", { paths: ticked(), mode: mode(), applyFirewall: !!fw?.checked, confirmDhcp: !!dhcp?.checked }); }
    catch (e) { say(e.message || String(e), "bad"); return null; }
    lastPlan = p;
    showAuto(p);
    if (fwRow) fwRow.hidden = !p.firewallLikelyBlocked;
    if (dhcpRow) dhcpRow.hidden = !p.dhcpConvertNeeded;
    if (hint) {
      hint.textContent = p.mode === "singleip" || p.mode === "thispconly"
        ? (p.lmIp ? `The cab and the LM use ${p.lmIp}.` : "The cab and the LM use this PC's network address.")
        : "The LM and each cab get their own address on your network.";
    }
    if (preview) {
      preview.hidden = false;
      const rows = (p.folders || []).map(f => el("tr", {},
        el("td", { text: f.name }), el("td", { text: "Seat " + f.seat }),
        el("td", { translate: "no", text: f.pcbIp || "" }), el("td", { translate: "no", text: f.lmIp || "" }), el("td", { translate: "no", text: f.server || "" })));
      const kids = [el("p", { text: (p.modeLabel || "Plan") + (p.lmIp ? " — LM " + p.lmIp : "") + (p.adapter ? " on " + p.adapter : "") + "." }),
        el("table", {}, el("thead", {}, el("tr", {}, el("th", { text: "Folder" }), el("th", { text: "Seat" }), el("th", { text: "Cab IP" }), el("th", { text: "LM IP" }), el("th", { text: "Card server" }))), el("tbody", {}, ...rows))];
      if ((p.addressesToAdd || []).length) kids.push(el("p", { text: "Addresses to add on this PC: " + p.addressesToAdd.join(", ") + "." }));
      for (const x of p.notes || []) kids.push(el("p", { class: "muted", text: x }));
      if ((p.firewallCommands || []).length && p.firewallLikelyBlocked) kids.push(el("pre", { translate: "no" }, el("code", { translate: "no", text: p.firewallCommands.join("\n") })));
      preview.replaceChildren(...kids);
    }
    // a problem (for example a running cab) is one plain line where the player looks
    if ((p.problems || []).length) say(p.problems[0], "bad"); else if (out?.classList.contains("bad")) say("");
    const adm = $("#qs-admin");
    if (adm) {
      const warn = (p.adminWarningKey && window.t) ? window.t(p.adminWarningKey) : (p.adminWarning || "");
      adm.textContent = warn; adm.hidden = !warn;
    }
    if (apply) apply.disabled = !p.canApply;
    return p;
  }
  function paintHealth(report) {
    if (!health || !report) return;
    const bad = (report.items || []).filter(i => i.level && i.level !== "ok");
    health.hidden = report.ready || !bad.length;
    health.replaceChildren(el("h3", { text: "Health check" }), el("ul", { class: "plain" }, ...bad.map(healthItem)));
  }
  // The one action: set up every ticked folder. Returns true when it worked; false if nothing is ticked or it can't be applied.
  async function run() {
    if (!ticked().length) { say("Tick at least one game folder."); return false; }
    const p = await refreshPreview();
    if (!p || !p.canApply) { if (!out?.textContent) say((p && p.problems && p.problems[0]) || "That folder can't be set up yet.", "bad"); return false; }
    say(p.adminWarning ? "Setting up… Windows may ask once for permission." : "Setting up…");
    let r;
    try { r = await api("/api/op/lm/quick/apply", { paths: ticked(), mode: mode(), applyFirewall: !!fw?.checked, confirmDhcp: !!dhcp?.checked }); }
    catch (e) { say(e.message || String(e), "bad"); return false; }
    await drawReady();
    renderFolders();
    if (r.health) paintHealth(r.health);
    if (!r.ok) { say(r.message || "Setup didn't finish. Close your cabs and try again.", "bad"); return false; }
    window.exvs2QuickStartApplied = true;
    const n = listed.length;
    say(`Done. ${n} cab${n === 1 ? "" : "s"} set up and the stand-in LM is running.`, "ok");
    await refreshPreview();
    return true;
  }
  $("#qs-browse")?.addEventListener("click", ev => busy(ev.target, async () => {
    const before = pathInp?.value || "";
    await browseFolder("qs-path");
    const p = pathInp?.value || "";
    if (p && p !== before) { addPath(p, "Picked here"); pathInp.value = ""; await run(); }
  }));
  $("#qs-addpath")?.addEventListener("click", ev => busy(ev.target, async () => { if (!addPath(pathInp?.value, "Typed here")) { say("Type the game folder's path first, or press Browse.", "bad"); return; } if (pathInp) pathInp.value = ""; await run(); }));
  pathInp?.addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); $("#qs-addpath")?.click(); } });
  $$("input[name=qs-mode]").forEach(r => r.addEventListener("change", () => { modeTouched = true; return refreshPreview(); }));
  fw?.addEventListener("change", refreshPreview);
  dhcp?.addEventListener("change", refreshPreview);
  apply?.addEventListener("click", ev => busy(ev.target, run));
  window.exvs2QuickStart = { pending: () => ticked().length > 0, run, count: () => listed.length, refresh: async () => { await drawReady(); renderFolders(); } };
  return (async () => {
    await drawReady();
    showCurrent();
    try {
      const d = await api("/api/op/lm/quick/detect");
      folders = (d.folders || []).map(f => ({ ...f, ticked: false }));
      renderFolders();
      await refreshPreview();
    } catch (e) {
      renderFolders();
      if (msg) msg.textContent = e.message || String(e);
    }
  })();
}

pages.setup = async () => {
  if (!status.operatorAccess) { banner("Setup is for the operator: open it on the PC running the Client, or sign in on the Status page.", "warn"); $("#steps").hidden = true; $("#wizprog").hidden = true; $("#wiznav").hidden = true; return; }
  const s = await api("/api/op/settings");
  // [2026-12-03] Six steps: game folder, card, matchmaking server, cab settings, controls, hook. Server name, LM,
  // patches, backups, port, region and password have defaults and live in Settings only.
  // Step 1: picking the game folder adds the cab and sets up the stand-in LM (Quick start, see mountQuickStart).
  mountQuickStart();
  // The "type the address yourself" boxes stay empty: they are only for a server typed by hand. A current or
  // listed server is never copied into them (that used to save the same server twice in the browser).
  // [2026-11-20] The master list (same setting as Servers > Master list, POST /api/op/servers/master).
  // [2026-11-22] no built-in master server: anyone can run one, so the Client ships with none.
  // [2026-12-04] "Use" joins a listed server (and asks for an invite code when needed). It never fills the manual boxes.
  const DEFAULT_MASTER = "";
  let savedMasters = [];
  // [2026-12-02 items 11, 12, 13] One row per server: name and counts on the left, Use on the right (wraps, no overlap).
  // After Use, an invite-only server asks for its invite code right there (never shown again or logged). "Join its hub
  // with my card" only appears once this Client has a card; before that, Use is the one action.
  let listPick = null;   // { id, name, url, needsInvite } when Use joined (or is waiting on) a listed server
  const needsInviteStatus = st => /^(needs-invite|invite-invalid)$/.test(st || "");
  const inviteLine = k => k?.status === "invite-invalid" ? "That invite code wasn't accepted. Check it with the server's operator." : (k?.message || "Not accepted yet. Try again, or use the Servers page.");
  const activateListed = (url, name) => api("/api/op/settings", { matchUrl: url, matchLabel: (name || "").slice(0, 40) });
  const showInvite = (host, row, name, onJoined) => {
    host.querySelector(".ml-invite")?.remove();
    const inp = el("input", { type: "password", autocomplete: "off", spellcheck: "false", "aria-label": "Invite code", placeholder: "Invite code" });
    const msg = el("span", { class: "hint", text: "" });
    const go = el("button", { type: "button", text: "Join" });
    const box = el("div", { class: "ml-invite" });
    go.addEventListener("click", () => busy(go, async () => {
      const code = inp.value.trim(); if (!code) { msg.textContent = "Type the invite code first."; return; }
      inp.value = "";   // never leave the code on screen or in the field
      const r = await api(`/api/op/servers/${row.id}/register`, { invite: code, force: "" });
      const k = r.tagKey || {};
      if (k.status === "own-key") {
        await activateListed(row.matchUrl, name);
        box.replaceChildren(el("span", { class: "ok", text: "Invite accepted. You can play on this server." }));
        onJoined?.();
      } else msg.textContent = inviteLine(k);
    }));
    box.append(el("span", { text: "This server needs an invite code from its operator." }), inp, go, msg);
    host.append(box);
    inp.focus();
  };
  const useListed = async (li, x) => {
    const name = x.name || "this server";
    const added = await api("/api/op/servers/add", { matchUrl: x.matchUrl, label: x.name || "", region: x.region || "" });
    const row = { id: added.id, matchUrl: x.matchUrl };
    if (needsInviteStatus(added.tagKey?.status) || added.tagKey?.status === "invite-invalid") {
      listPick = { id: added.id, name, url: x.matchUrl, needsInvite: true };
      const note = $("#s-mlmsg"); if (note) { note.className = "hint"; note.textContent = "This server needs an invite. Enter the code on this row."; }
      showInvite(li, row, name, () => {
        listPick = { id: added.id, name, url: x.matchUrl, needsInvite: false };
        const n = $("#s-mlmsg"); if (n) { n.className = "hint"; n.textContent = `Joined ${name}.`; }
      });
      return;
    }
    await activateListed(x.matchUrl, x.name);
    listPick = { id: added.id, name, url: x.matchUrl, needsInvite: false };
    const note = $("#s-mlmsg"); if (note) { note.className = "hint"; note.textContent = `Joined ${name}.`; }
  };
  const mlRow = x => {
    const li = el("li", { class: "cabrow" });
    const use = el("button", { type: "button", text: "Use", onclick: () => busy(use, () => useListed(li, x)) });
    li.append(el("span", { class: "ml-name" }, el("b", { text: x.name || x.matchUrl }), " ", window.exvs2RegionChip?.(x.regionCode) || "",
      el("span", { class: "muted", text: ` ${x.region || ""} · ${x.online ?? 0} online · ${x.searching ?? 0} searching` })),
      el("span", { class: "ml-acts" }, use));
    return li;
  };
  const saveMasters = async () => {
    const want = val("s-master");
    const list = want ? want.split(/[\s,]+/).filter(Boolean) : [];
    if (list.join("\n") === savedMasters.join("\n")) return false;
    const r = await api("/api/op/servers/master", { masters: list.join("\n") });
    savedMasters = r.masters || [];
    return true;
  };
  const loadMasterList = async () => {
    const msg = $("#s-mlmsg");
    msg.className = "hint mo-loading"; msg.textContent = "Loading…";
    try {
      await saveMasters();
      if (!savedMasters.length) { msg.className = "hint"; msg.textContent = "No master server saved: type the matchmaking address below instead."; $("#s-mlrows").replaceChildren(); return; }
      const r = await api("/api/op/servers/master");
      const rows = r.servers || [];
      $("#s-mlrows").replaceChildren(...rows.map(mlRow));
      let status = !r.ok && !r.stale ? (r.message || "The master server didn't answer.") : rows.length ? `${rows.length} server(s) listed.${r.stale && r.message ? " " + r.message : ""}` : "No servers are listed on this master right now.";
      let failed = !r.ok && !r.stale;
      if (rows.length && (r.ok || r.stale)) {
        const preferRegion = (window.exvs2SetupRegionCode && window.exvs2SetupRegionCode()) || "";
        const imp = await api("/api/op/servers/master/import", { preferRegion, activate: "false" });
        let hubFilled = false;
        // Never copy a listed or picked server into the manual address boxes.
        const extra = window.masterImportStatus(imp, hubFilled);
        if (extra) status = status + " " + extra;
        if (imp.failed && imp.failed.length) failed = true;
      }
      msg.className = "hint " + (failed ? "bad" : "");
      msg.textContent = status;
    } catch (err) { msg.className = "hint bad"; msg.textContent = err.message || String(err); }
  };
  try { const m = await api("/api/op/servers/master"); savedMasters = m.masters || (m.url ? [m.url] : []); } catch { savedMasters = []; }
  if ($("#s-master")) {
    $("#s-master").value = savedMasters.length ? savedMasters.join(" ") : DEFAULT_MASTER;
    $("#s-mlload").addEventListener("click", e => busy(e.target, loadMasterList));
    $("#s-master").addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); $("#s-mlload").click(); } });
  }
  // HTTPS is used by itself when the server offers it (Next probes it). The plain-HTTP box only appears when the server
  // did not answer on HTTPS, or when plain HTTP was chosen earlier, so a new player never has to decide anything.
  let plainNeeded = s.httpsMode === "http";
  const updateSetupPlainHttp = () => {
    const box = $("#s-plainhttpbox"); if (!box) return;
    const url = joinMatchUrl(val("s-match"), $("#s-matchport") ? $("#s-matchport").value : "");
    const risky = !!url && plainHttpPublic(url.includes("://") ? url : "http://" + url);
    const masters = (val("s-master") || "").split(/[\s,]+/).filter(Boolean);
    const masterRisky = masters.some(m => m.includes("://") && plainHttpPublic(m));
    const show = plainNeeded && (risky || masterRisky);
    box.hidden = !show;
    if ($("#s-plainhttpwarn")) $("#s-plainhttpwarn").hidden = !show;
  };
  window.exvs2SetupPlainNeeded = () => { plainNeeded = true; updateSetupPlainHttp(); };
  if ($("#s-plainhttp")) $("#s-plainhttp").checked = s.httpsMode === "http";
  ["s-match", "s-matchport", "s-master"].forEach(id => {
    const n = document.getElementById(id); if (!n) return;
    n.addEventListener("input", updateSetupPlainHttp);
    n.addEventListener("change", updateSetupPlainHttp);
  });
  updateSetupPlainHttp();
  // ---- Step 2: card. New card (nothing to do) or import from the old card server; pictures from Server Infinite are always visible and optional. ----
  const cardMode = () => $("input[name=cardmode]:checked")?.value || "new";
  const syncCardMode = () => { const imp = cardMode() === "import"; $("#s-cardimport").hidden = !imp; $("#s-cardnew").hidden = imp; };
  $$("input[name=cardmode]").forEach(r => r.addEventListener("change", syncCardMode));
  if (s.setupProgress?.done?.includes("card") && (s.cardsImported || 0) > 0) { const r = $("input[name=cardmode][value=import]"); if (r) r.checked = true; }
  syncCardMode();
  const drawCards = async () => {
    const list = $("#s-cardlist"); if (!list) return;
    let d = null; try { d = await api("/api/op/cards/saved"); } catch { }
    const cabs = d?.cabs || [];
    if (!cabs.length) { list.replaceChildren(el("li", { class: "muted", text: "Add your game folder in step 1 first. Each cab gets its own card the first time it starts." })); return; }
    // never shows the access code or card id: only whether the cab already has a card
    list.replaceChildren(...cabs.map(c => el("li", {}, el("b", { text: c.name }), el("span", { class: "muted", text: c.masked ? "Has a card. Swap or add more on Cabs." : "Gets a new card the first time it starts." }))));
  };
  // ---- Step 6: install the hook (required for online play). Patch choice stays under "Patches". ----
  // [2026-11-20] Game patches step: show the saved choice. [2026-11-21] Every patch is listed by name with what it does,
  // its kind (hook DLL: no exe change, reversible) and its default, from GET /api/op/setup/patches (the DLL's own list).
  // All on: the full list, ticked and locked. Pick: a checkbox each. None: nothing changes. Exe patch files loaded on
  // this Client are listed apart: Setup never applies them (Exe patches does, with that cab and the LM closed).
  {
    const hp = s.hookPatches || { install: true, pairKeepSearching: true, freePlayNoEnd: true, dynamicInputDelay: true };
    const allOn = hp.pairKeepSearching && hp.freePlayNoEnd;   // [2026-12-02] Improved delay netcode is always on (shared)
    const mode = !hp.install ? "none" : allOn ? "all" : "pick";
    const r = $(`input[name=hookmode][value=${mode}]`); if (r) r.checked = true;
    for (const k of ["PairKeepSearching", "FreePlayNoEnd"]) { const c = $("#s-hk-" + k); if (c) c.checked = hp[k[0].toLowerCase() + k.slice(1)] !== false; }
    const picks = {};   // the operator's own ticks, kept while "All on" shows every box ticked
    const boxes = () => $$("#s-hooksw input[type=checkbox]:not(#s-hk-DynamicInputDelay)");
    boxes().forEach(c => { picks[c.id] = c.checked; });
    const sync = () => {
      const m = $("input[name=hookmode]:checked")?.value || "all", list = $("#s-hooksw"), msg = $("#s-hookmodemsg");
      const names = boxes().map(c => c.closest(".patchrow")?.querySelector("b")?.textContent || c.id.slice(5));
      if (list) list.hidden = m === "none";
      boxes().forEach(c => { if (m === "all") { c.checked = true; c.disabled = true; } else { c.disabled = false; if (c.id in picks) c.checked = picks[c.id]; } c.closest(".patchrow")?.classList.toggle("patchoff", !c.checked); });
      if (msg) {
        msg.className = "patchmode" + (m === "none" ? " none" : "");
        msg.textContent = m === "all" ? `All on: these ${names.length} patches go into each game folder you add: ${names.join(", ")}.`
          : m === "pick" ? "Pick patches: tick the ones you want. Unticked patches are written as off in that folder's xinput-hook.ini."
          : "No patches: the hook still goes in (online play needs it), with every optional patch off. You can turn patches on later on Exe patches.";
      }
    };
    $("#s-hooksw")?.addEventListener("change", e => { const c = e.target; if (c.type === "checkbox" && !c.disabled) { picks[c.id] = c.checked; c.closest(".patchrow")?.classList.toggle("patchoff", !c.checked); } });
    $$("input[name=hookmode]").forEach(x => x.addEventListener("change", sync)); sync();
    api("/api/op/setup/patches").then(cat => {
      setupHookNames = Object.fromEntries((cat.hook || []).map(p => [p.setting, p.name]));
      const list = $("#s-hooksw");
      for (const p of cat.hook || []) {
        if ($("#s-hk-" + p.key)) continue;   // a patch the DLL gained after this page was written
        const c = el("input", { type: "checkbox", id: "s-hk-" + p.key, checked: p.defaultOn });
        list?.append(el("label", { class: "check patchrow" }, c, el("span", { class: "patchtext" },
          el("span", { class: "patchhead" }, el("b", { text: p.name }), el("span", { class: "pill", text: "Hook DLL · no exe change" }), el("span", { class: "pill", text: p.defaultOn ? "Default: on" : "Default: off" })),
          el("span", { class: "patchdesc", text: p.description }), el("small", { class: "muted", text: p.needs }))));
        picks[c.id] = c.checked;
      }
      if ($("#s-exeneeds") && cat.exeNeeds) $("#s-exeneeds").textContent = cat.exeNeeds;
      const exe = cat.exe || [];
      $("#s-exelist")?.replaceChildren(...(exe.length ? exe.map(x => el("li", { class: "patchrow" }, el("span", { class: "patchtext" },
          el("span", { class: "patchhead" }, el("b", { text: x.name || x.id }), el("span", { class: "pill", text: "Exe patch · backup made first" }), el("span", { class: "pill", text: "Default: off" }), el("span", { class: "pill warn", text: "Close the cab and LM first" })),
          el("span", { class: "patchdesc", text: x.description || "(no description in the patch file)" }), el("small", { class: "muted", text: "For " + (x.target || "the game exe") })))) :
        [el("li", { class: "muted", text: "No exe patch files are loaded on this Client. They're private files you import on Exe patches; none ship with the Client." + (cat.knownPatchPack?.length ? ` A cab already running the patch-pack exe (${cat.knownPatchPack.join(", ")}) is recognized there.` : "") })]));
      const kd = (cat.related || [])[0];
      if (kd && $("#s-patchrelated p")) $("#s-patchrelated p").replaceChildren(el("b", { text: kd.name }), `, ${kd.min}–${kd.max}: ${kd.description} It is not the same as Improved delay netcode above.`);
      sync();
    }).catch(() => { $("#s-exelist")?.replaceChildren(el("li", { class: "muted", text: "Couldn't read the exe patch list; open Exe patches to see it." })); });
  }
  const hookMode = () => $("input[name=hookmode]:checked")?.value || "all";
  const savePatches = async () => {
    const mode = hookMode();
    const sw = k => mode === "all" || (mode === "pick" && !!$("#s-hk-" + k)?.checked);
    // the hook always installs (online play needs it); "none" only turns the optional patches off
    const hp = { install: true, pairKeepSearching: mode !== "none" && sw("PairKeepSearching"), freePlayNoEnd: mode !== "none" && sw("FreePlayNoEnd"), dynamicInputDelay: true };
    await api("/api/op/settings", { hookPatches: hp });
  };
  let hookView = null;
  const HOOK_PILL = { ready: ["ok", "Ready"], test: ["ok", "Test hook kept"], old: ["warn", "Needs update"], other: ["warn", "Other hook"], missing: ["warn", "Not installed"], gone: ["bad", "Folder missing"] };
  const drawHook = v => {
    hookView = v;
    const sum = $("#s-hooksum");
    if (sum) { sum.textContent = v.summary || ""; sum.className = "hooksum " + (v.ready ? "ok" : "warn"); }
    $("#s-hookrows")?.replaceChildren(...(v.folders || []).map(f => {
      const pill = HOOK_PILL[f.state] || ["", f.state];
      return el("li", {}, el("span", { class: "pill " + pill[0], text: pill[1] }), el("b", { text: f.name }), el("span", { class: "muted", text: f.text }));
    }));
    const btn = $("#s-hookinstall");
    if (btn) { btn.hidden = !(v.folders || []).length; btn.textContent = v.ready ? "Install again" : "Install the hook"; btn.classList.toggle("ghost", !!v.ready); }
  };
  const loadHook = async () => { try { drawHook(await api("/api/op/setup/hook")); } catch (err) { const sum = $("#s-hooksum"); if (sum) { sum.className = "hooksum warn"; sum.textContent = err.message || String(err); } } };
  const installHook = async () => {
    const msg = $("#s-hookmsg");
    if (msg) { msg.className = "stepmsg"; msg.textContent = "Installing…"; }
    await savePatches();
    const r = await api("/api/op/setup/hook/install", {});
    drawHook(r.view);
    document.querySelector("#s-hookopts")?._reloadHookOptions?.();
    const bad = (r.results || []).find(x => /^(skipped|error|gone)$/i.test(x.state || ""));
    const line = r.ok ? "Done. The hook is in every game folder." : (bad ? `${bad.name}: ${bad.message}` : r.message);
    if (msg) { msg.className = "stepmsg " + (r.ok ? "ok" : "bad"); msg.textContent = line; }
    const retry = $("#s-hookretry");
    if (retry) {
      const blocked = !r.ok && /running/i.test(line || "");
      retry.hidden = !blocked;
    }
    return r;
  };
  $("#s-hookinstall")?.addEventListener("click", e => busy(e.target, installHook));
  $("#s-hookretry")?.addEventListener("click", e => busy(e.target, installHook));
  window.mountHookOptions?.("#s-hookopts", "#s-hookopts-msg");
  const cabSet = mountSetupCabSettings();
  const save = {
    // Hook is installed by its own button. Next only checks that it was done (or lets the operator Skip).
    hook: async () => {
      if (!hookView) await loadHook();
      if (hookView?.ready) return "The hook is in every game folder.";
      if (!hookView) throw new Error("Couldn't check the hook. Try again, or press Skip.");
      if ((hookView.folders || []).length) throw new Error("Install the hook first, or press Skip.");
      return "You can install the hook later in Settings.";
    },
    cabsettings: async () => { if (cabSet.hasChanges()) throw new Error("You have unsaved cab settings. Press Preview Changes and Save, then confirm, or press Skip."); return cabSet.summary(); },
    controller: async () => { if (window.exvs2BindsDirty?.()) throw new Error("You have unsaved control changes. Press Preview Changes and Save, then confirm, or Reset changes, or press Skip."); return window.exvs2BindsSummary?.() || "Kept the current binds."; },
    match: async () => {
      // the master list entry saves with the step too (so a new user who only presses Save keeps it)
      const ml = $("#s-master") ? await saveMasters() : false;
      if (listPick?.needsInvite) throw new Error("Enter the invite code, or press Skip.");
      const addr = val("s-match");
      if (addr) {
        const url = joinMatchUrl(addr, $("#s-matchport").value);
        const added = await api("/api/op/servers/add", { matchUrl: url, label: val("s-label"), region: "", plainHttp: $("#s-plainhttp")?.checked ? "true" : "" });
        if (needsInviteStatus(added.tagKey?.status)) {
          const host = $("#s-match-invite");
          if (host) { host.hidden = false; showInvite(host, { id: added.id, matchUrl: url }, val("s-label") || "this server", () => { if (listPick) listPick.needsInvite = false; }); }
          throw new Error("This server needs an invite. Enter one to join.");
        }
        await api("/api/op/settings", { matchUrl: url, matchLabel: val("s-label"), plainHttp: !!$("#s-plainhttp")?.checked });
      }
      if (ml) return savedMasters.length ? "Saved. Master list saved too." : "Saved. Master list turned off.";
      if (listPick && !listPick.needsInvite) return `Joined ${listPick.name}.`;
      return addr ? "Saved." : "Saved. You can add a server later on Servers.";
    },
  };
  // [2026-11-21] Setup is a wizard: one step on screen at a time, in the order of SetupWizard.Steps (server). Next checks
  // the step's fields (POST /api/op/setup/check, inline errors), saves it, and moves on; Skip moves on without saving;
  // Back never saves. The address is /setup/<n> so browser Back works, and progress is kept server-side.
  const stepMsg = (li, text, kind = "") => {
    let m = $(".stepmsg.inline", li);
    if (!m) { m = el("p", { class: "stepmsg inline", role: "status" }); li.append(m); }
    m.className = "stepmsg inline " + kind; m.textContent = text;
  };
  const hookReminder = () => {
    const ban = $("#s-hook-needed");
    if (!ban) return;
    // During setup the hook error belongs on step 2. The match step only reminds if that step was skipped.
    ban.hidden = !(hookView && !hookView.ready && (hookView.folders || []).length);
  };
  const W = window.exvs2Setup = setupWizard({ s, save, stepMsg, onShow: id => {
    if (id === "folder") window.exvs2QuickStart?.refresh?.();
    if (id === "card") drawCards();
    if (id === "cabsettings") cabSet.refresh();
    if (id === "hook") loadHook();
    if (id === "match") loadHook().then(hookReminder).catch(() => hookReminder());
    else { const ban = $("#s-hook-needed"); if (ban) ban.hidden = true; }
    if (id === "controller") {
      const empty = $("#s-ctl-empty"), box = $("#s-ctl");
      const go = async () => {
        await (window.startSetupBinds ? window.startSetupBinds() : Promise.resolve());
        const n = (await api("/api/op/games").catch(() => ({ folders: [] }))).folders?.filter(f => !f.error).length || 0;
        if (empty) empty.hidden = n > 0;
        if (box) box.hidden = n === 0;
      };
      go().catch(err => banner(err.message || String(err), "bad"));
    }
  } });
  // Finish: the hook is the one thing online play can't do without, so say so once before leaving without it.
  const finish = () => busy(null, async () => {
    if (hookView && !hookView.ready && (hookView.folders || []).length && !confirm("The hook isn't installed in every game folder yet, so online play won't work there. Finish anyway?")) return;
    if (hookView?.ready) W.mark("hook", "done");
    await api("/api/op/settings", { completeSetup: true }); W.forgetDraft(); location.href = "/";
  });
  $("#finish").addEventListener("click", finish);
  $("#s-hook-needed-go")?.addEventListener("click", ev => {
    ev.preventDefault();
    const i = (s.setupSteps || []).findIndex(x => x.id === "hook");
    if (i >= 0) W.go(i);
  });
  $("#skipall").addEventListener("click", () => busy(null, async () => { await api("/api/op/settings", { completeSetup: true }); W.forgetDraft(); location.href = "/"; }));
  importPanel({ setup: !s.setupComplete, onDone: () => W.mark("card", "done") });
  mountImageImport($('[data-step="card"] .picimp'), { onDone: () => { } });
  W.start();
};

// [2026-11-21] The wizard controller (kept out of pages.setup so the order/URL/draft rules read in one place).
// Fields that carry a secret are never stored in the draft and never sent to the check: only their length is.
let setupHookNames = { pairKeepSearching: "Pair partner: keep searching", freePlayNoEnd: "Free play: no game over screen", dynamicInputDelay: "Improved delay netcode" };
const SETUP_SECRET_IDS = ["s-relaytoken", "s-lmcode", "s-pw", "s-pwconfirm"];
const SETUP_DRAFT_KEY = "exvs2-setup-draft";
// Show/hide for operator password fields (Setup and Settings). Never logs or copies the value.
document.addEventListener("click", e => {
  const btn = e.target.closest?.(".pw-reveal"); if (!btn) return;
  const input = document.getElementById(btn.getAttribute("data-pw")) || btn.parentElement?.querySelector("input");
  if (!input) return;
  const show = input.type === "password";
  input.type = show ? "text" : "password";
  btn.setAttribute("aria-pressed", String(show));
  const label = show ? "Hide password" : "Show password";
  btn.setAttribute("aria-label", label); btn.title = label; btn.textContent = show ? "Hide" : "Show";
});

function setupWizard({ s, save, stepMsg, onShow }) {
  const steps = (s.setupSteps || []).map(x => x.id);
  const titles = Object.fromEntries((s.setupSteps || []).map(x => [x.id, x.title]));
  // [2026-12-03] same map as SetupWizard.Retired / RetiredProgress (server): old 15-step addresses and progress land on
  // the step that took their place; old steps whose settings are now in Settings only don't count toward any step.
  const SETUP_RETIRED = { quick: "folder", games: "folder", name: "card", import: "card", pictures: "card", tag: "cabsettings", lm: "cabsettings", patches: "cabsettings", backups: "cabsettings", port: "controller", region: "controller", password: "controller", review: "controller" };
  const SETUP_RETIRED_PROGRESS = { quick: "folder", games: "folder", import: "card", pictures: "card" };
  const progId = id => steps.includes(id) ? id : SETUP_RETIRED_PROGRESS[id] || null;
  const uniq = a => [...new Set(a.filter(Boolean))];
  const prog = { step: s.setupProgress?.step || "", done: uniq((s.setupProgress?.done || []).map(progId)), skipped: uniq((s.setupProgress?.skipped || []).map(progId)) };
  if (SETUP_RETIRED[prog.step]) prog.step = SETUP_RETIRED[prog.step];
  else if (prog.step && !steps.includes(prog.step)) prog.step = "";
  prog.skipped = prog.skipped.filter(id => !prog.done.includes(id));
  const last = () => steps[steps.length - 1];
  const li = id => $(`.step[data-step="${id}"]`);
  let cur = 0;
  const snap = {};   // non-secret field values when the step was shown, to tell "changed" from "kept"
  // ---- fields ----
  const fieldsOf = id => {
    const out = {}, node = li(id); if (!node) return out;
    for (const x of $$("input, select, textarea", node)) {
      if (x.closest(".imp, .picimp, #qs-folders, #qs-advanced, #s-mlrows, #s-cabset-host, #s-ctl, #s-hookpatches, #s-hookopts-wrap, dialog")) continue;   // panels with their own buttons
      if (x.type === "radio") { if (x.checked) out[x.name] = x.value; continue; }
      if (!x.id) continue;
      if (x.type === "checkbox") { out[x.id] = x.checked ? "true" : "false"; continue; }
      out[x.id] = SETUP_SECRET_IDS.includes(x.id) ? "•".repeat(x.value.length) : x.value;
    }
    return out;
  };
  const plain = f => Object.fromEntries(Object.entries(f).filter(([k]) => !SETUP_SECRET_IDS.includes(k)));
  const changed = id => JSON.stringify(plain(fieldsOf(id))) !== JSON.stringify(snap[id] || {});
  const secretTyped = id => SETUP_SECRET_IDS.some(k => li(id)?.querySelector("#" + k)?.value);
  const setField = (k, v) => {
    const radios = $$(`input[type=radio][name="${k}"]`);
    if (radios.length) { radios.forEach(r => r.checked = r.value === v); $(`input[name="${k}"]:checked`)?.dispatchEvent(new Event("change")); return; }
    const x = document.getElementById(k); if (!x || SETUP_SECRET_IDS.includes(k)) return;
    if (x.type === "checkbox") x.checked = v === "true"; else x.value = v;
    x.dispatchEvent(new Event("change"));
  };
  // ---- draft (this browser only, non-secret, unsaved) ----
  const readDraft = () => { try { return JSON.parse(localStorage.getItem(SETUP_DRAFT_KEY) || "{}") || {}; } catch { return {}; } };
  const writeDraft = d => { try { localStorage.setItem(SETUP_DRAFT_KEY, JSON.stringify(d)); } catch { } };
  const keepDraft = id => { const d = readDraft(); if (changed(id)) d[id] = plain(fieldsOf(id)); else delete d[id]; writeDraft(d); };
  const dropDraft = id => { const d = readDraft(); delete d[id]; writeDraft(d); };
  // ---- errors ----
  const clearErrors = node => { $$(".fielderr", node).forEach(n => n.remove()); $$("[aria-invalid]", node).forEach(n => n.removeAttribute("aria-invalid")); };
  const fieldError = (node, k, msg) => {
    const x = document.getElementById(k) || $(`input[name="${k}"]`, node)?.closest("[role=radiogroup], .choices") || node;
    x.setAttribute?.("aria-invalid", "true");
    const p = el("p", { class: "fielderr", role: "alert", text: msg });
    (x.closest?.(".choices, [role=radiogroup]") || x.closest?.(".row") || x.closest?.("label") || x).after(p);
  };
  // ---- progress ----
  const mark = (id, kind) => {
    prog.done = prog.done.filter(x => x !== id); prog.skipped = prog.skipped.filter(x => x !== id);
    if (kind === "done") prog.done.push(id); else if (kind === "skipped") prog.skipped.push(id);
    const n = li(id); if (n) { n.classList.toggle("done", kind === "done"); n.classList.toggle("skipped", kind === "skipped"); }
    if (kind) dropDraft(id);
    drawProgress(); persist();
  };
  let persistTimer = null;
  const persist = () => { clearTimeout(persistTimer); persistTimer = setTimeout(() => api("/api/op/setup/progress", { step: steps[cur], done: prog.done, skipped: prog.skipped }).catch(() => { }), 150); };
  const drawProgress = () => {
    const id = steps[cur];
    $("#wizcount").textContent = `Step ${cur + 1} of ${steps.length}`;
    $("#wizname").textContent = titles[id] || "";
    $("#wizfill")?.style.setProperty("width", Math.round((cur + 1) / steps.length * 100) + "%");
    $("#wizlist")?.replaceChildren(...steps.map((x, i) => {
      const st = prog.done.includes(x) ? "done" : prog.skipped.includes(x) ? "skipped" : "";
      const a = el("a", { href: "/setup/" + (i + 1), class: ["wizdot", st, i === cur ? "on" : ""].filter(Boolean).join(" "), text: `${i + 1}. ${titles[x]}`,
        title: st === "done" ? "Saved" : st === "skipped" ? "Skipped" : "Not done yet", onclick: e => { e.preventDefault(); go(i); } });
      if (i === cur) a.setAttribute("aria-current", "step");
      return el("li", {}, a);
    }));
    // phone width: the step list scrolls sideways; keep the current step in view
    const l = $("#wizlist"), on = $("#wizlist .on");
    if (l && on?.getBoundingClientRect) l.scrollLeft += on.getBoundingClientRect().left - l.getBoundingClientRect().left - 16;
  };
  // ---- showing a step ----
  const show = (i, how) => {
    if (steps[cur] && li(steps[cur])) keepDraft(steps[cur]);
    cur = Math.max(0, Math.min(steps.length - 1, i));
    const id = steps[cur];
    $$(".step").forEach(n => n.hidden = n.dataset.step !== id);
    const node = li(id); clearErrors(node);
    if (!(id in snap)) snap[id] = plain(fieldsOf(id));
    const isLast = id === last();   // Controls is last: Finish setup lives here, and it can't be skipped
    $("#wizback").disabled = cur === 0;
    $("#wizskip").hidden = isLast || !(s.setupSteps[cur]?.optional);
    $("#wizskip").textContent = "Skip";
    $("#wiznext").hidden = isLast; $("#finish").hidden = !isLast;
    $("#wiznext").textContent = id === "match" ? "Save and next" : "Next";
    $("#wizmsg").textContent = ""; $("#wizmsg").className = "stepmsg";
    onShow?.(id);
    const url = "/setup/" + (cur + 1);
    if (how === "push" && location.pathname !== url) history.pushState({ step: cur }, "", url);
    else if (how === "replace") history.replaceState({ step: cur }, "", url);
    document.title = `Setup ${cur + 1}/${steps.length}: ${titles[id]} · EXVS2 Client`;
    drawProgress(); persist();
    if (how !== "replace") { window.scrollTo?.(0, 0); $("h2", node)?.setAttribute("tabindex", "-1"); $("h2", node)?.focus?.({ preventScroll: true }); }
  };
  const go = i => show(i, "push");
  // ---- Next / Skip / Back ----
  const bad = (text) => { $("#wizmsg").className = "stepmsg bad"; $("#wizmsg").textContent = text; };
  const next = async btn => {
    const id = steps[cur], node = li(id); clearErrors(node);
    btn.disabled = true; $("#wizmsg").className = "stepmsg"; $("#wizmsg").textContent = "Checking…";
    try {
      // Step 1: a folder picked but not set up yet is set up now (one press does it); none at all asks for one.
      if (id === "folder") {
        const q = window.exvs2QuickStart;
        if (q?.pending()) { $("#wizmsg").textContent = "Setting up your game folder…"; if (!(await q.run())) { bad("Setup didn't finish. Fix the line above, or press Skip."); return; } }
        if (!(q?.count() > 0) && !window.exvs2QuickStartApplied) { fieldError(node, "qs-folders", "Pick your game folder first, or press Skip."); bad("Pick your game folder first, or press Skip."); return; }
        mark(id, "done"); go(cur + 1); return;
      }
      // Step 2: New card needs nothing; Import needs the Import button pressed (or switch back to New card).
      if (id === "card") {
        const p = ($(".picpath", node)?.value || "").trim();
        if (p) {
          let st = {}; try { st = await api("/api/imagesource"); } catch { }
          if (!st.imported) { fieldError(node, "s-picpath", "Press Import to copy the pictures, or clear the folder."); bad("Press Import under Pictures first, or clear that folder."); return; }
        }
        if ($("input[name=cardmode]:checked")?.value === "import" && !prog.done.includes(id)) { bad("Press Preview, then Import. Or pick New card."); return; }
        mark(id, "done"); go(cur + 1); return;
      }
      const need = changed(id) || secretTyped(id) || (!s.setupComplete && !prog.done.includes(id));
      if (!need) { mark(id, "done"); go(cur + 1); return; }
      if (id === "match") {
        const r = await api("/api/op/setup/check", { step: id, fields: fieldsOf(id) });
        if (!r.ok) { if (r.errors && r.errors["s-plainhttp"]) window.exvs2SetupPlainNeeded?.(); for (const [k, m] of Object.entries(r.errors || {})) fieldError(node, k, m); bad("Check the highlighted box, or press Skip."); return; }
        // HTTPS-first: if the server already picked a working https:// address, use it (no prompt).
        if (r.preferredMatchUrl) {
          const m = splitMatchUrl(r.preferredMatchUrl);
          if ($("#s-match")) $("#s-match").value = m.addr;
          if ($("#s-matchport")) $("#s-matchport").value = m.port;
          if ($("#s-plainhttp")) $("#s-plainhttp").checked = false;
        }
        if (r.preferredMasters && $("#s-master")) $("#s-master").value = r.preferredMasters.join(" ");
        $("#s-match")?.dispatchEvent(new Event("input"));
      }
      $("#wizmsg").textContent = "Saving…";
      // A step with no save handler (or a typo in the map) must never block Next with a raw JS error.
      if (typeof save[id] !== "function") { mark(id, "done"); go(cur + 1); return; }
      const msg = await keepScroll(() => save[id]());
      snap[id] = plain(fieldsOf(id));
      mark(id, "done");
      go(cur + 1);
      $("#wizmsg").className = "stepmsg ok"; $("#wizmsg").textContent = (typeof msg === "string" ? msg : "Saved.") + ` (${titles[id]})`;
    } catch (err) {
      const m = err.message || String(err);
      // Never write the same line into both the step body and #wizmsg (that doubled the hook error on the server step).
      if (id === "match" && /hook/i.test(m)) {
        const ban = $("#s-hook-needed");
        if (ban) ban.hidden = false;
        bad("Install the hook (step 2) to play online.");
      } else {
        bad(m);
      }
    } finally { btn.disabled = false; }
  };
  const skip = () => { const id = steps[cur]; for (const [k, v] of Object.entries(snap[id] || {})) setField(k, v); mark(id, "skipped"); go(cur + 1);
    const later = { folder: "on Cabs.", hook: "on Hook settings.", card: "on My card or Cabs.", match: "on Servers.", cabsettings: "on Cabs or Game folders.", controller: "on Controls." }[id];
    $("#wizmsg").className = "stepmsg"; $("#wizmsg").textContent = later
      ? `Skipped ${titles[id]}. You can do it later ${later}`
      : `Skipped ${titles[id]}. You can change it later in Settings.`; };
  // ---- start ----
  const start = () => {
    $("#wizback").addEventListener("click", () => { if (cur > 0) go(cur - 1); });
    $("#wizskip").addEventListener("click", skip);
    $("#wiznext").addEventListener("click", e => next(e.currentTarget));
    window.addEventListener("popstate", () => { const i = fromUrl(); if (i >= 0) show(i, "none"); });
    $("#steps")?.addEventListener("input", () => keepDraft(steps[cur]));
    $("#steps")?.addEventListener("change", () => keepDraft(steps[cur]));
    // every step's saved values are on screen now; remember them, then put back unsaved typing from this browser
    steps.forEach(id => { snap[id] = plain(fieldsOf(id)); });
    const d = readDraft();
    for (const [id, f] of Object.entries(d)) if (steps.includes(id) && !prog.done.includes(id) && !prog.skipped.includes(id)) for (const [k, v] of Object.entries(f || {})) setField(k, v);
    for (const id of prog.done) li(id)?.classList.add("done");
    for (const id of prog.skipped) li(id)?.classList.add("skipped");
    const u = fromUrl();
    show(u >= 0 ? u : Math.max(0, steps.indexOf(prog.step)), "replace");
  };
  const fromUrl = () => {
    const m = /^\/setup\/([^/]+)\/?$/.exec(location.pathname || "");
    const q = new URLSearchParams(location.search || "").get("step");
    const raw = (m ? decodeURIComponent(m[1]) : q || "").toLowerCase();
    if (!raw) return -1;
    if (SETUP_RETIRED[raw]) return steps.indexOf(SETUP_RETIRED[raw]);
    if (/^\d+$/.test(raw)) { const n = +raw; return n >= 1 && n <= steps.length ? n - 1 : -1; }
    return steps.indexOf(raw);
  };
  return { start, mark, go, clearErrors, fieldError, forgetDraft: () => { try { localStorage.removeItem(SETUP_DRAFT_KEY); } catch { } } };
}

const fillHubLmPick = (sel, lms, current) => {
  const opts = [el("option", { value: "", text: "Hub default" })];
  for (const l of lms || []) {
    const id = l.id || "";
    const label = (l.name || id || "LM") + (l.isDefault ? " (hub default)" : "") + (l.joined ? " (joined)" : "")
      + (typeof l.used === "number" && l.maxCabs != null ? ` · ${l.used}/${l.maxCabs} cabs` : "");
    opts.push(el("option", { value: id, text: label }));
  }
  const cur = current ?? "";
  sel.replaceChildren(...opts);
  sel.value = [...sel.options].some(o => o.value === cur) ? cur : "";
};
// [2026-11-23] Status line after adding every listed master-list server to the server browser.
window.masterImportStatus = function masterImportStatus(imp, hubFilled) {
  if (!imp || imp.ok === false && !imp.added?.length && !imp.already?.length) return "";
  const bits = [];
  if (imp.added?.length) bits.push(`Added ${imp.added.length} server(s) to your browser.`);
  if (imp.already?.length) bits.push(`${imp.already.length} already in your list.`);
  if (imp.failed?.length) bits.push(`Couldn't add ${imp.failed.length}: ${imp.failed[0].error || "unknown error"}.`);
  const name = imp.picked?.name || imp.picked?.label || "";
  if (imp.pick === "kept") bits.push("Your current server was left as the active one.");
  else if (imp.pick === "region" && name) bits.push(`Picked ${name} as the active server (it matches your region ${imp.pickRegion}).`);
  else if (imp.pick === "region-fallback" && name) bits.push(`Picked ${name} as the active server (first on the list; none listed matches your region ${imp.pickRegion}).`);
  else if (imp.pick === "first" && name) bits.push(`Picked ${name} as the active server (first on the list; no region was set to choose a nearer one).`);
  if (imp.hasCard) {
    if (imp.hub && imp.hub.offered) bits.push(hubFilled
      ? `Your card can sign in to ${imp.hub.offered} hub(s); ${imp.hub.name}'s hub is filled in on the LM step.`
      : `Your card can sign in to ${imp.hub.offered} listed hub(s).`);
    if (imp.hub && imp.hub.skipped) bits.push(`${imp.hub.skipped} listed server(s) have no card sign-in hub.`);
  } else if ((imp.added?.length || 0) + (imp.already?.length || 0) > 0) {
    bits.push("No card on this Client, so hubs were not joined.");
  }
  return bits.join(" ");
};
// [2026-11-23] Prefill a listed server's hub host, port and card sign-in. Must not change LM mode:
// Local LM stays selected until the operator picks Relay in Setup step 5 (LM) or Settings → LM.
// Auto-join of every master-list hub should call this (or the same fields) and never set mode.
function fillListedHub(fields, hub, passUrl, card) {
  if (!hub) return;
  if (fields?.host) fields.host.value = hub.host || "";
  if (fields?.port) fields.port.value = hub.port || 48100;
  card?.use(hub, passUrl);
}
// [2026-11-20 card sign-in] A hub listed on the master list can let players in with their own card instead of the
// shared relay token: the server's matchmaker signs a short pass for the card and the hub checks it. The pass address
// and the hub's key fingerprint come from the master list, never typed; the token stays for hubs that don't list.
const cardSignin = ({ check, hint, tokenRow, lm, help }) => {
  const st = { passUrl: lm?.hubPassUrl || "", hubKey: lm?.hubKey || "" };
  const draw = () => {
    if (!check) return;
    const can = !!(st.passUrl && st.hubKey);
    check.disabled = !can; if (!can) check.checked = false;
    if (tokenRow) tokenRow.hidden = check.checked;
    if (help) help.hidden = !!check.checked;   // [2026-11-23] "ask for this token" is stale when card sign-in is on
    if (hint) hint.textContent = !can
      ? "No relay token? Pick a server's hub from the master list: if its hub offers card sign-in, your card gets you in."
      : check.checked
        ? `Your card signs in to this hub (passes from ${st.passUrl}). No relay token needed. Your stats and leaderboard stay with your card on every server.`
        : "This hub offers card sign-in. Tick the box to join with your card instead of a relay token.";
  };
  check?.addEventListener("change", draw);
  if (check) check.checked = (lm?.hubAuth || "token") === "card";
  draw();
  return {
    on: () => !!check?.checked,
    use: (hub, passUrl) => { st.passUrl = hub?.cardSignin && passUrl ? passUrl : ""; st.hubKey = hub?.cardSignin ? hub.hubKey || "" : ""; if (check) check.checked = !!st.passUrl; draw(); },
    lm: () => check?.checked ? { hubAuth: "card", hubPassUrl: st.passUrl, hubKey: st.hubKey } : { hubAuth: "token", hubPassUrl: st.passUrl, hubKey: st.hubKey },
    auth: () => check?.checked ? { auth: "card", passUrl: st.passUrl, hubKey: st.hubKey } : {},
  };
};
const bindHubLmPicker = ({ input, pick, button, msg, host, port, token, card }) => {
  if (!input || !pick || !button) return;
  pick.addEventListener("change", () => { input.value = pick.value; });
  button.addEventListener("click", async () => {
    msg.hidden = false; msg.className = "muted"; msg.textContent = "Loading LMs from the hub…";
    button.disabled = true;
    try {
      const r = await api("/api/op/lm/hub-lms", { host: host(), port: port(), token: card?.on() ? "" : token() || "", ...(card?.auth() || {}) });
      if (!r.ok && !(r.lms && r.lms.length)) { msg.className = "bad"; msg.textContent = r.message || "The hub didn't list any LMs."; return; }
      fillHubLmPick(pick, r.lms, input.value.trim());
      if (pick.value) input.value = pick.value;
      msg.className = "muted";
      msg.textContent = r.message || (r.lms.length ? `The hub listed ${r.lms.length} LM${r.lms.length === 1 ? "" : "s"}. Pick one or leave LM name blank for the hub default.` : "The hub listed no public LMs.");
    } catch (e) { msg.className = "bad"; msg.textContent = e.message || String(e); }
    finally { button.disabled = false; }
  });
};


// [2026-12-04] Cab and LM address dropdowns end with "Custom IP…", which shows a small text box.
// Auto and a listed address stay the usual choice. A saved address that isn't in the list is shown as the custom value.
const CUSTOM_IP = "__custom__";
function ipPickerText(k, fb) { try { return window.t ? window.t(k) : fb; } catch { return fb; } }
function isIPv4(s) {
  const t = String(s || "").trim();
  if ((t.match(/\./g) || []).length !== 3) return false;
  return t.split(".").every(p => p !== "" && /^\d+$/.test(p) && +p >= 0 && +p <= 255);
}
function ipPickerErrorText() { return ipPickerText("common.that_isnt_a_valid_address", "That isn't a valid address, like 192.168.1.69."); }
function ipPickerRoot(sel) { return sel?.closest?.(".ippick") || sel; }
function ipPickerValue(sel) {
  const root = ipPickerRoot(sel);
  const s = root?.querySelector?.("select") || sel;
  if (!s) return "";
  if (s.value === CUSTOM_IP) return (root.querySelector(".ipcustom")?.value || "").trim();
  return (s.value || "").trim();
}
function ipPickerShowCustom(root, on) {
  const input = root.querySelector(".ipcustom");
  const err = root.querySelector(".ippick-err");
  if (input) { input.hidden = !on; input.setAttribute("aria-hidden", on ? "false" : "true"); }
  if (!on) {
    if (err) { err.hidden = true; err.textContent = ""; }
    input?.removeAttribute("aria-invalid");
  }
}
function ipPickerCheck(sel, { allowEmpty = false, allowAuto = false } = {}) {
  const root = ipPickerRoot(sel);
  const s = root?.querySelector?.("select") || sel;
  const input = root.querySelector(".ipcustom");
  let err = root.querySelector(".ippick-err");
  if (!err) { err = el("p", { class: "fielderr ippick-err", role: "alert", hidden: "" }); root.append(err); }
  const v = ipPickerValue(s);
  const ok = (allowEmpty && v === "") || (allowAuto && v.toLowerCase() === "auto") || isIPv4(v);
  if (s.value === CUSTOM_IP && !ok) {
    err.hidden = false; err.textContent = ipPickerErrorText();
    input?.setAttribute("aria-invalid", "true");
    return false;
  }
  err.hidden = true; err.textContent = "";
  input?.removeAttribute("aria-invalid");
  return true;
}
function fillIpPicker(sel, { choices = [], current = "", keepAuto = false, allowEmpty = false, placeholder } = {}) {
  if (!sel) return sel;
  let root = sel.closest(".ippick");
  if (!root) { root = el("div", { class: "ippick" }); sel.replaceWith(root); root.append(sel); }
  let input = root.querySelector(".ipcustom");
  if (!input) {
    input = el("input", { class: "ipcustom", type: "text", inputmode: "decimal", autocomplete: "off", spellcheck: "false",
      placeholder: placeholder || "192.168.1.69", "aria-label": ipPickerText("common.custom_ip", "Custom IP…"), hidden: "" });
    root.append(input);
    input.addEventListener("input", () => ipPickerCheck(sel, { allowEmpty, allowAuto: keepAuto }));
  }
  if (!root.querySelector(".ippick-err")) root.append(el("p", { class: "fielderr ippick-err", role: "alert", hidden: "" }));
  const kids = [];
  if (keepAuto) kids.push(sel.querySelector('option[value="auto"]') || el("option", { value: "auto", text: "Auto (on the cabs' network; skips VPN adapters)" }));
  if (allowEmpty && !current) kids.push(el("option", { value: "", text: "Not set" }));
  const seen = new Set(kids.map(o => o.value));
  for (const c of choices) {
    const value = c.value ?? c.ip;
    if (!value || value === CUSTOM_IP || seen.has(value) || (keepAuto && value === "auto")) continue;
    seen.add(value);
    kids.push(el("option", { value, text: c.label ?? c.text ?? `${c.ip} (${c.name})` }));
  }
  kids.push(el("option", { value: CUSTOM_IP, text: ipPickerText("common.custom_ip", "Custom IP…"), "data-i18n": "common.custom_ip" }));
  sel.replaceChildren(...kids);
  const cur = (current || "").trim();
  const listed = cur && [...sel.options].some(o => o.value === cur);
  if (listed) { sel.value = cur; input.value = ""; ipPickerShowCustom(root, false); }
  else if (!cur && keepAuto) { sel.value = "auto"; input.value = ""; ipPickerShowCustom(root, false); }
  else if (!cur && allowEmpty) { sel.value = ""; input.value = ""; ipPickerShowCustom(root, false); }
  else { sel.value = CUSTOM_IP; input.value = cur; ipPickerShowCustom(root, true); }
  if (!sel._ipPickerBound) {
    sel._ipPickerBound = true;
    sel.addEventListener("change", () => {
      const on = sel.value === CUSTOM_IP;
      ipPickerShowCustom(root, on);
      if (on) { input.focus(); input.select(); }
      else ipPickerCheck(sel, { allowEmpty, allowAuto: keepAuto });
    });
  }
  return root;
}
function fillLanSelect(sel, choices, current) {
  fillIpPicker(sel, { choices: (choices || []).map(c => ({ value: c.ip, label: `${c.ip} (${c.name})` })), current: current || "auto", keepAuto: true });
}
function syncLmModeClass(root, mode) {
  if (!root) return;
  root.classList.toggle("relay", mode === "relay");
  root.classList.toggle("official", mode === "official");
  root.classList.toggle("lite", mode === "lite");
  root.classList.toggle("custom", mode === "custom");
  root.classList.toggle("local", mode === "local");
  root.classList.toggle("standin", mode === "local" || mode === "relay");
}
// [2026-11-21] Builds lm.bootSettings from the Settings form; keeps groups 1-2 and raw patches it doesn't show. null = all as captured.
function lmBootFromForm(prev) {
  const num = id => { const v = ($(id)?.value ?? "").trim(); return v === "" ? null : +v; };
  const b = { ...(prev || {}) }, groups = [...(b.groups || [])];
  groups[0] = { ...(groups[0] || {}), freePlay: num("#lmbootfree"), timeRental: num("#lmbootrental"), battleMode: num("#lmbootbattle"), cpuMode: num("#lmbootcpu"), trainingMode: num("#lmboottraining"), connectionNum: num("#lmbootgroup") };
  if ($("#lmbootg1cabs") || $("#lmbootg1battle") || $("#lmbootg1cpu"))
    groups[1] = { ...(groups[1] || {}), connectionNum: num("#lmbootg1cabs"), battleMode: num("#lmbootg1battle"), cpuMode: num("#lmbootg1cpu") };
  if ($("#lmbootg2cabs") || $("#lmbootg2battle") || $("#lmbootg2cpu"))
    groups[2] = { ...(groups[2] || {}), connectionNum: num("#lmbootg2cabs"), battleMode: num("#lmbootg2battle"), cpuMode: num("#lmbootg2cpu") };
  b.groups = groups; b.totalConnectionNum = num("#lmboottotal");
  // [2026-11-25] Peer sync (in-store team list). Kept when the form has no control for it; counted in "empty" so a
  // save no longer drops it (that is how data/client.json lost peerSync at 13:47 PT).
  if ($("#lmbootpeersync")) { const v = $("#lmbootpeersync").value; b.peerSync = v === "" ? null : v === "1"; }
  const empty = b.totalConnectionNum == null && !(b.raw || []).length && b.peerSync == null && b.lanMatching == null
    && b.groups.every(g => !g || Object.values(g).every(v => v == null));
  return empty ? null : b;
}
function secretStatus(el, set) {
  if (!el) return;
  el.textContent = set ? "Saved" : "Not set";
  el.classList.toggle("saved", !!set);
  el.classList.toggle("unset", !set);
}
function csvIps(s) { return (s || "").split(/[,\s]+/).map(x => x.trim()).filter(Boolean); }
function lmModeTitle(mode) {
  return ({ local: "Stand-in LM · Local", relay: "Stand-in LM · Relay", official: "Official LM", lite: "Lite Monitor", custom: "Custom LM", off: "LM · Off" })[String(mode || "").toLowerCase()] || ("LM · " + (mode || "unknown"));
}
function lmLiveStatusText(lm) {
  if (!lm) return "Checking LM status…";
  const mode = String(lm.mode || "").toLowerCase();
  const state = String(lm.state || "").toLowerCase();
  const on = ["running", "checking", "blocked"].includes(state);
  const title = lmModeTitle(mode);
  if ((mode === "local" || mode === "relay") && on)
    return "The built-in stand-in LM (" + (mode === "relay" ? "Relay" : "Local") + ") is running inside this Client. It has no separate window." + (lm.message ? " " + lm.message : "");
  if (state === "error") return lm.message || (title + " has an error.");
  if (on) return lm.message || (title + " is " + state + ".");
  return (lm.message || "LM is stopped.") + " Current mode is still " + title + ".";
}
// [2026-12-02] The LM change preview is a pop-up in the middle of the screen with Cancel and the confirm button inside it
// (it used to open at the bottom of the page with its confirm button out on the page's Save row).
function hideLmPreview() {
  const box = $("#lmpreview");
  if (box) box.hidden = true;
  document.documentElement.classList.remove("lmpv-open");
  const b = $("#save");
  if (b) { b.disabled = false; if (b.dataset.saveLabel) b.textContent = b.dataset.saveLabel; }
}
function showLmPreview(p) {
  const box = $("#lmpreview");
  if (!box) return;
  const rows = p.rows || [];
  if ($("#lmpvrows")) $("#lmpvrows").replaceChildren(...(rows.length ? rows.map(r => el("tr", {}, el("td", { text: r.file }), el("td", { text: r.setting }), el("td", { text: r.before }), el("td", { text: r.after }))) : [el("tr", {}, el("td", { colspan: 4, class: "muted", text: "Nothing to change." }))]));
  const notes = p.notes || [];
  if ($("#lmpvnotes")) $("#lmpvnotes").replaceChildren(...notes.map(n => el("li", { text: n })));
  const warn = !p.canConfirm || p.stopThenSave || p.cabsRunning;
  if ($("#lmpvwarn")) { $("#lmpvwarn").hidden = !warn; $("#lmpvwarn").textContent = p.message || ""; }
  const ok = $("#lmpvconfirm");
  if (ok) { ok.textContent = p.stopThenSave ? "Stop the LM and save" : "Save"; ok.disabled = !p.canConfirm; ok.classList.toggle("danger", !!p.stopThenSave); }
  const m = $("#lmpvmsg");
  if (m) {
    m.className = "stepmsg lmpv-msg" + (p.canConfirm ? "" : " bad");
    m.textContent = p.canConfirm
      ? (p.stopThenSave ? "Review the changes, then press Stop the LM and save. The LM stops, the changes are saved, and it starts again." : "Review the changes, then press Save again to apply them.")
      : (p.message || "These LM settings can't be saved now.");
  }
  // On <body>, so no parent's transform or overflow can pull a fixed pop-up out of the middle of the screen.
  if (box.parentNode !== document.body) document.body.append(box);
  box.hidden = false;
  document.documentElement.classList.add("lmpv-open");
  try { ((ok && !ok.disabled) ? ok : $("#lmpvcancel"))?.focus({ preventScroll: true }); } catch { }
}
document.addEventListener("keydown", e => {
  const box = document.getElementById("lmpreview");
  if (!box || box.hidden) return;
  if (e.key === "Escape") { e.preventDefault(); document.getElementById("lmpvcancel")?.click(); return; }
  if (e.key === "Tab") {   // keep focus inside the pop-up
    const f = [...box.querySelectorAll("button:not([disabled]),a[href],input,select,textarea")].filter(x => x.offsetParent !== null);
    if (!f.length) return;
    const first = f[0], last = f[f.length - 1];
    if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  }
});
function lmPathHint(el, saved, suggested, label) {
  if (!el) return;
  if (saved) { el.textContent = ""; return; }
  el.textContent = suggested ? `Suggested: ${suggested}` : (label || "");
}


function picCatLabel(k) {
  return ({ mobile_suits: "mobile suits", pilots: "pilots", gauges: "gauges", titles: "titles", navis: "navis", customize: "customize previews", data: "name lists", other: "other" })[k] || k;
}
function importSummary(r) {
  const added = r.picturesAdded || 0, had = r.picturesSkipped || 0;
  const n = (r.copied || 0) + (r.updated || 0) + (r.unchanged || 0);
  const from = r.source || r.importedFrom;
  let s = n ? `Pictures: ${added} added, ${had} already here and kept` : (r.removed ? "Imported pictures removed." : "No pictures imported yet.");
  if (n && from) s += " (from " + from + ")";
  if (n && r.importedAt) s += " on " + new Date(r.importedAt).toLocaleString();
  if (n) s += ".";
  const cats = Object.entries(r.categories || {}).filter(([, c]) => c).map(([k, c]) => c + " " + picCatLabel(k)).join(", ");
  if (cats) s += " In this Client: " + cats + ".";
  const lists = (r.copied || 0) - added;
  const bits = [];
  if (lists > 0) bits.push(lists + " name list" + (lists === 1 ? "" : "s") + " added");
  if (r.updated) bits.push(r.updated + " name list" + (r.updated === 1 ? "" : "s") + " updated");
  if (bits.length) s += " " + bits.join(", ") + ".";
  if (r.skipped) s += " " + r.skipped + " skipped" + (r.skipReasons && r.skipReasons.length ? " (" + r.skipReasons.slice(0, 3).join("; ") + ")" : "") + ".";
  if (r.error) s += " " + r.error;
  return s;
}
// [2026-11-21] Shared Import pictures widget (Settings and Setup): path, detected folders, progress, summary, remove.
function mountImageImport(host, { onDone } = {}) {
  if (!host) return;
  const path = $(".picpath", host), cands = $(".piccands", host), go = $(".picimport", host), rm = $(".picremove", host), zipBtn = $(".piczip", host);
  zipBtn?.addEventListener("click", e => { e.preventDefault(); busy(zipBtn, () => browsePath(path, "zip")); });
  const bar = $(".imgprog", host), fill = $("span", bar) || bar, state = $(".picstate", host);
  const setBar = (on, pct) => { if (!bar) return; bar.hidden = !on; if (fill && fill !== bar) fill.style.width = Math.max(0, Math.min(100, pct || 0)) + "%"; };
  const show = r => {
    if (!state) return;
    state.textContent = r.error && !r.finished ? r.error : importSummary(r);
    state.className = "hint picstate" + (r.error ? " bad" : (r.imported || ((r.copied || 0) + (r.updated || 0) + (r.unchanged || 0)) > 0) && !r.removed ? " ok" : "");
    if (rm) rm.hidden = !(r.imported || ((r.copied || 0) + (r.updated || 0) + (r.unchanged || 0) > 0 && !r.removed));
  };
  const poll = async () => {
    for (;;) {
      const r = await api("/api/op/images/import");
      setBar(!!r.running, r.total ? (r.doneFiles || 0) / r.total * 100 : 0);
      show(r);
      if (!r.running) return r;
      await new Promise(ok => setTimeout(ok, 300));
    }
  };
  const fillCands = list => {
    if (!cands) return;
    const rows = list || [];
    cands.hidden = rows.length === 0;
    const cur = (path?.value || "").trim();
    cands.replaceChildren(el("option", { value: "", text: rows.length ? "Detected folders" : "No folder detected" }),
      ...rows.map(x => el("option", { value: x.path, text: x.label || x.path })));
    if (path && !cur && rows[0]) path.value = rows[0].path;
  };
  let previewGen = 0;
  const previewFolder = async () => {
    const folder = (path?.value || "").trim();
    if (!state) return;
    if (!folder) return;
    if (bar && !bar.hidden) return;   // import already running
    const gen = ++previewGen;
    try {
      const r = await api("/api/op/images/import/preview", { folder });
      if (gen !== previewGen) return;
      const add = r.picturesAdded || 0, had = r.picturesSkipped || 0, lists = Math.max(0, (r.copied || 0) - add) + (r.updated || 0);
      state.className = "hint picstate";
      state.textContent = (add || had || lists)
        ? `Found ${add + had} picture${add + had === 1 ? "" : "s"}: ${add} to add, ${had} already here (kept, never added twice)${lists ? `, plus ${lists} name list${lists === 1 ? "" : "s"} to add or refresh` : ""}. Press Import to copy the missing ones. The source is not changed.`
        : "No pictures found there.";
    } catch (e) {
      if (gen !== previewGen) return;
      state.className = "hint picstate bad";
      state.textContent = (e && e.message) || "That folder doesn't look like a Server Infinite pictures folder.";
    }
  };
  let previewTimer = 0;
  const schedPreview = () => { previewGen++; clearTimeout(previewTimer); previewTimer = setTimeout(previewFolder, 300); };
  path?.addEventListener("input", schedPreview);
  path?.addEventListener("change", schedPreview);
  api("/api/imagesource").then(r => {
    fillCands(r.candidates);
    if (r.imported || r.importedFrom) show({ ...r, source: r.importedFrom, imported: r.imported });
    else if ((path?.value || "").trim()) previewFolder();
  }).catch(() => { });
  cands?.addEventListener("change", () => { if (cands.value && path) { path.value = cands.value; previewFolder(); } });
  go?.addEventListener("click", e => busy(e.target, async () => {
    const folder = (path?.value || "").trim();
    if (!folder) { if (state) { state.className = "hint picstate bad"; state.textContent = "Pick the old Server Infinite folder, its wwwroot, its images folder, or a .zip."; } return; }
    setBar(true, 0);
    if (state) { state.className = "hint picstate"; state.textContent = "Importing…"; }
    await api("/api/op/images/import", { folder });
    const r = await poll();
    if (r.error) throw new Error(r.error);
    banner("Pictures imported.");
    onDone?.(r);
  }));
  rm?.addEventListener("click", e => busy(e.target, async () => {
    if (!confirm("Remove the imported pictures from this Client? The old card server folder is not changed. The Client will use the live folder if one is set, or show name tiles.")) return;
    const r = await api("/api/op/images/imported/remove", {});
    setBar(false, 0);
    show({ removed: true, imported: false });
    banner("Imported pictures removed.");
    onDone?.(r);
  }));
}


function fillBackupsList() {
  const box = $("#backupslist"); if (!box) return Promise.resolve();
  const msg = $("#backupsmsg");
  const say = (text, kind) => { if (!msg) return; msg.hidden = !text; msg.className = "hint" + (kind ? " " + kind : ""); msg.textContent = text || ""; };
  const srcLabel = s => s === "ours" ? "ours" : s === "third-party" ? "third-party" : "user";
  const kindLabel = k => k === "hook" ? "Hook" : k === "card-reader" ? "Card reader" : "Config";
  const when = at => { try { const d = new Date(at); return isNaN(d) ? "" : d.toLocaleString(); } catch { return ""; } };
  const render = data => {
    const folders = data.folders || [];
    if (!folders.length) { box.replaceChildren(el("p", { class: "muted", text: "No game folders yet. Add one on Game folders, then you can back up its hooks, configs and card reader here." })); return; }
    box.replaceChildren(...folders.map(f => {
      const head = el("div", { class: "row" },
        el("h3", { class: "grow", text: f.name || "Folder" }),
        el("button", { type: "button", class: "ghost", text: "Open folder", onclick: ev => busy(ev.currentTarget, async () => {
          try { await api("/api/op/backups/open", { folder: f.id || f.name }); say("Opened " + (f.name || "the backups folder") + ".", "ok"); }
          catch (err) { say(err.message || String(err), "bad"); }
        }) }),
        el("button", { type: "button", class: "ghost", text: "Back up now", onclick: ev => busy(ev.currentTarget, async () => {
          const r = await api("/api/op/backups/now", { folder: f.id || f.name });
          say((r.count ? "Copied " + r.count + " file(s) into exvs2-backups for " + f.name + "." : "Nothing new to copy in " + f.name + " (already backed up, or no hooks, configs or card reader there)."), "ok");
          await fillBackupsList();
        }) })
      );
      const run = f.running ? el("p", { class: "banner warn", text: "This cab is running: restore is blocked until you close it. (" + f.running + ")" }) : null;
      const entries = (f.entries || []).slice().reverse();
      const list = entries.length ? el("ul", { class: "plain" }, ...entries.map(e => {
        const unofficial = e.kind === "hook" && !e.official;
        const unsupportedCard = e.kind === "card-reader" && !e.supportedCard;
        const bits = [when(e.at), kindLabel(e.kind), e.originalName, srcLabel(e.source), e.version, e.sha256 ? e.sha256.slice(0, 8) + "…" : null, e.note].filter(Boolean);
        const li = el("li", {},
          el("span", { text: bits.join(" · ") + " " }),
          el("button", { type: "button", class: "ghost", text: "Restore", disabled: !!f.running, title: f.running ? "Close the cab first." : unofficial ? "Restoring this hook blocks online play." : unsupportedCard ? "Restoring this card reader leaves online play off." : "Restore this copy. The current file is backed up first.", onclick: ev => busy(ev.currentTarget, async () => {
            if (unofficial && !confirm("Restoring this hook will block online play, because it isn't the official EXVS2 hook. Offline and local play still work. Restore it anyway?")) return;
            if (unsupportedCard && !confirm("Restoring this card reader leaves online play off, because it isn't a supported one. Offline play still works. Card files in this folder are left as they are. Restore it anyway?")) return;
            const r = await api("/api/op/backups/restore", { folder: f.id || f.name, id: e.id });
            say(r.message || "Restored.", (r.unofficialHook || r.unsupportedCardReader) ? "warn" : "ok");
            await fillBackupsList();
          }) })
        );
        if (unofficial) li.append(el("p", { class: "hint", text: "This hook isn't official. Restoring it blocks online play." }));
        if (unsupportedCard) li.append(el("p", { class: "hint", text: "This card reader isn't a supported one. Restoring it leaves online play off." }));
        return li;
      })) : el("p", { class: "muted", text: "No backups in this folder yet." });
      return el("div", { class: "backup-folder" }, head, run, list);
    }));
  };
  return api("/api/op/backups").then(render).catch(err => { box.replaceChildren(el("p", { class: "muted", text: err.message || String(err) })); });
}

pages.settings = async () => {
  // [2026-11-21] Image source: import a copy into the Client, with the live folder as a per-file fallback.
  const imgState = async () => { try { const r = await api("/api/imagesource"); $("#imgpath").value = r.setting || "";
    const live = r.liveFolder || r.folder;
    $("#imgstate").textContent = r.source === "imported"
      ? `Using the imported copy${live ? "; fallback " + live + (r.detected ? " (found automatically)" : "") : ""}.`
      : r.available ? `Using ${live}${r.detected ? " (found automatically)" : ""}: pictures ${r.images ? "yes" : "no"}, names ${r.data ? "yes" : "no"}.`
      : "No image folder found yet: the card editor and room pages show text tiles."; } catch { } };
  if ($("#imgform")) {
    $("#imgform").addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => { await api("/api/op/imagesource", { folder: val("imgpath") }); banner("Image source folder saved."); await imgState(); }); });
    $("#imgauto").addEventListener("click", e => busy(e.target, async () => { await api("/api/op/imagesource", { folder: "" }); banner("Finding the image folder automatically."); await imgState(); }));
    imgState();
  }
  mountImageImport($("#picimp"), { onDone: imgState });
  mountPortEditor($("#portsec .portbox"));
  // [2026-11-20 split cabs] listen.extraGame in cardserver.json: which game port sends its cabs to which saved server
  api("/api/op/settings").then(st => {
    const routes = st.cabRoutes || []; const host = $("#portsec"); if (!routes.length || !host) return;
    // [2026-11-22] every port in one list with the user's own saved server names, "uses" instead of an arrow
    host.append(el("div", { class: "card", id: "cabroutes" }, el("h3", { text: "Cabs per matchmaking server" }),
      el("p", { class: "hint", text: "The Matchmaking server dropdown on Cabs and Game folders sets each cab's config.ini Server= port. Cabs on each port use this server:" }),
      el("ul", { class: "plain" },
        el("li", { text: `Port ${st.gamePort ?? 28080} uses ${st.baseServer || st.matchLabel || "the active server"} (the active server)` }),
        ...routes.map(r => el("li", { text: `Port ${r.port} uses ${r.server}` + (!r.found ? " (no saved server with that name: these cabs fall back to the active server)" : !r.secretSet ? " (no key saved for it: presence and filters won't reach it)" : "") })))));
  }).catch(() => { });
  if (!status.operatorAccess) return banner("Operator only.", "warn");
  window.mountHookOptions?.("#hookopts", "#hookopts-msg");
  mountRestoreOriginalExe($("#restore-exe"));
  // [2026-11-22] Event mode lives inline in Settings > Event mode (event.js)
  window.exvs2EventSettings?.().catch(e => banner(e.message || String(e), "warn"));
  const roomAuto = $("#roomauto");
  if (roomAuto) {
    try { const p = await api("/api/op/parity"); roomAuto.checked = p.roomAutoOpen !== false; } catch { }
    roomAuto.addEventListener("change", e => busy(e.target, async () => {
      await api("/api/op/parity", { roomAutoOpen: e.target.checked });
      banner(e.target.checked ? "Current room will open when a match starts." : "Current room will stay closed when a match starts.");
    }));
  }
  const s = await api("/api/op/settings");
  let pendingLmSave = false, lmSetPending = null, lmSetState = status?.lm?.state;
  const continueDiag = $("#continuehookdiag");
  if (continueDiag) {
    continueDiag.checked = !!s.continueHookDiagnostics;
    continueDiag.addEventListener("change", e => busy(e.target, async () => {
      try { await api("/api/op/settings", { continueHookDiagnostics: e.target.checked }); }
      catch (err) { e.target.checked = !e.target.checked; throw err; }
    }));
  }
  const paintLmLive = st => {
    const lm = (st || status || {}).lm;
    if ($("#lmstatus")) $("#lmstatus").textContent = lmLiveStatusText(lm);
    if ($("#lmmodeset")) { $("#lmmodeset").textContent = lm?.modeLine ? lm.modeLine.text : ""; $("#lmmodeset").hidden = !lm?.modeLine; }
    { const row = $("#singleiprow"), cb = $("#singleip");   // ticked = the cab and the LM share this PC's address (one cab)
      if (row && cb && lm) { row.hidden = lm.mode !== "local"; cb.checked = !!lm.singleIp; cb.disabled = !lm.oneCab; } }
    lmSetState = lm && lm.state;
    const b = $("#lmsettoggle"); if (!b) return;
    const v = lmToggleView(lmSetState, lmSetPending);
    b.textContent = v.label; b.disabled = v.disabled; b.hidden = false; b.dataset.action = v.action || "";
    b.classList.toggle("ghost", !v.primary);
  };
  paintLmLive(status);
  $("#singleip")?.addEventListener("change", e => busy(e.target, async () => {
    const on = e.target.checked;
    try {
      const r = await api("/api/op/lm/quick/single", { on });
      if (!r.ok) { banner(r.message || "Couldn't change it.", "warn"); e.target.checked = !on; return; }
      location.reload();   // the saved LM address changed: reload so Save below doesn't write the old one back
    } catch (err) { banner(err.message || String(err), "warn"); e.target.checked = !on; }
  }));
  pollVisible(async () => { paintLmLive(await loadStatus()); }, 3000);
  $("#lmsettoggle")?.addEventListener("click", async e => {
    const action = e.currentTarget.dataset.action; if (!action || lmSetPending) return;
    lmSetPending = action; paintLmLive({ lm: { ...(status && status.lm || {}), state: lmSetState } });
    try { await (action === "stop" ? apiConfirm("/api/op/lm/stop") : api("/api/op/lm/" + action, {})); }
    catch (err) { if (err.code !== "cancelled") banner(err.message, "bad"); }
    finally { lmSetPending = null; try { paintLmLive(await loadStatus()); } catch { paintLmLive(status); } }
  });
  $("#name").value = s.name; $("#activesrv").textContent = s.matchLabel && s.matchUrl ? `${s.matchLabel} (${s.matchUrl})` : s.matchUrl || "none (offline)";
  if ($("#plainhttpwarn")) $("#plainhttpwarn").hidden = !plainHttpPublic(s.matchUrl || "");
  // HTTPS is used by itself when the server offers it; the one choice is to keep the plain HTTP address.
  if ($("#plainhttprow")) $("#plainhttprow").hidden = !s.matchUrl || !(s.httpsMode === "http" || s.httpsUpgradeUrl || /^https:/i.test(s.matchUrl));
  if ($("#plainhttp")) $("#plainhttp").checked = s.httpsMode === "http";
  if ($("#httpsnote")) { $("#httpsnote").hidden = !s.httpsNote; $("#httpsnote").textContent = s.httpsNote || ""; }
  if ($("#plainhttp") && !$("#plainhttp").dataset.bound) {
    $("#plainhttp").dataset.bound = "1";
    $("#plainhttp").addEventListener("change", e => busy(e.target, async () => {
      const list = await api("/api/op/servers");
      const row = (list.servers || []).find(x => x.active);
      if (!row) return;
      const r = await api(`/api/op/servers/${row.id}/edit`, { plainHttp: e.target.checked ? "true" : "false" });
      banner(r.httpsNote || "Saved.");
      location.reload();
    }));
  }
  $("#tagstate").textContent = s.tagSecretFromEnv ? "· private key comes from EXVS2_TAG_SECRET" : s.tagKey ? "· " + (KEY_STATUS[s.tagKey.status]?.[0] || s.tagKey.status) : s.tagSecretSet ? "· private key saved" : "· no key";
  $("#restart").hidden = !s.restartNeeded;
  $("#lmmode").value = s.lm.mode; $("#hub").value = s.lm.hubHost || ""; $("#hubport").value = s.lm.hubPort; $("#hublm").value = s.lm.lm || "";
  const card = cardSignin({ check: $("#cardsignin"), hint: $("#cardhint"), tokenRow: $("#tokenrow"), help: $("#relayhelp"), lm: s.lm });
  if (s.hubCardName && $("#cardhint") && card.on()) $("#cardhint").textContent += ` Card: ${s.hubCardName}.`;
  bindHubLmPicker({ input: $("#hublm"), pick: $("#hublmpick"), button: $("#loadhublms"), msg: $("#hublmsmsg"),
    host: () => val("hub"), port: () => +$("#hubport").value || 48100, token: () => $("#relaytoken").value, card });
  // [2026-11-20 card sign-in] pick a listed server's hub (same master list as Servers > Master list)
  let mlHubs = [];
  $("#loadmlhubs")?.addEventListener("click", e => busy(e.target, async () => {
    const m = $("#mlhubsmsg"); m.hidden = false; m.className = "muted"; m.textContent = "Loading the master list…";
    try {
      const r = await api("/api/op/servers/master");
      mlHubs = (r.servers || []).filter(x => x.hub);
      $("#mlhubpick").replaceChildren(el("option", { value: "", text: mlHubs.length ? "Pick a server" : "No listed server shares its hub" }),
        ...mlHubs.map((x, i) => el("option", { value: String(i), text: `${x.name || x.hub.host} · ${x.hub.host}:${x.hub.port}${x.hub.cardSignin ? " · card sign-in" : " · needs token"}` })));
      m.textContent = !r.ok && !r.stale ? (r.message || "The master server didn't answer (Servers → Master list).") : `${mlHubs.length} listed server(s) share a hub.`;
      if (!r.ok && !r.stale) m.className = "bad";
    } catch (err) { m.className = "bad"; m.textContent = err.message || String(err); }
  }));
  $("#mlhubpick")?.addEventListener("change", () => {
    const x = mlHubs[+$("#mlhubpick").value]; if (!x || $("#mlhubpick").value === "") return;
    fillListedHub({ host: $("#hub"), port: $("#hubport") }, x.hub, x.passUrl, card);
    const m = $("#mlhubsmsg"); m.hidden = false; m.className = "muted";
    m.textContent = x.hub.cardSignin
      ? "Hub filled in with card sign-in. Local LM stays selected. Pick Relay to a hub above to use it, then Save."
      : "Hub filled in. This hub needs its relay token (ask its operator). Local LM stays selected. Pick Relay to a hub above to use it.";
    if (x.hub.cardSignin && $("#lmmode").value === "relay") $("#loadhublms")?.click();
  });
  fillHubLmPick($("#hublmpick"), [], s.lm.lm || "");
  fillLanSelect($("#lanip"), s.lanChoices, s.lm.lanIp);
  { const sel = $("#lanip");
    if (sel) {
      let w = $("#lanipwarn");
      if (!w) { w = el("p", { id: "lanipwarn", class: "fielderr", hidden: "" }); (sel.closest(".ippick") || sel).after(w); }
      const paint = () => { const v = ipPickerValue(sel); const msg = ((s.lanChoices || []).find(c => c.ip === v) || {}).warn || ""; w.textContent = msg; w.hidden = !msg; };
      sel.addEventListener("change", paint);
      sel.closest(".ippick")?.querySelector(".ipcustom")?.addEventListener("input", paint);
      paint();
    } }

  secretStatus($("#relaystatelabel"), s.relayTokenSet);
  secretStatus($("#lmcodestatelabel"), s.lmCodeSet);
  if ($("#relaystatelabel")) $("#relaystate").textContent = "";
  else $("#relaystate").textContent = s.relayTokenSet ? "Saved." : "Not set.";
  if ($("#lmcodestatelabel")) { if ($("#lmcodestate")) $("#lmcodestate").textContent = ""; }
  else if ($("#lmcodestate")) $("#lmcodestate").textContent = s.lmCodeSet ? "Saved." : "Not set.";
  if ($("#officialexe")) $("#officialexe").value = s.lm.officialExePath || "";
  if ($("#liteexe")) $("#liteexe").value = s.lm.liteExePath || "";
  if ($("#customexe")) $("#customexe").value = s.lm.customExePath || "";
  if ($("#customargs")) $("#customargs").value = s.lm.customExeArgs || "";
  if ($("#customworkdir")) $("#customworkdir").value = s.lm.customExeWorkDir || "";
  if ($("#litesub")) $("#litesub").checked = !!s.lm.liteSubLmMode;
  if ($("#litecpu")) $("#litecpu").checked = !!s.lm.liteCpuExclusion;
  if ($("#litedefer")) $("#litedefer").checked = !!s.lm.liteDeferShutdown;
  lmPathHint($("#officialhint"), s.lm.officialExePath, s.suggestedOfficialExe, "Type or browse to vsac29_Release_LM.exe, or add a game folder that has it.");
  lmPathHint($("#litehint"), s.lm.liteExePath, s.suggestedLiteExe, "Type or browse to LiteMonitor.exe (its lmnfig.ini must sit next to it).");
  if ($("#detectms")) $("#detectms").value = s.lm.detectMs ?? 800;
  if ($("#ignoreotherlms")) {
    $("#ignoreotherlms").checked = !!s.lm.ignoreOtherLms;
    const paintIgnore = () => { if ($("#ignoreotherlmsnow")) $("#ignoreotherlmsnow").hidden = !$("#ignoreotherlms").checked; };
    paintIgnore();
    if (!$("#ignoreotherlms").dataset.bound) { $("#ignoreotherlms").dataset.bound = "1"; $("#ignoreotherlms").addEventListener("change", paintIgnore); }
  }
  if ($("#lmseats")) $("#lmseats").value = s.lm.seats ?? 16;
  if ($("#lmtocab")) $("#lmtocab").value = s.lm.lmToCabDelaySeconds ?? 3;
  if ($("#discport")) $("#discport").value = s.lm.discoveryPort ?? 49000;
  if ($("#sessport")) $("#sessport").value = s.lm.sessionPort ?? 48000;
  if ($("#lmgroup")) $("#lmgroup").value = s.lm.group ?? 3;
  if ($("#relayid")) $("#relayid").value = s.lm.relayId || "";
  if ($("#idleseconds")) $("#idleseconds").value = s.lm.idleSeconds ?? 120;
  if ($("#seatconflict")) $("#seatconflict").value = s.lm.seatConflict || "keep";
  if ($("#allowcabs")) $("#allowcabs").value = (s.lm.allowCabs || []).join(", ");
  if ($("#localfallback")) $("#localfallback").checked = s.lm.localFallback !== false;
  if ($("#savereplays")) $("#savereplays").checked = s.lm.saveReplays !== false;
  if ($("#replayfolder")) $("#replayfolder").value = s.lm.replayFolder || "";
  // [2026-11-25] One LM per cab: a row per game folder (its cab IP from config.ini), the LM IP and, for Relay, a hub LM name.
  if ($("#onelmpercab")) {
    $("#onelmpercab").checked = !!s.lm.oneLmPerCab;
    const saved = s.lm.cabLms || [];
    let folders = [];
    try { folders = ((await api("/api/op/games")).folders || []).filter(f => f && f.name); } catch { }
    const names = [...folders.map(f => f.name), ...saved.map(b => b.folder).filter(n => !folders.some(f => f.name === n))];
    $("#cablms").replaceChildren(...(names.length ? names.map(n => {
      const f = folders.find(x => x.name === n), b = saved.find(x => x.folder === n) || {};
      return el("tr", { "data-folder": n }, el("td", { text: n }), el("td", { text: f?.pcbIp || "—" }),
        el("td", {}, fillIpPicker(el("select", { "aria-label": "LM IP for " + n }), { choices: (s.lanChoices || []).map(c => ({ value: c.ip, label: `${c.ip} (${c.name})` })), current: b.lmIp || "", allowEmpty: !b.lmIp })),
        el("td", { class: "percab-hub" }, el("input", { class: "cablmhub", autocomplete: "off", value: b.hubLm || "" })));
    }) : [el("tr", {}, el("td", { colspan: 4, class: "muted", text: "Add game folders first." }))]));
  }
  // [2026-11-21] LM boot settings (stand-in lmSettings): blank = as captured from a real LM.
  { const b = s.lm.bootSettings || {}, g = (b.groups || [])[0] || {}, put = (id, v) => { if ($(id)) $(id).value = v ?? ""; };
    put("#lmbootfree", g.freePlay); put("#lmbootrental", g.timeRental); put("#lmbootbattle", g.battleMode); put("#lmbootcpu", g.cpuMode); put("#lmboottraining", g.trainingMode);
    put("#lmboottotal", b.totalConnectionNum); put("#lmbootgroup", g.connectionNum);
    put("#lmbootpeersync", b.peerSync == null ? "" : b.peerSync ? "1" : "0");
    const g1 = (b.groups || [])[1] || {}, g2 = (b.groups || [])[2] || {};
    put("#lmbootg1cabs", g1.connectionNum); put("#lmbootg1battle", g1.battleMode); put("#lmbootg1cpu", g1.cpuMode);
    put("#lmbootg2cabs", g2.connectionNum); put("#lmbootg2battle", g2.battleMode); put("#lmbootg2cpu", g2.cpuMode); }
  if ($("#announcems")) $("#announcems").value = s.lm.announceIntervalMs ?? 5000;
  if ($("#idlehold")) $("#idlehold").value = s.lm.idleHoldSeconds ?? 60;
  if ($("#joinretry")) $("#joinretry").value = s.lm.joinRetrySeconds ?? 30;
  if ($("#deadafter")) $("#deadafter").value = s.lm.deadAfterSeconds ?? 15;
  if ($("#hubbindip")) $("#hubbindip").value = s.lm.hubBindIp || "";
  const relay = () => syncLmModeClass(document.body, $("#lmmode").value); $("#lmmode").addEventListener("change", relay); relay();
  $("#discord").checked = s.discordPresence; $("#presence").textContent = (s.presence || "Discord status is on.") + " Shown: Idle, cabs running, main menu, searching, in a match, results, training, practice, CPU, local versus, stage, tournament, or a custom room, plus the mode and server region. Never IPs, serials, card IDs, room codes or other players' names."; $("#notify").checked = s.notifications; if ($("#openweb")) $("#openweb").checked = s.openWebOnStart !== false; if ($("#webuimode")) { $("#webuimode").value = s.webUiMode === "browser" ? "browser" : "window"; $("#webuimode").disabled = s.webWindow === false; if ($("#webuimodenone")) $("#webuimodenone").hidden = s.webWindow !== false; } if ($("#closetotray")) { $("#closetotray").checked = s.closeToTray !== false; $("#closetotray").disabled = s.webWindow === false; } if ($("#startlmonstart")) $("#startlmonstart").checked = s.startLmOnStart !== false; if ($("#customrooms")) $("#customrooms").checked = s.customRooms !== false; if ($("#friendson")) $("#friendson").checked = s.friends !== false; if ($("#teamson")) $("#teamson").checked = s.teams !== false; if ($("#replayowners")) $("#replayowners").checked = !!s.replayDownloadsForOwners; if ($("#cabuploads")) $("#cabuploads").checked = !!s.cabUploads; if ($("#routerportmap")) { $("#routerportmap").checked = s.routerPortMap?.on !== false; $("#routerportmapnow").textContent = s.routerPortMap?.line || ""; } if ($("#lanweb")) { $("#lanweb").checked = !!s.lanWebAccess; $("#lanwebnow").textContent = s.webLoopbackOnly ? "Now: only this PC can open this page and the cab port." : "Now: other devices on your network can open this page and the cab port."; }
  if ($("#backupotherhooks")) $("#backupotherhooks").checked = s.backupOtherHooks !== false;
  if ($("#backupconfigs")) $("#backupconfigs").checked = s.backupConfigs !== false;
  if ($("#backupkeep")) $("#backupkeep").value = s.backupKeep > 0 ? String(s.backupKeep) : "0";
  fillBackupsList().catch(() => { });
  if ($("#backupnow") && !$("#backupnow").dataset.bound) {
    $("#backupnow").dataset.bound = "1";
    $("#backupnow").addEventListener("click", ev => busy(ev.currentTarget, async () => {
      const r = await api("/api/op/backups/now", {});
      const msg = $("#backupsmsg");
      if (msg) { msg.hidden = false; msg.className = "hint"; msg.textContent = r.count ? "Copied " + r.count + " hook or config file(s) into exvs2-backups." : "Nothing new to copy (already backed up, or no game folders with hooks or configs)."; }
      await fillBackupsList();
    }));
  }
  $("#notify").addEventListener("change", async () => { if ($("#notify").checked && "Notification" in window && Notification.permission === "default") await Notification.requestPermission(); });
  $("#notifyhint").textContent = "The window shows desktop notifications. This page can also show browser notifications while it is open.";
  $("#pwstate").textContent = s.passwordSet ? "An operator password is set." : "No operator password: only this PC can manage the Client.";
  drawSecurity().catch(() => { });
  $("#save").addEventListener("click", e => busy(e.target, async () => {
    const body = { name: val("name"), lm: { ...s.lm, mode: $("#lmmode").value, lanIp: $("#lanip") ? ipPickerValue($("#lanip")) : s.lm.lanIp, hubHost: val("hub"), hubPort: +$("#hubport").value || 48100, lm: val("hublm") || null,
        officialExePath: val("officialexe") || "", liteExePath: val("liteexe") || "", customExePath: val("customexe") || "", customExeArgs: val("customargs") || "", customExeWorkDir: val("customworkdir") || "", liteSubLmMode: !!$("#litesub")?.checked, liteCpuExclusion: !!$("#litecpu")?.checked, liteDeferShutdown: !!$("#litedefer")?.checked,
        detectMs: $("#detectms") ? +$("#detectms").value : s.lm.detectMs, ignoreOtherLms: $("#ignoreotherlms") ? $("#ignoreotherlms").checked : !!s.lm.ignoreOtherLms, seats: $("#lmseats") ? +$("#lmseats").value : s.lm.seats, lmToCabDelaySeconds: $("#lmtocab") ? +$("#lmtocab").value : s.lm.lmToCabDelaySeconds,
        discoveryPort: $("#discport") ? +$("#discport").value : s.lm.discoveryPort, sessionPort: $("#sessport") ? +$("#sessport").value : s.lm.sessionPort, group: $("#lmgroup") ? +$("#lmgroup").value : s.lm.group,
        relayId: $("#relayid") ? val("relayid") : s.lm.relayId, idleSeconds: $("#idleseconds") ? +$("#idleseconds").value : s.lm.idleSeconds, seatConflict: $("#seatconflict") ? $("#seatconflict").value : s.lm.seatConflict,
        allowCabs: $("#allowcabs") ? csvIps($("#allowcabs").value) : (s.lm.allowCabs || []), localFallback: $("#localfallback") ? $("#localfallback").checked : s.lm.localFallback,
        saveReplays: $("#savereplays") ? $("#savereplays").checked : s.lm.saveReplays, replayFolder: $("#replayfolder") ? val("replayfolder") : (s.lm.replayFolder || ""),
        announceIntervalMs: $("#announcems") ? +$("#announcems").value : s.lm.announceIntervalMs, idleHoldSeconds: $("#idlehold") ? +$("#idlehold").value : s.lm.idleHoldSeconds,
        joinRetrySeconds: $("#joinretry") ? +$("#joinretry").value : s.lm.joinRetrySeconds, deadAfterSeconds: $("#deadafter") ? +$("#deadafter").value : s.lm.deadAfterSeconds,
        hubBindIp: $("#hubbindip") ? val("hubbindip") : (s.lm.hubBindIp || ""),
        oneLmPerCab: $("#onelmpercab") ? $("#onelmpercab").checked : !!s.lm.oneLmPerCab,
        cabLms: $("#cablms") ? [...$("#cablms").querySelectorAll("tr[data-folder]")].map(r => ({ folder: r.dataset.folder, lmIp: ipPickerValue(r.querySelector("select")) || (r.querySelector(".cablmip")?.value || "").trim(), hubLm: r.querySelector(".cablmhub").value.trim() })).filter(b => b.lmIp) : (s.lm.cabLms || []) },
      relayToken: $("#relaytoken").value || null, lmCode: ($("#lmcode")?.value || "").trim() || null, clearLmCode: !!$("#clearlmcode")?.checked, discordPresence: $("#discord").checked, notifications: $("#notify").checked, openWebOnStart: $("#openweb") ? $("#openweb").checked : null, webUiMode: $("#webuimode") && !$("#webuimode").disabled ? $("#webuimode").value : null, closeToTray: $("#closetotray") && !$("#closetotray").disabled ? $("#closetotray").checked : null, startLmOnStart: $("#startlmonstart") ? $("#startlmonstart").checked : null, customRooms: $("#customrooms") ? $("#customrooms").checked : null, friends: $("#friendson") ? $("#friendson").checked : null, teams: $("#teamson") ? $("#teamson").checked : null, replayDownloadsForOwners: $("#replayowners") ? $("#replayowners").checked : null, cabUploads: $("#cabuploads") ? $("#cabuploads").checked : null, lanWebAccess: $("#lanweb") ? $("#lanweb").checked : null, routerPortMap: $("#routerportmap") ? $("#routerportmap").checked : null, backupOtherHooks: $("#backupotherhooks") ? $("#backupotherhooks").checked : null, backupConfigs: $("#backupconfigs") ? $("#backupconfigs").checked : null, backupKeep: $("#backupkeep") ? (+$("#backupkeep").value || 0) : null };
    // [2026-11-19] Relay needs a hub address and a token (new or already saved); the error stays under the button.
    const msg = $("#savemsg"); const fail = m => { msg.className = "stepmsg bad"; msg.textContent = m; throw new Error(m); };
    msg.textContent = ""; msg.className = "stepmsg";
    if ($("#lanip") && !ipPickerCheck($("#lanip"), { allowAuto: true })) fail(ipPickerErrorText());
    if ($("#lanip")) { const warn = ((s.lanChoices || []).find(c => c.ip === ipPickerValue($("#lanip"))) || {}).warn; if (warn) fail(warn); }
    if ($("#cablms")) for (const r of $$("#cablms tr[data-folder]")) {
      const pick = r.querySelector("select");
      if (pick && !ipPickerCheck(pick, { allowEmpty: true })) fail(ipPickerErrorText());
    }
    const np = $("#newpw")?.value || "", nc = $("#newpwconfirm")?.value || "";
    if (np || nc) { if (np !== nc) fail("The password and confirmation don't match."); if (np.length < 8 || np.length > 256) fail("Use 8-256 characters for the operator password."); body.operatorPassword = np; body.currentPassword = $("#curpw").value; }
    if (body.lm.mode === "relay") {
      if (!body.lm.hubHost) fail("Relay mode needs the hub's address. Ask your hub operator for it, or pick Local LM.");
      if (!card.on() && !$("#relaytoken").value.trim() && !(await api("/api/op/settings")).relayTokenSet) fail("Relay mode needs the hub's relay token, or pick a listed server's hub above to sign in with your card. Ask your hub operator for the token, or pick Local LM.");
    }
    Object.assign(body.lm, card.lm());
    if ($("#lmboot")) body.lm.bootSettings = lmBootFromForm(s.lm.bootSettings);
    body.relayToken = card.on() ? null : $("#relaytoken").value.trim() || null;
    const clearSecrets = () => { $("#relaytoken").value = $("#newpw").value = $("#curpw").value = ""; if ($("#newpwconfirm")) $("#newpwconfirm").value = ""; if ($("#lmcode")) $("#lmcode").value = ""; if ($("#clearlmcode")) $("#clearlmcode").checked = false; };
    const afterSave = async () => {
      const after = await api("/api/op/settings");
      secretStatus($("#relaystatelabel"), after.relayTokenSet);
      secretStatus($("#lmcodestatelabel"), after.lmCodeSet);
      if ($("#relaystatelabel")) $("#relaystate").textContent = "";
      else $("#relaystate").textContent = after.relayTokenSet ? "Saved." : "Not set.";
      if ($("#lmcodestatelabel")) { if ($("#lmcodestate")) $("#lmcodestate").textContent = ""; }
      else if ($("#lmcodestate")) $("#lmcodestate").textContent = after.lmCodeSet ? "Saved." : "Not set.";
      s.lm = after.lm; s.relayTokenSet = after.relayTokenSet; s.lmCodeSet = after.lmCodeSet;
      try { paintLmLive(await loadStatus()); } catch { }
    };
    try {
      const pv = await api("/api/op/settings/lm/preview", body);
      if (pv.hasLmChanges && pendingLmSave !== true) {
        // The pop-up holds the message and the confirm button; the page's own Save button stays as it is.
        pendingLmSave = !!pv.canConfirm;
        showLmPreview(pv);
        return;
      }
      if (pv.hasLmChanges) {
        if (!pv.canConfirm) fail(pv.message || "These LM settings can't be saved now.");
        body.confirmLm = true;
      }
      pendingLmSave = false;
      hideLmPreview();
      await api("/api/op/settings", body);
    } catch (e) { msg.className = "stepmsg bad"; msg.textContent = e.message; throw e; }
    clearSecrets();
    await afterSave();
    msg.className = "stepmsg ok"; msg.textContent = "Settings saved."; banner("Settings saved.");
  }));
  // Confirm in the pop-up runs the page's Save again with the preview accepted (pendingLmSave), so there is one save path.
  $("#lmpvconfirm")?.addEventListener("click", () => { if (pendingLmSave && $("#save")) $("#save").click(); });
  $("#lmpvcancel")?.addEventListener("click", () => {
    pendingLmSave = false;
    hideLmPreview();
    const m = $("#savemsg"); if (m) { m.className = "stepmsg"; m.textContent = "Save cancelled."; }
  });
  const resetLmPreview = () => { if (!pendingLmSave) return; pendingLmSave = false; hideLmPreview(); };
  $("#lmsec")?.addEventListener("change", resetLmPreview);
  $("#lmsec")?.addEventListener("input", resetLmPreview);
  importPanel({ setup: !s.setupComplete });
};

pages.updates = async () => {
  if (!status.operatorAccess) return banner("Operator only.", "warn");
  const s = await api("/api/op/settings");
  $("#upchannel").value = s.update.channel; $("#upmode").value = s.update.mode; $("#upfeed").value = s.update.feedUrl === s.defaultFeed ? "" : s.update.feedUrl;
  $("#upfeed").placeholder = s.defaultFeed;
  $("#upnotify").checked = s.update.notify !== false; $("#uponstart").checked = s.update.checkOnStart !== false; $("#uphours").value = s.update.checkHours || 6;
  const upDraw = u => {
    // [2026-11-29] Packaged installs (Flatpak, AppImage, AUR) don't use the in-app updater.
    let upstate;
    if (s.package && s.package !== "portable") {
      if (s.package === "flatpak") upstate = "This copy is a Flatpak. Update it with: " + (s.updateCommand || "flatpak update org.serveromega.Exvs2Client");
      else if (s.package === "appimage") upstate = "This copy is an AppImage. Download a new AppImage to update it; this file can't replace itself.";
      else if (s.package === "pacman") upstate = "This copy is the Arch / CachyOS package (AUR). Update it with: " + (s.updateCommand || "pacman -Syu exvs2-client");
      else upstate = "This copy is installed in a read-only folder. Use your system's package manager to update it.";
    } else {
      upstate = !s.selfUpdate ? "This copy can't update itself (not an installed release build)." : u ? `Version ${u.current} · ${u.message}` : "";
    }
    $("#upstate").textContent = upstate;
    $("#uprevert").hidden = !(u && u.previous); if (u?.previous && !clientUpdating) $("#uprevert").textContent = "Go back to " + u.previous;
    if (u && u.state === "installing") { clientUpdating = true; $("#uprevert").disabled = true; }
    if (u) { status.update = u; renderUpdateUi(status); }
  };
  upDraw(status.update);
  $("#upcheck").disabled = !s.selfUpdate;
  $("#upcheck").addEventListener("click", e => busy(e.target, async () => upDraw(await api("/api/op/update/check", {}))));
  $("#uprevert").addEventListener("click", async e => { const b = e.currentTarget; if (b.disabled || clientUpdating) return; if (!confirm("Go back to the previous version? The Client restarts.")) return; await updateOnce(b, "/api/op/update/revert", "Going back, the Client will restart…"); });
  $("#upsave").addEventListener("click", e => busy(e.target, async () => {
    await api("/api/op/settings", { update: { channel: $("#upchannel").value, mode: $("#upmode").value, feedUrl: val("upfeed") || "", notify: $("#upnotify").checked, checkOnStart: $("#uponstart").checked, checkHours: Math.max(1, Math.min(48, parseInt($("#uphours").value, 10) || 6)) } });
    banner("Update settings saved.");
  }));
};

// [2026-11-22] Page tabs kept in the URL hash (#id), like the Stats and Cabs tabs: a .tabs bar of buttons with data-tab,
// and panels with data-<attr>="id". alias maps other hash words (old links) to a tab; unknown hashes open def.
function hashTabs(barId, attr, alias, def, onShow) {
  const bar = document.getElementById(barId); if (!bar) return () => def;
  const ids = [...bar.querySelectorAll(".tab")].map(b => b.dataset.tab);
  let cur = null;
  const apply = (id, write) => {
    if (!ids.includes(id)) id = def;
    bar.querySelectorAll(".tab").forEach(b => { const on = b.dataset.tab === id; b.classList.toggle("on", on); b.setAttribute("aria-selected", String(on)); });
    document.querySelectorAll(`[data-${attr}]`).forEach(p => { p.hidden = p.dataset[attr] !== id; });
    if (write && location.hash !== "#" + id) history.replaceState(null, "", location.pathname + location.search + "#" + id);
    if (cur !== id) { cur = id; onShow?.(id); }
  };
  const fromHash = () => { const h = decodeURIComponent((location.hash || "").replace(/^#/, "")).toLowerCase(); return alias[h] || (ids.includes(h) ? h : def); };
  bar.querySelectorAll(".tab").forEach(b => b.addEventListener("click", () => apply(b.dataset.tab, true)));
  window.addEventListener("hashchange", () => apply(fromHash(), false));
  apply(fromHash(), false);
  return () => cur;
}
window.exvs2HashTabs = hashTabs;   // [2026-12-08] Custom rooms page tabs

// [2026-12-08] The page tabs of Players (one page with the old Server browser): Players (default), Server, Match preferences,
// Master list. Old hashes still open the right tab (#here and #server pick a Players sub-tab).
const PLAYERS_TAB_ALIAS = { player: "players", pl: "players", here: "players", server: "players", list: "players",
  servers: "servers", browser: "servers", "server-browser": "servers",
  connection: "connection", conn: "connection", prefs: "connection", preferences: "connection", "match-preferences": "connection",
  master: "master", "master-list": "master", masterlist: "master", ml: "master" };
window.exvs2PlayersTabs = onShow => hashTabs("srvtabs", "srvtab", PLAYERS_TAB_ALIAS, "players", onShow);
// [2026-12-08] The Server browser, now drawn inside the Players page's Server / Match preferences / Master list tabs.
pages.servers = async () => {
  if (!status.operatorAccess) return banner("Operator only.", "warn");
  if (!$("#srvrows")) return;
  const connHost = $("#srvconn-body");
  if (connHost) {
    if (!status.signedInCard) connHost.replaceChildren(el("p", { class: "muted", text: "Sign in with your card to edit Connection settings. Only the card's owner can change them." }), el("p", {}, el("a", { href: "/card", text: "Go to My card" })));
    else if (window.exvs2MountConnection) window.exvs2MountConnection(connHost);
  }

  let current = null, selected = null, rows = [], fetchedAt = 0;
  let sortKey = "fav", sortDir = -1;
  // HTTPS is automatic, so the row only says what it is on now (and that plain HTTP was the user's choice).
  const transportNote = s => /^https:/i.test(s.matchUrl || "") ? " · HTTPS" : s.httpsUpgradeUrl ? (s.httpsMode === "http" ? " · Plain HTTP (your choice)" : " · Plain HTTP") : "";
  const FAV_KEY = "exvs2.server-favs";
  const favsOf = () => { try { const a = JSON.parse(localStorage.getItem(FAV_KEY) || "[]"); return new Set(Array.isArray(a) ? a.filter(x => typeof x === "string") : []); } catch { return new Set(); } };
  // A duplicate row that was merged into another keeps its favorite star: move it to the row that took over (once).
  const moveFavs = aliases => {
    const f = favsOf(); let moved = false;
    for (const [from, to] of Object.entries(aliases || {})) if (f.has(from)) { f.delete(from); f.add(to); moved = true; }
    if (moved) try { localStorage.setItem(FAV_KEY, JSON.stringify([...f])); } catch { }
  };
  const setFav = (id, on) => { const s = favsOf(); if (on) s.add(id); else s.delete(id); try { localStorage.setItem(FAV_KEY, JSON.stringify([...s])); } catch { } };
  const secretPill = s => { const k = s.tagKey || { status: s.secretSaved ? "shared" : "none" }; const [text, cls] = KEY_STATUS[k.status] || [k.status, ""];
    return el("span", { class: "pill " + cls, text, title: k.message || "" }); };
  const needsInvite = s => /^(needs-invite|invite-invalid)$/.test(s.tagKey?.status || "");
  const canRegister = s => !s.tagKey || !/^(shared|env|needs-invite|invite-invalid)$/.test(s.tagKey.status);
  const KEYS_FULL_LINE = "This server has too many keys from your address. Open Manage my keys to remove old ones.";
  const lockLine = s => s.lockMessage || "This server needs an invite. Enter one to join.";
  // Locked only when this Client cannot use the server yet (invite required and no key). An invite-only
  // server this Client already registered with is not locked.
  const isLocked = s => !!(s.locked || needsInvite(s));
  const register = (s, invite, force) => api(`/api/op/servers/${s.id}/register`, { invite: invite || "", force: force ? "true" : "" }).then(r => { const k = r.tagKey || {}; banner(keyStatusText(k), k.status === "own-key" ? "" : "warn"); return k; });
  const stateText = s => s.state === "online" ? "Online" : s.state === "unreachable" ? "Not answering" : "—";
  const act = (text, f, cls = "ghost") => el("button", { type: "button", class: cls, onclick: e => { e.stopPropagation(); f(e); }, text });
  const cancelPending = e => busy(e?.target, async () => {
    const x = await api("/api/op/servers/switch-cancel", {});
    banner(x.ok ? `Cancelled. Staying on ${x.label}.` : "No pending switch to cancel.");
    await draw();
  });
  const useServer = (s, ev) => {
    if (isLocked(s)) {
      banner(lockLine(s), "warn");
      openInvite(s);
      return;
    }
    return busy(ev?.target, async () => {
      if (s.active) return;
      try {
        const x = await api(`/api/op/servers/${s.id}/use`, {});
        banner(x.pending ? `${s.label} is next: it switches when the game or match on this PC ends.` : `Now using ${s.label}. No restart needed; cabs pick it up when they next start.`);
        await draw();
      } catch (err) {
        // A listed server can still need an invite when the row wasn't marked locked yet (mode not known).
        if (err.code === "needs_invite") { banner(err.message || lockLine(s), "warn"); openInvite(s); return; }
        throw err;
      }
    });
  };
  const pingClass = ms => ms == null ? "" : ms < 80 ? "ok" : ms < 150 ? "mid" : "bad";
  const playersCell = s => {
    if (s.state !== "online") return el("td", { class: "muted", text: "—" });
    return el("td", { class: "srvplayers-cell", text: String(s.online ?? 0) });
  };
  const matchesFilter = (s, q) => {
    if (!q) return true;
    const k = s.tagKey || {};
    const blob = [s.label, s.region || "", s.matchUrl || "", s.version || "", k.status || "", KEY_STATUS[k.status]?.[0] || ""].join(" ").toLowerCase();
    return blob.includes(q);
  };
  const sortRows = list => {
    const favs = favsOf();
    const val = s => {
      if (sortKey === "fav") return favs.has(s.id) ? 1 : 0;
      if (sortKey === "name") return (s.label || "").toLowerCase();
      if (sortKey === "region") return (s.region || "").toLowerCase();
      if (sortKey === "players") return s.state === "online" ? (s.online ?? 0) : -1;
      if (sortKey === "ping") return s.pingMs == null ? 1e9 : s.pingMs;
      if (sortKey === "version") return (s.version || "").toLowerCase();
      if (sortKey === "features") return (s.tagKey?.status || "");
      return 0;
    };
    return [...list].sort((a, b) => {
      const av = val(a), bv = val(b);
      const c = av < bv ? -1 : av > bv ? 1 : 0;
      if (c) return c * sortDir;
      return (a.label || "").localeCompare(b.label || "");
    });
  };
  const tickUpdated = () => {
    const n = $("#srvupdated"); if (!n || !fetchedAt) return;
    const s = Math.max(0, Math.round((Date.now() - fetchedAt) / 1000));
    n.textContent = s < 2 ? "Updated just now" : s < 60 ? `Updated ${s}s ago` : `Updated ${Math.floor(s / 60)} min ago`;
  };

  const menu = $("#srvmenu");
  const hideMenu = () => { if (menu) { menu.hidden = true; menu.replaceChildren(); } };
  const placeMenu = (x, y) => {
    if (!menu) return;
    menu.hidden = false;
    const r = menu.getBoundingClientRect(), vw = innerWidth, vh = innerHeight;
    menu.style.left = Math.min(x, vw - r.width - 8) + "px";
    menu.style.top = Math.min(y, vh - r.height - 8) + "px";
  };
  const rowActions = (s, intoMenu) => {
    const wrap = intoMenu || el("div", { class: "row" });
    const add = (text, f, cls) => {
      const b = act(text, ev => { hideMenu(); f(ev); }, cls);
      if (intoMenu) b.setAttribute("role", "menuitem");
      wrap.append(b);
      return b;
    };
    if (s.active && isLocked(s)) { wrap.append(el("span", { class: "pill warn", text: "Locked" })); add("Enter invite code", () => openInvite(s), ""); }
    else if (s.active) add("In use", () => {}, "ghost").disabled = true;
    else if (isLocked(s)) add("Enter invite code", () => openInvite(s), "");
    else if (s.pending) { wrap.append(el("span", { class: "pill warn", text: "Switches after the match" })); add("Cancel", cancelPending); }
    else add("Use this server", ev => useServer(s, ev), "");
    add("Edit", () => openEdit(s));
    if (canRegister(s) && s.tagKey?.status !== "own-key") add("Re-register", e => busy(e.target, async () => { await register(s, "", true); await draw(); }));
    if (s.tagKey?.status === "shared") add("Switch to own key", e => busy(e.target, async () => {
      if (!confirm(`Trade the pasted private key for this Client's own key from ${s.label}? If the server hands out no keys, the private key stays.`)) return;
      await register(s, "", true); await draw();
    }));
    if (!/^(shared|env|needs-shared-secret)$/.test(s.tagKey?.status || "")) add("Manage my keys", () => openKeys(s));
    if (showPrivateKeyButton(s)) add("Private key", () => openSecret(s));
    const remove = add("Remove", e => busy(e.target, async () => {
      if (s.active) return banner("Switch to another server before removing the active one.", "warn");
      if (!confirm(s.fromMaster ? `Remove ${s.label} from your list and its saved key? It stays off your list until you add it again.` : `Remove ${s.label} and its saved key from the list?`)) return;
      await api(`/api/op/servers/${s.id}/remove`, {}); await draw();
    }));
    if (s.active) { remove.disabled = true; remove.title = "Switch to another server before removing the active one."; }
    return wrap;
  };
  const openMenu = (s, ev) => {
    if (!menu) return;
    ev.preventDefault(); ev.stopPropagation();
    menu.replaceChildren();
    rowActions(s, menu);
    menu.hidden = false;
    placeMenu(ev.clientX || ev.target.getBoundingClientRect().left, ev.clientY || ev.target.getBoundingClientRect().bottom);
  };
  const drawFoot = () => {
    const foot = $("#srvfoot"), s = rows.find(x => x.id === selected);
    if (!foot) return;
    if (!s) { foot.hidden = true; foot.replaceChildren(); return; }
    foot.hidden = false;
    foot.replaceChildren(rowActions(s));
  };

  const askNewKey = s => {
    current = s;
    $("#newkeylead").textContent = `This asks ${s.label} for a new private key for this card server and replaces the saved one. The key is how the server knows match results and Online features (like Online Tag) really come from you.`;
    $("#newkeydlg").showModal();
  };

  const paintSortHeaders = () => {
    $$("#srvtbl thead th[data-sort]").forEach(th => {
      th.classList.toggle("sort-asc", th.dataset.sort === sortKey && sortDir === 1);
      th.classList.toggle("sort-desc", th.dataset.sort === sortKey && sortDir === -1);
    });
  };

  // [2026-12-08] Cross-match: the master says which servers match players with each other. Same color = same group. Nothing is shown when the master doesn't say.
  const xmChip = s => s.crossMatch && s.crossMatch.state === "linked"
    ? el("span", { class: "xmchip xm" + (Number(s.crossMatch.group) || 0), title: "Servers with this same color match players with each other.", text: "Cross-match" }) : null;
  const xmLine = s => !s.crossMatch ? null
    : s.crossMatch.state === "linked" && (s.crossMatch.with || []).length
      ? el("div", { class: "oneline xmline", text: "Matches with " + s.crossMatch.with.join(", ") })
      : s.crossMatch.state === "own" ? el("div", { class: "muted xmline", text: "Own players only" }) : null;

  const drawTable = () => {
    const q = ($("#srvq")?.value || "").trim().toLowerCase();
    const favs = favsOf();
    const visible = sortRows(rows.filter(s => matchesFilter(s, q)));
    $("#srvrows").replaceChildren(...(visible.length ? visible.map(s => {
      const pick = () => { selected = s.id; markSelected(); drawFoot(); };
      const cls = ["srvrow", s.active ? "active" : s.pending ? "pending" : "", isLocked(s) ? "locked" : "", s.id === selected ? "sel" : ""].join(" ");
      const favOn = favs.has(s.id);
      const favBtn = el("button", { type: "button", class: "srvico" + (favOn ? " fav" : ""), title: favOn ? "Remove from favorites" : "Add to favorites", "aria-label": favOn ? "Remove from favorites" : "Add to favorites", "aria-pressed": favOn ? "true" : "false", text: favOn ? "★" : "☆", onclick: e => { e.stopPropagation(); const on = !favsOf().has(s.id); setFav(s.id, on); if (on && s.fromMaster) { s.fromMaster = false; api(`/api/op/servers/${s.id}/keep`, {}).catch(() => {}); } drawTable(); } });
      const lock = isLocked(s) ? el("span", { class: "srvico lock", title: lockLine(s), "aria-label": lockLine(s), text: "🔒" }) : null;
      const kebab = el("button", { type: "button", class: "ghost srvkebab", title: "Server actions", "aria-label": "Server actions", "aria-haspopup": "menu", text: "⋮", onclick: e => openMenu(s, e) });
      const dot = el("i", { class: "srvdot" + (s.state === "online" ? " ok" : s.state === "unreachable" ? " bad" : ""), "aria-hidden": "true" });
      const region = s.region ? el("span", { class: "srvtag", text: s.region }) : el("span", { class: "muted", text: "—" });
      return el("tr", { class: cls, "data-id": s.id, tabindex: 0,
          onclick: pick,
          ondblclick: e => { e.preventDefault(); useServer(s, e); },
          oncontextmenu: e => openMenu(s, e),
          onkeydown: e => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); pick(); } } },
        el("td", { class: "srvcol-ico" }, favBtn, lock),
        el("td", { class: "srvname" },
          el("div", { class: "srvname-line" }, dot, el("b", { text: s.label }), s.active ? el("span", { class: "pill ok", text: " Active " }) : s.pending ? el("span", { class: "pill warn", text: "Switches after the match" }) : null, s.fromMaster ? el("span", { class: "pill", title: "Listed for you by your master list. Use it, favorite it or edit it to keep it.", text: "From master list" }) : null, xmChip(s), kebab),
          el("div", { class: "muted srvaddr", title: s.matchUrl, text: s.matchUrl + transportNote(s) }),
          xmLine(s),
          isLocked(s) ? el("div", { class: "oneline", text: lockLine(s) }) : null,
          s.tagKey?.status === "source-full" ? el("div", { class: "oneline keysfull" }, el("span", { text: KEYS_FULL_LINE }), act("Manage my keys", () => openKeys(s), "")) : null),
        el("td", {}, region),
        playersCell(s),
        el("td", { class: "srvping " + pingClass(s.pingMs), title: s.pingMs != null ? "Round trip from this Client to the server's status page" : "", text: s.pingMs != null ? `${s.pingMs} ms` : "—" }),
        el("td", { class: s.version ? "" : "muted", text: s.version || (s.state === "online" ? "not reported" : "—") }),
        el("td", {}, secretPill(s)));
    }) : [el("tr", {}, el("td", { colspan: 7, class: "muted", text: rows.length ? "No servers match this filter." : "No servers yet. Use Add a server." }))]));
    paintSortHeaders();
    markSelected();
    drawFoot();
  };

  const draw = async () => {
    const r = await api("/api/op/servers");
    rows = r.servers; moveFavs(r.idAliases);
    fetchedAt = Date.now();
    tickUpdated();
    let hn = $("#srvhttpsnote");
    if (!hn && $("#srvwarn") && $("#srvwarn").parentNode) {
      hn = el("p", { class: "hint", id: "srvhttpsnote" });
      $("#srvwarn").parentNode.insertBefore(hn, $("#srvwarn"));
    }
    if (hn) { hn.hidden = !r.httpsNote; hn.textContent = r.httpsNote || ""; }
    $("#srvwarn").hidden = !r.envSecret; $("#srvwarn").textContent = r.envSecret ? "EXVS2_TAG_SECRET is set for this program, so it overrides the saved per-server secrets." : "";
    $("#srvpending").hidden = !r.pending;
    if (r.pending) {
      $("#srvpendingtext").textContent = `Switching to ${r.pending.label} when the game or match on this PC ends (a result is saved, or after 15 minutes without one). The current server stays in use until then.`;
      $("#srvcancel").textContent = `Cancel, stay on ${r.pending.currentLabel || "the current server"}`;
    }
    if (selected && !rows.some(s => s.id === selected)) selected = null;
    if (!selected && rows.length) selected = (rows.find(s => s.active) || rows[0]).id;
    drawTable();
  };

  const markSelected = () => document.querySelectorAll("#srvrows tr[data-id]").forEach(tr => tr.classList.toggle("sel", tr.dataset.id === selected));

  // Add a server: a button; the form stays hidden in a dialog until asked for.
  const add = $("#adddlg");
  $("#srvaddbtn").addEventListener("click", () => { $("#srvadd").reset(); add.showModal(); $("#a-url").focus(); });
  $("#addcancel").addEventListener("click", () => add.close());
  $("#srvadd").addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => {
    const r = await apiPlainHttp("/api/op/servers/add", { matchUrl: val("a-url"), label: val("a-label"), region: val("a-region"), tagSecret: $("#a-secret").value, invite: val("a-invite") });
    $("#a-secret").value = ""; e.target.reset(); add.close(); selected = r.id;
    banner((r.tagKey ? "Server added. " + keyStatusText(r.tagKey) : "Server added.") + (r.httpsNote ? " " + r.httpsNote : ""), r.tagKey && !/^(own-key|shared|env)$/.test(r.tagKey.status) ? "warn" : ""); await draw();
    const row = rows.find(x => x.id === r.id); if (row && needsInvite(row)) openInvite(row); }); });
  // [2026-11-22 tag keys] invite-only servers: the code is sent once to get this Client's own key, never saved or shown
  const inv = $("#invdlg");
  const openInvite = s => { current = s; $("#invname").textContent = s.label; $("#invval").value = ""; inv.showModal(); $("#invval").focus(); };
  $("#invcancel").addEventListener("click", () => { $("#invval").value = ""; inv.close(); });
  $("#invsave").addEventListener("click", e => busy(e.target, async () => {
    const code = $("#invval").value.trim(); if (!code) return banner("Type the invite code first.", "warn");
    const k = await register(current, code, false); $("#invval").value = "";
    if (k.status === "own-key") inv.close(); await draw(); }));
  // Edit: address, label, region. The active server's address can't change until another server is in use.
  // Get a new key lives in the Advanced / danger zone, with a confirm dialog.
  const edit = $("#editdlg");
  const openEdit = s => { current = s; $("#editname").textContent = s.label; $("#e-url").value = s.matchUrl; $("#e-label").value = s.label; $("#e-region").value = s.region || "";
    $("#e-url").readOnly = !!s.active; $("#editactive").hidden = !s.active;
    $("#editkeyzone").hidden = s.tagKey?.status !== "own-key";
    // the one HTTPS choice: keep the plain HTTP address (otherwise HTTPS is used whenever the server offers it)
    const plainOffer = s.httpsMode === "http" || !!s.httpsUpgradeUrl || /^https:/i.test(s.matchUrl || "");
    $("#e-plainrow").hidden = $("#e-plainhint").hidden = !plainOffer;
    $("#e-plainhttp").checked = s.httpsMode === "http";
    edit.showModal(); };
  $("#editcancel").addEventListener("click", () => edit.close());
  $("#srvedit").addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => {
    const body = { matchUrl: current.active ? "" : val("e-url"), label: val("e-label"), region: val("e-region") };
    if (!$("#e-plainrow").hidden) body.plainHttp = $("#e-plainhttp").checked ? "true" : "false";
    const r = await api(`/api/op/servers/${current.id}/edit`, body);
    edit.close(); banner(r.httpsNote || "Saved."); await draw(); }); });
  $("#editnewkey")?.addEventListener("click", e => { e.preventDefault(); if (current) askNewKey(current); });
  $("#newkeycancel")?.addEventListener("click", () => $("#newkeydlg").close());
  $("#newkeygo")?.addEventListener("click", e => busy(e.target, async () => {
    if (!current) return;
    await register(current, "", true);
    $("#newkeydlg").close();
    $("#editdlg").close();
    await draw();
  }));
  // [2026-12-13] Manage my keys: the keys a server holds from this address (name, last used, never the secret). Tick some and
  // Revoke selected, or Revoke all unused (everything except this Client's key and any key used in the last few minutes).
  // After removing keys the Client asks for its own key again by itself.
  const kdlg = $("#keysdlg");
  let keyRows = [];
  const keyAgo = k => k.inUse ? "In use just now" : k.lastSeenUtc ? "Last used " + pfRelTime(k.lastSeenUtc) : "Never used";
  const ticked = () => $$("#keyslist input[type=checkbox]:checked").map(x => x.dataset.id);
  const paintKeys = () => {
    const list = $("#keyslist");
    list.replaceChildren(...(keyRows.length ? keyRows.map(k => el("label", { class: "check keyrow" + (k.current ? " cur" : "") },
      el("input", { type: "checkbox", "data-id": k.id, disabled: k.current, "aria-label": "Select " + (k.name || "key"), onchange: syncKeys }),
      el("span", { class: "keyname", text: k.name || "Key" }),
      el("span", { class: "muted", text: keyAgo(k) }),
      k.current ? el("span", { class: "pill ok", text: "This Client" }) : k.inUse ? el("span", { class: "pill warn", text: "In use now" }) : null))
      : [el("p", { class: "muted", text: "This server holds no keys from your address." })]));
    syncKeys();
  };
  const unusedKeys = () => keyRows.filter(k => !k.current && !k.inUse);
  function syncKeys() {
    const n = ticked().length;
    $("#keysgo").disabled = n === 0; $("#keysgo").textContent = n ? `Revoke selected (${n})` : "Revoke selected";
    $("#keysunused").disabled = unusedKeys().length === 0;
    $("#keyscount").textContent = keyRows.length ? `${keyRows.length} key${keyRows.length === 1 ? "" : "s"} from your address on this server.` : "";
  }
  const loadKeys = async () => {
    $("#keysnote").textContent = "";
    try { const r = await api(`/api/op/servers/${current.id}/keys`); keyRows = r.keys || []; paintKeys(); }
    catch (err) { keyRows = []; paintKeys(); $("#keysnote").textContent = err.message; }
  };
  function openKeys(s) { current = s; $("#keysname").textContent = s.label; keyRows = []; paintKeys(); kdlg.showModal(); loadKeys(); }
  const revokeKeys = (btn, ids, includeInUse, what) => busy(btn, async () => {
    if (!ids.length) return;
    if (!confirm(`Remove ${what} from ${current.label}? A Client still using a removed key gets a new one by itself.`)) return;
    const r = await api(`/api/op/servers/${current.id}/keys/revoke`, { ids, includeInUse });
    const k = r.tagKey || {};
    banner(`Removed ${r.revoked} key${r.revoked === 1 ? "" : "s"}.` + (r.skippedInUse ? ` ${r.skippedInUse} in use now, so kept.` : "") + (k.status === "own-key" ? " This Client is registered." : k.status && k.status !== "shared" ? " " + keyStatusText(k) : ""), k.status === "own-key" || k.status === "shared" ? "" : "warn");
    await loadKeys(); await draw();
  });
  $("#keysgo").addEventListener("click", e => revokeKeys(e.target, ticked(), true, `${ticked().length} selected key${ticked().length === 1 ? "" : "s"}`));
  $("#keysunused").addEventListener("click", e => revokeKeys(e.target, unusedKeys().map(k => k.id), false, `all ${unusedKeys().length} unused key${unusedKeys().length === 1 ? "" : "s"}`));
  $("#keysclose").addEventListener("click", () => kdlg.close());
  // Private key: write-only. The box never shows the saved value; only Saved / Not set.
  const dlg = $("#secdlg");
  const openSecret = s => { current = s; $("#secname").textContent = s.label; $("#secstate").textContent = s.secretSaved ? "Saved" : "Not set"; $("#secval").value = ""; $("#secclear").hidden = !s.secretSaved; dlg.showModal(); $("#secval").focus(); };
  $("#seccancel").addEventListener("click", () => { $("#secval").value = ""; dlg.close(); });
  $("#secsave").addEventListener("click", e => busy(e.target, async () => {
    if (!$("#secval").value.trim()) return banner("Paste the new private key first.", "warn");
    const r = await apiPlainHttp(`/api/op/servers/${current.id}/secret`, { tagSecret: $("#secval").value }); $("#secval").value = ""; dlg.close();
    banner(r.active ? (r.pending ? "Private key saved; it's used when the game or match on this PC ends." : "Private key saved and in use now (no restart).") : "Private key saved. It's used when you switch to this server."); await draw(); }));
  $("#secclear").addEventListener("click", e => busy(e.target, async () => {
    if (!confirm(`Clear the saved private key for ${current.label}?` + (current.active ? " This server is in use: online tagging stops until a new key is saved." : ""))) return;
    await api(`/api/op/servers/${current.id}/secret/clear`, {}); $("#secval").value = ""; dlg.close(); banner("Private key cleared."); await draw(); }));
  $("#srvnow").addEventListener("click", e => busy(e.target, async () => { if (!confirm("Switch now? A cab that is queued or in a match may lose its online connection or result.")) return; await api("/api/op/servers/switch-now", {}); banner("Switched now."); draw(); }));
  $("#srvcancel").addEventListener("click", cancelPending);
  $("#srvrefresh")?.addEventListener("click", e => busy(e.target, () => draw()));
  $("#srvq")?.addEventListener("input", () => drawTable());
  $$("#srvtbl thead th[data-sort]").forEach(th => th.addEventListener("click", () => {
    const k = th.dataset.sort;
    if (sortKey === k) sortDir = -sortDir;
    else { sortKey = k; sortDir = k === "fav" || k === "players" ? -1 : 1; }
    drawTable();
  }));
  document.addEventListener("click", e => { if (menu && !menu.hidden && !menu.contains(e.target)) hideMenu(); });
  document.addEventListener("keydown", e => { if (e.key === "Escape") hideMenu(); });

  await draw();
  pollVisible(() => draw(), 15000);
  setInterval(tickUpdated, 1000);
};

// [2026-12-09] Cab labels everywhere: "Seat N · folder", so it is clear which folder a cab row or picker means.
// The seat comes from the cab's own test menu number (TERMINAL No.); the folder is the last part of its path.
function cabL(key, fb, ...a) { try { const v = window.t ? window.t(key, ...a) : null; if (v && v !== key) return v; } catch { } return fb.replace(/\{(\d+)\}/g, (m, i) => a[+i] ?? m); }
function cabFolderLeaf(f) { const p = String(f?.path || f?.folder || "").replace(/[\\/]+$/, ""); return p.split(/[\\/]/).pop() || ""; }
function cabSeatNo(f) { const n = f?.seat ?? f?.terminal ?? f?.currentSeat; return Number.isInteger(n) && n > 0 ? n : null; }
function cabTag(f) {
  const s = cabSeatNo(f), d = cabFolderLeaf(f);
  if (s && d) return cabL("cab.tag_seat_folder", "Seat {0} · {1}", s, d);
  if (s) return cabL("cab.tag_seat", "Seat {0}", s);
  return d ? cabL("cab.tag_folder", "Folder {0}", d) : "";
}
// The text for one cab in a dropdown: the tag alone when the cab's name is just its folder name, else "Name — tag".
function cabOptionText(f) {
  const tag = cabTag(f), name = f?.name || "";
  if (!tag) return name;
  return name && name.toLowerCase() !== cabFolderLeaf(f).toLowerCase() ? name + " — " + tag : tag;
}
// The cab Setup and the pickers start on ("Cab 1"): the first main folder (no _P2, _P3 ... ending), else the first listed.
// The Client already sends the list main folder first, then _P2, _P3 ...
function cabOneOf(folders) { return (folders || []).find(f => !/_P\d+$/i.test(cabFolderLeaf(f))) || (folders || [])[0] || null; }

// [2026-11-19] Shared cab settings (Game folders and Cabs): the same folderCard, #preview dialog, and /api/op/games save path.
function bindFolderSettings(opts) {
  const host = typeof opts.host === "string" ? $(opts.host) : opts.host;
  const ids = Object.assign({ preview: "preview", pvwarn: "pvwarn", pvrows: "pvrows", pvnotes: "pvnotes", pvok: "pvok", pvcancel: "pvcancel" }, opts.ids || {});
  const pv = name => document.getElementById(ids[name]);
  let data = null, preview = null, openId = null, currentEdit = () => ({});
  // [2026-11-22] open cab-settings sub-tab; ?tab=network|graphics|test|dev|controls deep-links it
  // [2026-12-13 facelift] tabs are Play, Controls, Card & Network and Advanced; older ?tab= links still land on the right one
  let folderTab = (q => ({ network: "net", graphics: "play", test: "advanced", dev: "advanced" })[q] || q)(new URLSearchParams(location.search).get("tab") || "") || "play";
  const fid = f => f.id || f.name;
  const load = async () => { data = await api("/api/op/games"); return data; };
  const after = async () => { if (opts.afterChange) await opts.afterChange(); };
  // [2026-11-28] modal: the cab's editor opens in a dialog over the page (scrolls inside; Close, Esc and a click outside
  // ask before dropping unsaved edits) instead of an inline section at the bottom. Setup keeps its inline host.
  const modal = !!opts.modal;
  const T = (k, fb) => { try { return window.t ? window.t(k) : fb; } catch { return fb; } };
  let dlg = null, downOnBackdrop = false;
  const modalDirty = () => {
    if (!dlg) return false;
    if (dlg.querySelector(".folder-tabs .tab.dirty")) return true;
    try { const w = dlg.querySelector("iframe.cab-ctl-frame")?.contentWindow; if (w && w.exvs2BindsDirty && w.exvs2BindsDirty()) return true; } catch { }
    return false;
  };
  const closeModal = ask => {
    if (!dlg || !dlg.open) { openId = null; return true; }
    if (ask && modalDirty() && !confirm(T("extra.cabdlg_discard", "Discard your unsaved changes to this cab's settings?"))) return false;
    dlg.close();
    return true;
  };
  const ensureDlg = () => {
    if (dlg) return dlg;
    dlg = el("dialog", { class: "cabdlg", "aria-label": T("extra.cabdlg_title", "Cab settings") });
    dlg.addEventListener("cancel", e => { e.preventDefault(); closeModal(true); });
    dlg.addEventListener("pointerdown", e => { downOnBackdrop = e.target === dlg; });
    dlg.addEventListener("click", e => { if (e.target === dlg && downOnBackdrop) closeModal(true); downOnBackdrop = false; });
    dlg.addEventListener("close", () => { openId = null; dlg.replaceChildren(); if (opts.onClose) opts.onClose(); });
    document.body.append(dlg);
    return dlg;
  };
  const render = () => {
    const f = data?.folders.find(x => fid(x) === openId && !x.error);
    if (!f) openId = null;
    if (modal) {
      if (!f) { if (dlg && dlg.open) dlg.close(); return; }
      const d = ensureDlg();
      const body = el("div", { class: "cabdlg-body" }, folderCard(f));
      const keep = d.querySelector(".cabdlg-body")?.scrollTop || 0;
      const x = el("button", { type: "button", class: "ghost cabdlg-x", text: "✕", "data-i18n-attr": "title:extra.cabdlg_close aria-label:extra.cabdlg_close", title: T("extra.cabdlg_close", "Close"), "aria-label": T("extra.cabdlg_close", "Close") });
      x.addEventListener("click", () => closeModal(true));
      d.replaceChildren(x, body);
      if (!d.open) d.showModal();
      body.scrollTop = keep;
      return;
    }
    if (!host) return;
    host.replaceChildren(...(f ? [folderCard(f)] : []));
  };
  const draw = async () => { await load(); render(); await after(); };
  const toggle = id => { openId = (!modal && openId === id) ? null : id; return openId; };
  const select = (opts, cur, ph) => el("select", {}, el("option", { value: "", text: ph }), ...opts.map(o => el("option", { value: o, text: o, selected: o === cur })));
  const matchServerRow = f => {
    const mid = (data && data.match && data.match[fid(f)]) || {};
    const md = data?.matchDefault || {};
    const def = md.set === false ? "No default server chosen" : (md.label ? `Client default (${md.label})` : "Client default");
    const seen = new Set();
    const opts = (data?.matchServers || []).filter(s => s.id && (seen.has(s.id) ? false : seen.add(s.id)));
    const sel = el("select", { "aria-label": "Matchmaking server" },
      el("option", { value: "", text: def, selected: !mid.id }),
      ...opts.map(s => el("option", { value: s.id, text: s.label + (s.region ? " · " + s.region : "") + (s.locked ? " (needs invite)" : ""), selected: s.id === mid.id, disabled: !!s.locked })));
    sel.addEventListener("change", e => busy(e.target, async () => {
      const r = await api("/api/op/games/match-server", { id: fid(f), serverId: sel.value });
      if (data) { data.match = r.match || data.match; data.matchSplitWarning = r.matchSplitWarning; }
      banner(r.message || ((sel.selectedOptions[0]?.text || "Client default") + (f.running ? " Takes effect next cab start." : "")));
      await draw();
    }));
    const notes = [];
    if (data?.matchSplitWarning) notes.push(el("p", { class: "banner warn", text: data.matchSplitWarning }));
    if (mid.note) notes.push(el("p", { class: "hint", text: mid.note }));
    if (mid.pending && !mid.note) notes.push(el("p", { class: "hint", text: "Takes effect next cab start." }));
    return el("div", {}, el("label", {}, "Matchmaking server", sel), ...notes);
  };
  const folderCard = f => {
    const t = el("input", { type: "number", min: 1, max: 16, value: f.terminal ?? "" });
    const server = el("input", { value: f.server || "", placeholder: data.thisPc });
    // [2026-12-04] This cab's address (and the real LM IP) is a dropdown of the addresses this PC really has, ending with Custom IP….
    // Auto-picked / listed addresses stay the usual choice; a saved address that isn't in the list is shown as the custom value.
    // With one cab the stand-in LM follows the cab address, as before.
    const known = (data.knownIps?.[f.name] || []).filter(k => k.kind !== "current");
    const pcbSel = el("select", { "aria-label": "This cab's address" });
    const pcbPick = fillIpPicker(pcbSel, { choices: known.map(k => ({ value: k.ip, label: `${k.label} · ${k.ip}` })), current: f.pcbIp || "", allowEmpty: !f.pcbIp });
    const pcb = { get value() { return ipPickerValue(pcbSel); } };
    const lmSel = el("select", { "aria-label": "Real LM IP" });
    const lmPick = fillIpPicker(lmSel, { choices: (data.lanChoices || []).map(c => ({ value: c.ip, label: `${c.ip} (${c.name})` })), current: f.lmIp || "", allowEmpty: !f.lmIp });
    const lmip = { get value() { return ipPickerValue(lmSel); } };
    // Graphics: one display-mode choice instead of two True/False boxes; each select starts on the file's current value.
    const isT = v => (v || "").toLowerCase() === "true";
    const modeOf = (w, b) => w == null && b == null ? "" : !isT(w) ? "full" : isT(b) ? "borderless" : "windowed";
    const MODES = { full: "Fullscreen", windowed: "Windowed", borderless: "Borderless window" };
    const pick = (opts, cur, unset) => { const o = el("select", {}, ...(cur ? [] : [el("option", { value: "", text: unset })]), ...opts.map(([v, t]) => el("option", { value: v, text: t, selected: v === cur }))); return o; };
    const resOpts = data.options.resolutions.map(r => [r, r]), skipOpts = data.options.openingSkips.map(v => [v, { None: "Don't skip", SkipReminder: "Skip the reminder", SkipBrand: "Skip the logos", SkipAll: "Skip all opening screens" }[v] || v]);
    const ynOpts = [["True", "On"], ["False", "Off"]];
    const canon = (opts, v) => opts.find(([k]) => k.toLowerCase() === (v || "").toLowerCase())?.[0] || "";
    const res = pick(resOpts, canon(resOpts, f.resolution), "Not set"), dmode = pick(Object.entries(MODES), modeOf(f.windowed, f.borderlessWindow), "Not set");
    const fl = pick(ynOpts, canon(ynOpts, f.framerateLimit), "Not set"), skip = pick(skipOpts, canon(skipOpts, f.openingScreenSkip), "Not set");
    const lres = pick(resOpts, canon(resOpts, f.lmResolution), "Not set"), lmode = pick(Object.entries(MODES), modeOf(f.lmWindowed, f.lmBorderlessWindow), "Not set");
    const lfl = pick(ynOpts, canon(ynOpts, f.lmFramerateLimit), "Not set"), lskip = pick(skipOpts, canon(skipOpts, f.lmOpeningScreenSkip), "Not set");
    // [2026-12-08] VsyncOff in this cab's own xinput-hook.ini (per cab; shown in the Graphics tab).
    // [2026-12-12] The box now reads "VSync on": checked = VsyncOff=0, unchecked = VsyncOff=1 (VSync off, still the default).
    // Only the display is inverted; the saved key, the API field (vsyncOff) and the defaults are unchanged.
    const vsyncOn = el("input", { type: "checkbox", checked: f.vsyncOff !== true, "aria-label": "VSync on" });
    const snow = el("input", { type: "checkbox", checked: true });
    const note8k = el("p", { class: "hint" });
    const check8k = () => { const bad = (r, m) => r.value === "8k" && m.value !== "borderless"; note8k.textContent = bad(res, dmode) || bad(lres, lmode) ? "8k needs Borderless window (Windowed and Borderless both on)." : ""; };
    [res, dmode, lres, lmode].forEach(x => x.addEventListener("change", check8k)); check8k();
    const modeEdit = (e, sel, w0, b0, wk, bk) => { const m = sel.value; if (!m || m === modeOf(w0, b0)) return; e[wk] = m !== "full"; if (m !== "full" || b0 != null) e[bk] = m === "borderless"; };
    // [2026-11-19] Off by default and only shown when something isn't online: a save must not change battle mode unless ticked.
    const bm = el("input", { type: "checkbox" }), serial = el("input", { type: "checkbox" });
    // [2026-11-19] Full dev menu through the folder's own bngrw.dll ([devmenu] EnableFullDevMenu); only the ini line changes.
    const devmenu = el("input", { type: "checkbox", id: "devmenu-" + (f.id || f.name), checked: !!f.fullDevMenu, disabled: f.dllSupportsDevMenu !== true });
    const o = f.devOptions || {};
    // [2026-12-13 facelift] Input delay is a frames dropdown on the Play tab (keyDelay, 0-16)
    const keyDelay = el("select", { "aria-label": "Input latency in frames", disabled: o.keyDelay == null && !f.hasTestMode },
      ...(o.keyDelay == null ? [el("option", { value: "", text: "Not set" })] : []),
      ...Array.from({ length: 17 }, (_, i) => el("option", { value: String(i), text: i === 1 ? "1 frame" : i + " frames", selected: o.keyDelay === i })));
    const d6 = el("input", { type: "checkbox", checked: o.debug6 === 1, disabled: o.debug6 == null, "aria-label": "Connect during ALL.Net maintenance" });
    const d27 = el("input", { type: "checkbox", checked: o.debug27 === 1, disabled: o.debug27 == null, "aria-label": "No error when PCB 1 or 2 are absent" });
    const wan = el("input", { type: "number", min: 0, max: 9999, value: o.wanMatchingGroupId ?? "", disabled: o.wanMatchingGroupId == null && !f.hasTestMode, "aria-label": "Online matching ID" });
    const lan = el("input", { type: "number", min: 0, max: 9999, value: o.lanMatchingGroupId ?? "", disabled: o.lanMatchingGroupId == null && !f.hasTestMode, "aria-label": "LAN matching ID" });
    const streak = el("input", { type: "number", min: 0, max: 99, value: o.initWinstreakCount ?? "", disabled: o.initWinstreakCount == null && !f.hasTestMode, "aria-label": "Initial win streak" });
    const stages = el("input", { type: "number", min: 0, max: 99, value: o.routeBattleStageNum ?? "", disabled: o.routeBattleStageNum == null && !f.hasTestMode, "aria-label": "CPU route stage count" });
    const numChanged = (input, cur) => input.value !== "" && Number.isFinite(+input.value) && +input.value !== cur;
    const kbOn = select(["True", "False"], f.keyboardEnabled, "Keyboard: keep");
    const kb = data.options.keyboardFields.map(k => [k, select(data.options.keys, (f.keyboard[k] || "").split(",")[0], `${k}: keep`)]);
    const padPlay = el("input", { type: "checkbox", checked: f.useGamePad === 1, disabled: f.useGamePad == null, "aria-label": "Gamepad play" });
    // TEST menu options (testmode_pcb.json) with known ranges, grouped like the in-game menu.
    const tmVals = f.testMenuValues || {};
    const tmSpec = (data.options && data.options.testMenu) || [];
    const tmInputs = {};
    const tmControl = o => {
      const cur = tmVals[o.key];
      const missing = cur == null && !f.hasTestMode;
      const absent = cur == null;
      if (o.kind === "toggle") {
        const box = el("input", { type: "checkbox", checked: cur === 1, disabled: absent, "aria-label": o.setting, "data-tm": o.key });
        tmInputs[o.key] = box;
        return el("label", { class: "check", title: o.help || "" }, box, " " + o.setting + (absent ? " (not in the file)" : ""));
      }
      const inp = el("input", { type: "number", min: o.min, max: o.max, value: cur ?? "", disabled: absent && !f.hasTestMode, "aria-label": o.setting, "data-tm": o.key });
      tmInputs[o.key] = inp;
      return el("label", { title: o.help || "" }, o.setting, inp, el("small", { class: "muted", text: (o.min + "–" + o.max) + (cur == null ? " · not in the file" : " · now: " + cur) }));
    };
    const tmGroup = (name, extra) => {
      const opts = tmSpec.filter(o => o.group === name);
      if (!opts.length && !extra) return null;
      const body = [];
      const ints = opts.filter(o => o.kind !== "toggle");
      const toggles = opts.filter(o => o.kind === "toggle");
      if (ints.length) body.push(el("div", { class: "tmgrid" }, ...ints.map(tmControl)));
      if (toggles.length) body.push(el("div", {}, ...toggles.map(tmControl)));
      if (extra) body.push(extra);
      return el("div", {}, el("h4", { text: name }), ...body);
    };
    const edit = () => {
      const e = {};
      if (t.value && +t.value !== f.terminal) e.terminal = +t.value;
      if (server.value.trim() && server.value.trim() !== f.server) e.server = server.value.trim();
      if (pcb.value.trim() && pcb.value.trim() !== f.pcbIp) e.pcbIp = pcb.value.trim();
      if (lmip.value.trim() && lmip.value.trim() !== f.lmIp) e.lmIp = lmip.value.trim();
      if (res.value && res.value !== canon(resOpts, f.resolution)) e.resolution = res.value;
      modeEdit(e, dmode, f.windowed, f.borderlessWindow, "windowed", "borderlessWindow");
      if (fl.value && fl.value !== canon(ynOpts, f.framerateLimit)) e.framerateLimit = fl.value === "True";
      if (skip.value && skip.value !== canon(skipOpts, f.openingScreenSkip)) e.openingScreenSkip = skip.value;
      if (lres.value && lres.value !== canon(resOpts, f.lmResolution)) e.lmResolution = lres.value;
      modeEdit(e, lmode, f.lmWindowed, f.lmBorderlessWindow, "lmWindowed", "lmBorderlessWindow");
      if (lfl.value && lfl.value !== canon(ynOpts, f.lmFramerateLimit)) e.lmFramerateLimit = lfl.value === "True";
      if (lskip.value && lskip.value !== canon(skipOpts, f.lmOpeningScreenSkip)) e.lmOpeningScreenSkip = lskip.value;
      if (vsyncOn.checked !== (f.vsyncOff !== true)) e.vsyncOff = !vsyncOn.checked;
      e.alsoSnowLauncher = snow.checked;
      e.battleModeOnline = bm.checked;
      if (f.dllSupportsDevMenu === true && devmenu.checked !== !!f.fullDevMenu) e.fullDevMenu = devmenu.checked;
      if (numChanged(keyDelay, o.keyDelay)) e.keyDelay = +keyDelay.value;
      if (o.debug6 != null && (d6.checked ? 1 : 0) !== o.debug6) e.debugParam6 = d6.checked ? 1 : 0;
      if (o.debug27 != null && (d27.checked ? 1 : 0) !== o.debug27) e.debugParam27 = d27.checked ? 1 : 0;
      if (numChanged(wan, o.wanMatchingGroupId)) e.wanMatchingGroupId = +wan.value;
      if (numChanged(lan, o.lanMatchingGroupId)) e.lanMatchingGroupId = +lan.value;
      if (numChanged(streak, o.initWinstreakCount)) e.initWinstreakCount = +streak.value;
      if (numChanged(stages, o.routeBattleStageNum)) e.routeBattleStageNum = +stages.value;
      if (serial.checked) e.randomizeSerial = true;
      if (kbOn.value && kbOn.value !== f.keyboardEnabled) e.keyboardEnabled = kbOn.value === "True";
      if (f.useGamePad != null && padPlay.checked !== (f.useGamePad === 1)) e.useGamePad = padPlay.checked;
      const keys = Object.fromEntries(kb.filter(([k, s]) => s.value && s.value !== (f.keyboard[k] || "").split(",")[0]).map(([k, s]) => [k, s.value]));
      if (Object.keys(keys).length) e.keyboard = keys;
      const tm = {};
      for (const o of tmSpec) {
        const input = tmInputs[o.key], cur = tmVals[o.key];
        if (!input || input.disabled) continue;
        if (o.kind === "toggle") { if (cur != null && (input.checked ? 1 : 0) !== cur) tm[o.key] = input.checked ? 1 : 0; }
        else if (numChanged(input, cur)) tm[o.key] = +input.value;
      }
      if (Object.keys(tm).length) e.testMenu = tm;
      return e;
    };
    currentEdit = edit;
    // [2026-11-22] Sub-tabs (Network, Graphics, Test menu, Dev menu, Controls). Every tab's fields stay in the card
    // (only hidden), so edits on any tab survive switching and go into one Preview / save; a dot marks tabs with edits.
    const folderTabs = tabs => {
      const bar = el("div", { class: "tabs folder-tabs", role: "tablist", "aria-label": "Cab settings sections" });
      const panes = tabs.map(([id, title, kids]) => el("div", { class: "folder-pane", "data-ftab": id, role: "tabpanel" }, ...kids));
      const btns = tabs.map(([id, title]) => el("button", { type: "button", class: "tab", role: "tab", "data-ftab": id, text: title }));
      const show = id => {
        if (!tabs.some(t => t[0] === id)) id = tabs[0][0];
        folderTab = id;
        btns.forEach(b => { const on = b.dataset.ftab === id; b.classList.toggle("on", on); b.setAttribute("aria-selected", String(on)); });
        panes.forEach(p => p.hidden = p.dataset.ftab !== id);
      };
      btns.forEach(b => b.addEventListener("click", () => show(b.dataset.ftab)));
      bar.append(...btns);
      const snap = n => n.type === "checkbox" || n.type === "radio" ? String(n.checked) : n.value;
      setTimeout(() => panes.forEach((p, i) => {
        const fields = [...p.querySelectorAll("input,select,textarea")];
        const start = new Map(fields.map(n => [n, snap(n)]));
        const mark = () => btns[i].classList.toggle("dirty", fields.some(n => start.get(n) !== snap(n)));
        p.addEventListener("input", mark); p.addEventListener("change", mark);
      }), 0);
      show(folderTab);
      return [bar, ...panes];
    };
    // [2026-12-13 facelift] Cab Settings: Play (what a player changes), Controls, Card & Network (only with 2+ cabs or a
    // failed address check) and Advanced (closed groups). Every field still feeds the same edit() and one Preview / save.
    const nCabs = (data.folders || []).filter(x => !x.error).length;
    const checks = data.ipChecks?.[f.name] || [];
    const netProblem = checks.some(c => c.level === "bad" || c.level === "warn");
    const field = (label, ctl, help) => el("label", {}, el("span", { class: "cs-l", text: label }), ctl, help ? el("small", { class: "muted", text: help }) : null);
    const sw = (box, label) => el("label", { class: "check cs-switch" }, box, el("span", { text: label }));
    const group = (title, kids) => el("details", { class: "cs-group" }, el("summary", { text: title }), el("div", { class: "cs-groupbody" }, ...kids.filter(Boolean)));
    const removeBtn = opts.compact ? null : el("button", { type: "button", class: "danger", onclick: e => busy(e.target, async () => { if (removeFolderConfirm(f.name || "this folder")) { await api("/api/op/games/remove", { name: f.id || f.name }); if (modal) closeModal(false); draw(); } }), text: "Remove this folder" });
    const playKids = [
      matchServerRow(f),
      el("h4", { class: "cs-sect", text: "Display" }),
      el("div", { class: "grid2 cs-grid" }, field("Display mode", dmode), field("Resolution", res), field("Frame limit (60 fps)", fl), field("Skip opening screens", skip)),
      sw(vsyncOn, "VSync on"),
      note8k,
      el("h4", { class: "cs-sect", text: "Input" }),
      el("div", { class: "grid2 cs-grid" },
        el("div", { class: "cs-cell" }, sw(padPlay, "Gamepad play"), f.useGamePad == null ? el("small", { class: "muted", text: "Turn Gamepad on in the game's test menu first." }) : null),
        field("Input delay", keyDelay, "Lower feels snappier. 4 is the arcade default.")),
    ];
    const netKids = [
      el("div", { class: "grid2 cs-grid" },
        field("Seat (TERMINAL No.)", t, f.terminal != null ? "Now: Seat " + f.terminal : "Not set"),
        field("This cab's address", pcbPick, "Picked for you. Only change it if a check below fails.")),
      checks.length ? el("ul", { class: "plain hint" }, ...checks.map(c => el("li", { class: c.level === "bad" ? "bad" : c.level === "warn" ? "warn" : "", text: c.text }))) : null,
      lanFolderHint(data.lanHint, f),
    ];
    const advKids = [
      data.realLm ? group("LM display", [
        el("div", { class: "grid2 cs-grid" }, field("LM resolution", lres), field("LM display mode", lmode), field("LM frame limit", lfl), field("LM opening screens", lskip)),
        field("Real LM IP (lmnfig.ini, only used when you run the real LM)", lmPick)]) : null,
      group("Dev menu", [
        el("label", { class: "check" }, devmenu, "Full dev menu (Development settings at the bottom of the Test menu)"),
        f.dllSupportsDevMenu === true ? el("p", { class: "hint warn", text: "Keep option #6 on and the online matching ID at 0, or online play can fail." })
          : el("p", { class: "hint", text: f.dllSupportsDevMenu === false ? "This folder's bngrw.dll can't turn the dev menu on." : "No bngrw.dll in this folder." }),
        f.hasTestMode ? el("div", { class: "grid2 cs-grid" },
          field("Online matching ID", wan, "0 = normal public matching."), field("LAN matching ID", lan, "0 = default."),
          field("Initial win streak", streak), field("CPU route stage count", stages)) : el("p", { class: "muted", text: "29/testmode_pcb.json not found; it is created by the game's test menu." }),
        f.hasTestMode ? el("div", {},
          el("label", { class: "check" }, d6, "#6 Connect during ALL.Net maintenance (JST 2–7)"),
          el("label", { class: "check" }, d27, "#27 No error when PCB 1/2 are absent")) : null,
        f.hasTestMode ? el("details", { class: "devparams" },
          el("summary", { text: "All debug parameters (#0–61)" }),
          el("div", {}, ...tmSpec.filter(o => o.group === "Development settings").map(tmControl))) : null]),
      group("Test menu", [
        el("div", { class: "testmenu" },
          f.hasTestMode ? tmGroup("Game options") : el("p", { class: "muted", text: "29/testmode_pcb.json not found; it is created by the game's test menu." }),
          f.hasTestMode ? tmGroup("Coin options") : null,
          f.hasTestMode ? tmGroup("Close time setting") : null,
          f.hasTestMode ? tmGroup("Game PCBs setting") : null,
          f.hasTestMode ? tmGroup("Livemonitor options") : null,
          (data.options && data.options.testMenuOmitted && data.options.testMenuOmitted.length)
            ? el("details", {}, el("summary", { text: "Not included (no safe stored value or known range)" }),
                el("ul", { class: "plain hint" }, ...data.options.testMenuOmitted.map(x => el("li", { text: x.item + " — " + x.reason }))))
            : null)]),
      group("Files", [
        field("Card server address", server),
        f.battleModeNotOnline > 0 ? el("label", { class: "check" }, bm, "Change " + f.battleModeNotOnline + " battle mode setting(s) to online (0)") : null,
        el("label", { class: "check" }, serial, "Randomize cab serial" + (f.serialSet ? "" : " (none set)") + " · the value is never shown"),
        f.hasSnowLauncher ? el("label", { class: "check" }, snow, "Also update SnowLauncher.ini so it doesn't put the old values back") : null,
        f.hasSnowLauncher && f.snowOutOfSync?.length ? el("p", { class: "banner warn", text: "SnowLauncher.ini differs from the game files for: " + f.snowOutOfSync.join(", ") + "." }) : null]),
      removeBtn ? group("Danger", [el("p", { class: "hint", text: "Takes this folder off the Client. Game files are not deleted." }), removeBtn]) : null,
    ];
    const tabs = [["play", "Play", playKids],
      ["controls", "Controls", [
        el("p", { class: "hint", "data-i18n": "extra.cab_controls_hint", text: "Controls for this cab. Bind keys and pads by pressing them. Controls have their own Preview Changes and Save (backed up first), separate from the other tabs." }),
        el("iframe", { class: "cab-ctl-frame", loading: "lazy", title: "Controls", src: "/binds?embed=1&cabonly=1&cab=" + encodeURIComponent(f.id || f.name) })]],
      (nCabs > 1 || netProblem) ? ["net", "Card & Network", netKids] : null,
      ["advanced", "Advanced", advKids]].filter(Boolean).filter(t => !opts.compact || t[0] !== "controls");
    const name = nameRow(f); name.title = f.path || "";
    return el("section", { class: "card folder cabset" + (opts.compact ? " compact" : "") },
      el("header", { class: "cs-head" }, el("div", {}, name),
        el("div", { class: "cs-headacts" }, f.running ? el("span", { class: "pill warn", text: "Running" }) : el("span", { class: "pill", text: "Stopped" }),
          f.canUndo ? el("button", { class: "ghost", disabled: !!f.running, title: f.running ? "Undo is blocked while the cab is running: it moves files the game may have open." : "", onclick: e => busy(e.target, async () => { if (f.running) return; const r = await api("/api/op/games/undo", { name: f.id || f.name }); banner(r.message); draw(); }), text: "Undo last save" }) : null)),
      f.testModeProblem ? el("p", { class: "banner warn", text: f.testModeProblem }) : null,
      ...folderTabs(tabs),
      el("div", { class: "row end folder-foot cs-foot" },
        el("span", { class: "cs-note", text: f.running ? "Cab is running: changes apply after the cab restarts." : "Changes take effect next time this cab starts." }),
        modal ? el("button", { type: "button", class: "ghost", onclick: () => closeModal(true), text: "Cancel" }) : null,
        el("button", { type: "button", class: "primary", onclick: e => busy(e.target, async () => { if (!ipPickerCheck(pcbSel, { allowEmpty: true }) || !ipPickerCheck(lmSel, { allowEmpty: true })) return; showPreview(await previewEdits(f, edit())); }), text: "Review and save" })));
  };
  // [2026-11-19] Rename in place: the pencil turns the name into a text box (Enter/Save, Esc/Cancel). Only the label
  // changes; the folder on disk keeps its name. Links use the folder's stable id, so they survive a rename.
  const nameRow = f => {
    const box = el("div", { class: "namerow" });
    const show = () => box.replaceChildren(el("h2", { text: f.name }), ...(cabTag(f) ? [el("span", { class: "pill cabtag", text: cabTag(f) })] : []),
      el("button", { type: "button", class: "ghost icon", title: "Rename (only the label; the folder on disk isn't renamed)", "aria-label": `Rename ${f.name}`, onclick: edit, text: "✎" }));
    const edit = () => {
      const input = el("input", { value: f.name, maxlength: 40, "aria-label": "New name" });
      const save = async btn => busy(btn, async () => {
        const n = input.value.trim();
        if (!n) return banner("Type a name.", "warn");
        if (n === f.name) return show();
        await api("/api/op/games/rename", { id: f.id, newName: n }); banner(`Renamed to ${n}. The folder on disk is unchanged.`); await draw(); });
      input.addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); save(null); } else if (e.key === "Escape") show(); });
      box.replaceChildren(input, el("button", { type: "button", onclick: e => save(e.target), text: "Save" }), el("button", { type: "button", class: "ghost", onclick: show, text: "Cancel" }));
      input.focus(); input.select();
    };
    show(); return box;
  };
  // [2026-11-21] Setup "Same for all cabs": Graphics, Dev menu and the card server address apply to every closed cab.
  // Seat (TERMINAL No.), each cab's IP and a new serial stay on the cab being edited. A running cab can be saved; changes apply after it restarts.
  const previewEdits = async (f, e) => {
    if (!opts.sameForAll?.()) return await api("/api/op/games/preview", { name: fid(f), edit: e });
    const shared = { ...e };
    delete shared.terminal; delete shared.pcbIp; delete shared.lmIp; delete shared.randomizeSerial;
    const items = [], notes = [];
    for (const x of (data.folders || []).filter(x => !x.error)) {
      const edit = { ...shared };
      if (fid(x) === fid(f)) {
        if (e.terminal != null) edit.terminal = e.terminal;
        if (e.pcbIp != null) edit.pcbIp = e.pcbIp;
        if (e.lmIp != null) edit.lmIp = e.lmIp;
        if (e.randomizeSerial) edit.randomizeSerial = true;
      }
      const p = await api("/api/op/games/preview", { name: fid(x), edit });
      items.push(p);
      if (p.running) notes.push(x.name + " is running: changes apply after the cab restarts.");
    }
    const rows = items.flatMap(p => (p.rows || []).map(r => ({ ...r, file: (p.name || "") + " · " + r.file })));
    const allNotes = [...notes, ...items.flatMap(p => p.notes || [])];
    return { all: true, items, rows, notes: allNotes, running: items.some(p => p.running) };
  };
  // [2026-12-09] The preview names the cab it saves to (seat and folder), not just "config.ini".
  const previewTitle = p => {
    if (p.all) return cabL("cab.save_title_all", "Save changes to all cabs");
    const f = (data?.folders || []).find(x => !x.error && ((p.folder && x.path && String(x.path).toLowerCase() === String(p.folder).toLowerCase()) || x.name === p.name));
    const c = f || { name: p.name, path: p.folder };
    const t = cabOptionText(c);
    return t ? cabL("cab.save_title", "Save changes to {0}", t) : "";
  };
  const showPreview = p => {
    preview = p;
    const h = pv("preview")?.querySelector("h2");
    if (h) { if (h.dataset.base === undefined) h.dataset.base = h.textContent; h.textContent = previewTitle(p) || h.dataset.base; }
    const rows = p.rows || [];
    pv("pvrows").replaceChildren(...(rows.length ? rows.map(r => el("tr", {}, el("td", { text: r.file }), el("td", { text: r.setting }), el("td", { text: r.before }), el("td", { text: r.after }))) : [el("tr", {}, el("td", { colspan: 4, class: "muted", text: "Nothing to change." }))]));
    pv("pvnotes").replaceChildren(...(p.notes || []).map(n => el("li", { text: n })));
    const blocked = p.all ? (p.items || []).every(x => !(x.rows || []).length) : !rows.length;
    const runNote = p.all ? (p.items || []).filter(x => x.running).map(x => x.name + " is running: changes apply after the cab restarts.").join(" ") : (p.running ? "This cab is running: changes apply after the cab restarts." : "");
    pv("pvwarn").hidden = !runNote; pv("pvwarn").textContent = runNote;
    if (pv("pvwarn")) pv("pvwarn").className = runNote ? "banner warn" : "banner";
    pv("pvok").disabled = blocked;
    pv("preview").showModal();
  };
  const wirePreview = () => {
    const dlg = pv("preview"); if (!dlg || dlg.dataset.wired) return;
    dlg.dataset.wired = "1";
    pv("pvcancel").addEventListener("click", () => dlg.close());
    pv("pvok").addEventListener("click", e => busy(e.target, async () => {
      const items = preview.all ? (preview.items || []).filter(x => x.id && (x.rows || []).length) : (!(preview.rows || []).length ? [] : [preview]);
      const msgs = [];
      for (const x of items) { const r = await api("/api/op/games/apply", { id: x.id }); msgs.push(r.message); }
      dlg.close(); banner(msgs.join(" ") || "Nothing to save."); await draw();
    }));
  };
  const hasChanges = () => {
    const e = currentEdit() || {};
    return Object.keys(e).some(k => k !== "alsoSnowLauncher" && k !== "battleModeOnline" && k !== "keyboardAlsoLm") || !!e.battleModeOnline;
  };
  return { fid, load, draw, render, toggle, closeModal, wirePreview, showPreview, nameRow, folderCard, hasChanges, currentEdit: () => currentEdit(), get data() { return data; }, get openId() { return openId; }, setOpen(id) { openId = id; } };
}

// [2026-11-21] Setup step 8: the same Cabs/Game folders settings panel, compact, with a cab picker and Same for all.
function mountSetupCabSettings() {
  const empty = $("#s-cabset-empty");
  const host = $("#s-cabset-host");
  if (!host) return { refresh: async () => {}, hasChanges: () => false, summary: () => "No folders yet." };
  const ed = bindFolderSettings({
    host,
    compact: true,
    sameForAll: () => !!$("#s-cabset-all")?.checked,
    ids: { preview: "s-cabset-preview", pvwarn: "s-cabset-pvwarn", pvrows: "s-cabset-pvrows", pvnotes: "s-cabset-pvnotes", pvok: "s-cabset-pvok", pvcancel: "s-cabset-pvcancel" },
  });
  ed.wirePreview();
  const fill = async () => {
    await ed.load();
    const folders = (ed.data?.folders || []).filter(f => !f.error);
    if (empty) empty.hidden = folders.length > 0;
    host.hidden = folders.length === 0;
    const sel = $("#s-cabset-pick");
    if (!sel) return;
    // [2026-12-09] Start on cab 1 (the main folder), never just the first row; keep the player's own pick on later refreshes.
    const keep = sel.value || ed.openId, ids = folders.map(f => ed.fid(f));
    const start = ids.includes(keep) ? keep : (cabOneOf(folders) ? ed.fid(cabOneOf(folders)) : ids[0]);
    sel.replaceChildren(...folders.map(f => el("option", { value: ed.fid(f), text: cabOptionText(f) + (f.running ? " (running)" : ""), selected: ed.fid(f) === start })));
    if (folders.length) { sel.value = start; ed.setOpen(start); ed.render(); }
    else { ed.setOpen(null); ed.render(); }
  };
  $("#s-cabset-pick")?.addEventListener("change", () => { ed.setOpen($("#s-cabset-pick").value); ed.render(); });
  const summary = () => {
    const folders = (ed.data?.folders || []).filter(f => !f.error);
    if (!folders.length) return "No folders yet.";
    return folders.map(f => {
      const o = f.devOptions || {};
      const isT = v => (v || "").toLowerCase() === "true";
      const mode = (w, b) => w == null && b == null ? "" : !isT(w) ? "fullscreen" : isT(b) ? "borderless" : "windowed";
      const parts = [f.resolution, mode(f.windowed, f.borderlessWindow), o.keyDelay != null ? "latency " + o.keyDelay + "f" : null].filter(Boolean);
      return f.name + (parts.length ? ": " + parts.join(", ") : "");
    }).join(" · ");
  };
  return { refresh: fill, hasChanges: () => ed.hasChanges(), summary };
}


// [2026-11-23] Add folder form shared by Game folders and Cabs > Game folders (same /api/op/games/add + browse).
function bindAddFolder(opts) {
  const btn = $("#addfolderbtn"), form = $("#addform");
  if (!btn || !form) return;
  btn.addEventListener("click", () => { form.hidden = false; btn.hidden = true; $("#path")?.focus(); });
  $("#addcancel")?.addEventListener("click", () => { form.reset(); form.hidden = true; btn.hidden = false; });
  // [2026-11-20] the patches box follows Setup's Game patches choice (none = unticked)
  api("/api/op/settings").then(st => { const hp = st.hookPatches; const c = $("#addhook"); if (c && hp) c.checked = !!hp.install && (hp.pairKeepSearching || hp.freePlayNoEnd || hp.dynamicInputDelay); }).catch(() => { });
  form.addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => {
    const r = await api("/api/op/games/add", { path: val("path"), name: val("fname") || null, devMenu: $("#adddev")?.checked === false ? "0" : "1", hook: $("#addhook")?.checked === false ? "0" : "1", freePlay: $("#addfree")?.checked ? "1" : "0" });
    const hookBad = r.hook && (r.hook.state === "skipped" || r.hook.state === "error");
    e.target.reset(); e.target.hidden = true; btn.hidden = false;
    const addrBad = r.addresses && r.addresses.fix;
    banner((r.message || "Folder added.") + (r.addresses?.message ? " " + r.addresses.message : "") + (r.cardNote ? " " + r.cardNote : "") + (r.devMenu ? " " + r.devMenu : "") + (r.freePlay ? " " + r.freePlay : "") + (r.hook ? " " + r.hook.message : ""), (r.devMenu && r.devMenu.startsWith("Dev menu defaults not set")) || (r.freePlay && r.freePlay.startsWith("Free play not set")) || hookBad || addrBad ? "warn" : "");
    if (addrBad) fixLink(r.addresses.fix);
    if (opts?.afterAdd) await opts.afterAdd(r);
  }); });
  form.querySelector(".browse")?.addEventListener("click", e => busy(e.target, () => browseFolder("path")));
  mountFolderFinder(opts);
}

pages.games = async () => {
  // The Game folders page (also linked from Settings) uses the same list as Cabs › Game folders (pages.cabs in parity.js).
  const lmLine = st => {
    const p = $("#lmline"), lm = st?.lm; if (!p || !lm) return; p.hidden = false;
    const label = "LM · " + ({ local: "Local", relay: "Relay", official: "Official", lite: "Lite Monitor", off: "Off" }[lm.mode] || lm.mode) + ": ";
    const mismatch = (lm.mismatch && lm.mismatch.length) ? " " + (lm.mismatchLine || ("A game folder still uses " + lm.mismatch.join(", ") + ", not the stand-in LM address " + (lm.lanIp || "") + ".")) : "";
    p.className = "lmline " + (lm.hubProblem || lm.state === "error" || mismatch ? "bad" : lm.state === "running" ? "ok" : "muted");
    p.replaceChildren(el("b", { text: label }), document.createTextNode((lm.message || lm.state) + " · " + hubStateText(lm) + mismatch));
  };
  lmLine(status); pollVisible(async () => { lmLine(await api("/api/status")); }, 10000);
  if (typeof pages.cabs === "function") await pages.cabs();
  try { lmLine(await api("/api/status")); } catch { }
};

// [2026-12-02 item 15] Hook settings › Advanced: the shared netcode profile. [2026-12-15] Netcode is always locked: there is no unlock
// switch any more, so every player keeps the same netcode settings. This only shows what they are.
let patchesNetcode = { locked: true, profile: {} };
function drawNetcodeUnlock(redraw) {
  const host = document.getElementById("netcodeunlock"); if (!host) return;
  host.replaceChildren(el("details", { class: "adv" }, el("summary", { text: "Advanced: netcode" }),
    el("span", { class: "pill", text: "Same for every player" }),
    el("p", { class: "hint", text: "Every cab uses the same standard netcode settings as every other player. The Client puts them back each time it starts, and a cab whose settings are different plays offline until they match: " +
      Object.entries(patchesNetcode.profile).map(([k, v]) => k + "=" + v).join(", ") + "." })));
}

// [2026-12-04] Hook settings: a simple per-cab Restore original exe button. Restores the first
// <exe>.bak-original-<timestamp> backup if one is present. Disabled while that cab is running; a plain line when there is no backup.
function mountRestoreOriginalExe(host) {
  if (!host) return;
  const draw = async () => {
    let data;
    try { data = await api("/api/op/patches"); }
    catch (e) { host.replaceChildren(el("p", { class: "muted", text: e.message || "Couldn't read cab folders." })); return; }
    const prof = data.netcodeProfile;
    const profile = Array.isArray(prof) ? Object.fromEntries(prof.map(x => [x.key, x.value])) : (prof || data.profile || {});
    patchesNetcode = { locked: data.netcodeLocked !== false, profile };
    drawNetcodeUnlock(draw);
    const folders = data.folders || [];
    if (!folders.length) { host.replaceChildren(el("p", { class: "muted", text: "No game folders yet. Add one on Cabs, then you can restore a patched exe here." })); return; }
    host.replaceChildren(...folders.map(f => {
      const undo = () => busy(null, async () => {
        const r = await api("/api/op/patches/undo", { name: f.name }); banner(r.message, r.ok === false ? "bad" : ""); await draw();
      });
      const line = !f.hasOriginalBackup
        ? el("p", { class: "muted", text: "No original exe backup in this folder." })
        : el("button", { type: "button", class: "ghost", disabled: !!f.running || !f.hasOriginalBackup, onclick: undo, text: "Restore original exe" });
      const bak = f.originalBackupName ? el("p", { class: "hint", text: f.originalBackupName + " was created automatically in this folder before the first patch is applied." }) : null;
      const note = f.running && f.hasOriginalBackup ? el("p", { class: "hint", text: "Close this cab first, then restore." }) : null;
      return el("div", { class: "restore-exe" }, el("div", {}, el("b", { text: f.name }), f.path ? el("div", { class: "muted cabpath", title: f.path, text: f.path }) : null), line, bak, note);
    }));
  };
  draw();
  host._reloadRestoreExe = draw;
}

// Retired Exe patches page: browsers are redirected to Hook settings. The identifier is kept so older tests can slice the file.
pages.patches = async () => {
  if (location.pathname === "/patches" || location.pathname === "/settings/patches") location.replace("/settings/hook");
};

function whoLabel() {
  if (!status) return "";
  let w = status.local ? "This PC (operator)" : status.operatorAccess ? "Operator" : "";
  if (status.signedInCard) w = (w ? w + " · " : "") + (status.cardName || "Card signed in");
  return w;
}
function updateWho() { setTextIfChanged($("#who"), whoLabel()); }

const RECENT_CARDS = "exvs2-recent-cards";
function maskAccess(code) {
  const d = String(code || "").replace(/\s/g, "");
  return d.length >= 4 ? "•••• " + d.slice(-4) : "";
}
// [2026-11-23] Scope Recent cards to this Client install. The unscoped key was shared by every Client at 127.0.0.1.
function recentCardsKey(id) { return id ? RECENT_CARDS + ":" + id : ""; }
function recentMigratedKey(id) { return RECENT_CARDS + "-migrated:" + id; }
function recentInstallId() { return (typeof status !== "undefined" && status && status.installId) || ""; }
function sanitizeRecents(raw) {
  return (Array.isArray(raw) ? raw : []).filter(x => x && typeof x === "object" && !x.accessCode && !x.chipId && !x.access && !x.chip);
}
function recentLast4(masked) {
  const d = String(masked || "").replace(/\s/g, "");
  return d.length >= 4 ? d.slice(-4) : "";
}
function recentOnThisClient(entry, choices) {
  if (!entry) return false;
  const cabs = (choices && choices.cabs) || [];
  const saved = (choices && choices.saved) || [];
  const last4 = recentLast4(entry.masked);
  if (last4 && (cabs.some(c => recentLast4(c.masked) === last4) || saved.some(s => recentLast4(s.masked) === last4))) return true;
  if (entry.folder && cabs.some(c => c.folderId === entry.folder)) return true;
  return false;
}
function readRecentsKey(key) {
  try { return sanitizeRecents(JSON.parse(localStorage.getItem(key) || "[]")); } catch { return []; }
}
function writeRecentsKey(key, list) {
  if (!key) return;
  localStorage.setItem(key, JSON.stringify((list || []).slice(0, 8)));
}
// Copy matching entries from the old unscoped key once, only when this local Client's card/folder catalog is known.
function migrateRecents(choices) {
  const id = recentInstallId();
  if (!id || !status || !status.local || !choices) return;
  const flag = recentMigratedKey(id);
  if (localStorage.getItem(flag)) return;
  const key = recentCardsKey(id);
  const have = readRecentsKey(key);
  const extras = readRecentsKey(RECENT_CARDS).filter(e => recentOnThisClient(e, choices)
    && !have.some(h => (e.masked && h.masked === e.masked) || (e.folder && h.folder === e.folder)));
  if (extras.length) writeRecentsKey(key, extras.concat(have));
  localStorage.setItem(flag, "1");
}
// choices: this Client's /api/card/choices when known (local + fetch ok). Hidden when the card (last 4) or folder is not here.
function loadRecents(choices) {
  try {
    const id = recentInstallId();
    if (!id) return [];
    migrateRecents(choices);
    const all = readRecentsKey(recentCardsKey(id));
    if (status && status.local && choices) return all.filter(e => recentOnThisClient(e, choices));
    return all;
  } catch { return []; }
}
function rememberRecent(entry) {
  if (!entry || entry.accessCode || entry.chipId) return;
  const id = recentInstallId();
  if (!id) return;
  const key = recentCardsKey(id);
  const cur = readRecentsKey(key).filter(x => !((entry.masked && x.masked === entry.masked) || (entry.folder && x.folder === entry.folder)));
  cur.unshift({ name: entry.name || "", masked: entry.masked || "", folder: entry.folder || "", folderName: entry.folderName || "", at: Date.now() });
  writeRecentsKey(key, cur);
}

function renderAccount() {
  const aside = $("aside.side"); if (!aside) return;
  let box = $("#side-account");
  if (!box) { box = el("div", { id: "side-account", class: "side-account side-foot" }); ($(".side-in", aside) || aside).append(box); renderShellBar(); }
  if (!status || !status.signedInCard) { box.hidden = true; box.replaceChildren(); return; }
  box.hidden = false;
  const name = status.cardName || "Card signed in";
  box.replaceChildren(
    el("div", { class: "side-account-name", text: name }),
    // [2026-11-22] No card-switch link here (user asked): switching cards stays on the My card page.
    el("div", { class: "mine-actions" },
      el("button", { type: "button", class: "ghost", id: "side-out", text: "Sign out" })));
}

// [2026-11-23] Sign out is bound once for every page (the sidebar is re-rendered, so a per-button
// onclick that called a handler only set on My card did nothing everywhere else).
async function cardSignOut() {
  try {
    await api("/api/card/logout", {});
    if (status) { status.signedInCard = false; status.cardName = ""; }
    updateWho();
    renderAccount();
    banner("Signed out.");
    if (typeof window.exvs2AfterCardSignOut === "function") await window.exvs2AfterCardSignOut();
    else if (document.body?.dataset.page && document.body.dataset.page !== "card") location.assign("/card");
    else {
      const login = $("#login"), mine = $("#mine");
      if (login && mine) { login.hidden = false; mine.hidden = true; }
    }
  } catch (err) {
    const detail = (err && err.message) ? String(err.message) : "";
    throw new Error(detail && /sign out/i.test(detail) ? detail : ("Couldn't sign out. " + (detail || "Try again.")));
  }
}
window.exvs2CardSignOut = cardSignOut;
if (typeof document !== "undefined" && document.addEventListener && !window.exvs2CardSignOutBound) {
  window.exvs2CardSignOutBound = true;
  document.addEventListener("click", ev => {
    const btn = ev.target.closest?.("#side-out, #cardout");
    if (!btn) return;
    ev.preventDefault();
    busy(btn, () => window.exvs2CardSignOut());
  });
}


pages.card = async () => {
  if (!window.exvs2CardPlay && !window.exvs2CardPlayLoading) {
    window.exvs2CardPlayLoading = true;
    await new Promise(res => {
      const s = document.createElement("script");
      const src = document.querySelector("script[src*='app.js']")?.src || "/app.js";
      s.src = src.replace("app.js", "cardplay.js");
      s.onload = res; s.onerror = res;
      document.head.appendChild(s);
    });
  }
  const showLogin = async () => {
    $("#login").hidden = false; $("#mine").hidden = true;
    if (status) status.signedInCard = false;
    updateWho(); renderAccount();
    await drawPicks();
  };
  const showMine = async (from) => {
    const c = await api("/api/card/me");
    $("#login").hidden = true; $("#mine").hidden = false; $("#pname").textContent = c.name;
    if (status) { status.signedInCard = true; status.cardName = c.name; }
    updateWho(); renderAccount();
    const s = c.stats, wr = (w, l) => w + l ? Math.round(100 * w / (w + l)) + "%" : "—";
    $("#stats").replaceChildren(...[["Total", s.totalWin, s.totalLose], ["Free battle", s.freeWin, s.freeLose], ["Fes", s.fesWin, s.fesLose], ["Shuffle", s.shuffleWin, s.shuffleLose]]
      .map(([n, w, l]) => el("div", { class: "stat" }, el("span", { class: "muted", text: n }), el("b", { text: `${w}W ${l}L` }), el("span", { class: "muted", text: "Win rate " + wr(w, l) }))));
    if ($("#renform")) $("#renform").dataset.rev = c.revision;
    drawPin();
    rememberRecent({ name: c.name, masked: from && from.masked, folder: from && from.folder, folderName: from && from.folderName });
    await drawEditor();
  };
  let ed = null;
  const drawEditor = async () => {
    try { ed = await api("/api/card/editor"); } catch { if ($("#editor")) $("#editor").hidden = true; return; }
    $("#editor").hidden = false;
    document.dispatchEvent(new CustomEvent("exvs2:editor", { detail: ed }));
  };
  const saveEd = (btn, body, msg) => busy(btn, async () => {
    try { await api("/api/card/editor", Object.assign({ revision: ed.revision }, body)); }
    catch (err) { if (err.code === "stale_revision") { await drawEditor(); } throw err; }
    banner(msg + " It takes effect on your next card insert."); await drawEditor(); });
  window.exvs2Editor = { reload: drawEditor, current: () => ed, save: saveEd };

  const notHere = () => { const b = $("#banner"); if (!b) return; b.hidden = false; b.className = "banner warn";
    b.replaceChildren("This card isn't on this Client yet. ", el("a", { href: "/settings#import", text: "Import your old card server (Settings)" }), " or insert the card on a ", el("a", { href: "/cabs", text: "cab" }), " once."); };
  const folderLogin = (btn, f, folderName) => busy(btn, async () => {
    try { await api("/api/card/login", { folder: f }); }
    catch (err) { if (err.code === "card_not_here") { notHere(); return; } throw err; }
    await showMine({ folder: f, folderName: folderName || f });
  });
  const drawPicks = async () => {
    const host = $("#card-picks"); if (!host) return;
    if (!drawPicks._timer) drawPicks._timer = setInterval(() => {
      if (document.hidden) return;
      const live = $("#card-picks");
      if (!live) { clearInterval(drawPicks._timer); drawPicks._timer = 0; return; }
      if (live.contains(document.activeElement)) return;
      drawPicks().catch(() => { });
    }, 3000);
    let choices = { cabs: [], saved: [] }, haveChoices = false;
    try { choices = await api("/api/card/choices"); haveChoices = true; } catch { }
    const recents = loadRecents(haveChoices ? choices : null);
    const pick = (title, meta, masked, action) => el("div", { class: "pick" },
      el("b", { text: title }),
      masked ? el("span", { class: "mc-mask muted", text: masked }) : null,
      meta ? el("span", { class: "muted", text: meta }) : null,
      action);
    const askCode = (title, masked) => {
      const ac = $("#ac"); if (ac) ac.focus();
      banner("Enter the access code for " + title + (masked ? " (" + masked + ")" : "") + ". Picking a name never signs you in on its own.", "warn");
    };
    // [2026-11-22] One merged list: each card once (by last 4 + name), tagged with where it is (cab and its server,
    // Recent, Saved). Cards in cabs first, then recent, then saved. One action per card: the cab-folder sign-in when
    // it's in a cab, else the access code (picking a name never signs in on its own). Top 5, then "Show all".
    const cards = new Map();
    const keyOf = (masked, name) => (masked || "?") + "|" + String(name || "").trim().toLowerCase();
    const find = (masked, name) => {
      if (cards.has(keyOf(masked, name))) return cards.get(keyOf(masked, name));
      if (!name && masked) { const same = [...cards.values()].filter(c => c.masked === masked); if (same.length === 1) return same[0]; }
      return null;
    };
    const whenCard = s => { if (!s) return ""; const d = new Date(s); return isNaN(d) ? "" : d.toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" }); };
    const stamp = (c, created, lastUsed) => {
      if (created && (!c.created || created < c.created)) c.created = created;
      if (lastUsed && (!c.lastUsed || lastUsed > c.lastUsed)) c.lastUsed = lastUsed;
    };
    const add = (masked, name, rank, created, lastUsed) => {
      let c = find(masked, name);
      if (!c) { c = { masked: masked || "", name: name || "", cabs: [], tags: [], recent: null, rank }; cards.set(keyOf(masked, name), c); }
      if (!c.name && name) c.name = name;
      c.rank = Math.min(c.rank, rank);
      stamp(c, created, lastUsed);
      return c;
    };
    for (const cab of choices.cabs || []) {
      const c = add(cab.masked, cab.name, 0, cab.created, cab.lastUsed);
      c.cabs.push(cab);
      cab.label = cab.cabLabel || cab.folderName;
      c.tags.push(cab.server ? `${cab.label} · ${cab.server}` : cab.label);
    }
    for (const r of recents) {
      const viaCab = r.folder ? [...cards.values()].find(c => c.cabs.some(x => x.folderId === r.folder)) : null;
      const c = viaCab || add(r.masked, r.name, 1);
      if (!c.recent) { c.recent = r; c.tags.push("Recent"); if (c.rank > 1) c.rank = 1; }
      if (r.folder && !c.cabs.length && !c.recentFolder) c.recentFolder = r;
    }
    for (const sv of choices.saved || []) {
      const c = add(sv.masked, sv.name || sv.label, 2, sv.created, sv.lastUsed);
      if (!c.tags.includes("Saved")) c.tags.push("Saved");
      if (!c.saved) c.saved = sv;
    }
    const folderHere = (folder, folderName) => {
      const folders = choices.folders || [];
      const cabs = choices.cabs || [];
      if (folder && (folders.some(f => f.id === folder) || cabs.some(x => x.folderId === folder))) return true;
      if (folderName && folders.some(f => f.name === folderName)) return true;
      return false;
    };
    for (const c of cards.values()) {
      if (c.cabs.length) { c.fromRemovedCab = false; continue; }
      if (c.saved && c.saved.fromRemovedCab) c.fromRemovedCab = true;
      const r = c.recent || c.recentFolder;
      if (r && (r.folder || r.folderName) && !folderHere(r.folder, r.folderName) && !c.cabs.length) c.fromRemovedCab = true;
    }
    const list = [...cards.values()].sort((x, y) => x.rank - y.rank || (y.recent?.at || 0) - (x.recent?.at || 0) || x.name.localeCompare(y.name));
    const cardTitle = c => c.name || c.cabs[0]?.folderName || c.saved?.label || c.recent?.folderName || "Card";
    const dropRecent = (c) => {
      const key = recentCardsKey(recentInstallId());
      const keep = readRecentsKey(key).filter(r => !(r === c.recent || (c.masked && r.masked === c.masked) || (r.folder && c.cabs.some(x => x.folderId === r.folder)) || (c.recent && r.folder && r.folder === c.recent.folder)));
      writeRecentsKey(key, keep);
    };
    const forget = (c) => {
      const title = cardTitle(c);
      if (!confirm("Forget " + title + " from this sign-in list? The card itself stays on this Client; only this remembered sign-in is removed. Cab files are not changed.")) return;
      busy(null, async () => {
        dropRecent(c);
        if (haveChoices && (c.saved || c.masked)) await api("/api/card/forget", { masked: (c.saved && c.saved.masked) || c.masked, label: (c.saved && c.saved.label) || c.name || "" });
        await drawPicks();
      });
    };
    const forgetRemoved = () => {
      const n = list.filter(c => c.fromRemovedCab && !c.cabs.length).length;
      if (!n) return;
      if (!confirm("Forget " + n + " card" + (n === 1 ? "" : "s") + " from removed cabs from this sign-in list? The cards themselves stay on this Client; only remembered sign-ins are removed. Cab files are not changed.")) return;
      busy(null, async () => {
        for (const c of list.filter(x => x.fromRemovedCab && !x.cabs.length)) dropRecent(c);
        if (haveChoices) await api("/api/card/forget", { removedCabs: true });
        await drawPicks();
      });
    };
    const row = (c) => {
      const title = cardTitle(c);
      const cab = c.cabs[0];
      const action = cab
        ? el("button", { type: "button", class: "big", text: "Use the card in " + cab.label, onclick: e => folderLogin(e.target, cab.folderId, cab.folderName) })
        : c.recentFolder && folderHere(c.recentFolder.folder, c.recentFolder.folderName)
          ? el("button", { type: "button", class: "big", text: c.recentFolder.folderName ? "Use the card in " + c.recentFolder.folderName : "Use this cab's card", onclick: e => folderLogin(e.target, c.recentFolder.folder, c.recentFolder.folderName) })
          : el("button", { type: "button", class: "ghost", text: "Enter access code", onclick: () => askCode(title, c.masked) });
      return el("div", { class: "pick", "data-find": (title + " " + c.masked + " " + c.tags.join(" ")).toLowerCase() },
        el("b", { text: title }),
        c.masked ? el("span", { class: "mc-mask muted", text: c.masked }) : null,
        el("div", { class: "pick-dates muted" },
          el("span", { text: "Created " + (whenCard(c.created) || "Unknown") }),
          el("span", { text: "Last used " + (whenCard(c.lastUsed) || "Never") })),
        el("span", { class: "pick-tags" }, ...c.tags.map(t => el("span", { class: "pill pick-tag", text: t }))),
        action,
        el("button", { type: "button", class: "ghost small pick-forget", text: "Forget", title: "Remove it from this sign-in list. The card itself stays on this Client.", onclick: () => forget(c) }));
    };
    const kids = [];
    const removedN = list.filter(c => c.fromRemovedCab && !c.cabs.length).length;
    const shownList = drawPicks._showRemoved ? list : list.filter(c => !c.fromRemovedCab);
    if (list.length) {
      const TOP = 5;
      let all = !!drawPicks._showAll, q = drawPicks._filter || "";
      const box = el("div", { class: "pick-list" });
      const more = el("button", { type: "button", class: "ghost pick-more" });
      const search = shownList.length > TOP || list.length > TOP ? el("input", { type: "search", class: "pick-search", placeholder: "Filter cards", "aria-label": "Filter cards", autocomplete: "off" }) : null;
      const draw = () => {
        const hits = shownList.filter(c => !q || row(c).dataset.find.includes(q));
        const shown = all || q ? hits : hits.slice(0, TOP);
        box.replaceChildren(...shown.map(row));
        if (!shown.length) box.append(el("p", { class: "muted", text: shownList.length ? "No card matches." : "No cards from current cabs." }));
        more.hidden = q !== "" || shownList.length <= TOP;
        more.textContent = all ? "Show fewer" : `Show all (${shownList.length})`;
      };
      more.addEventListener("click", () => { all = !all; drawPicks._showAll = all; draw(); });
      if (search) {
        search.value = q;
        search.addEventListener("input", () => { q = search.value.trim().toLowerCase(); drawPicks._filter = q; draw(); });
      }
      draw();
      kids.push(el("h3", { text: "Your cards" }), search, box, more);
      if (removedN) {
        const tog = el("label", { class: "pick-removed-toggle" },
          el("input", { type: "checkbox", checked: !!drawPicks._showRemoved, onchange: ev => { drawPicks._showRemoved = ev.target.checked; drawPicks(); } }),
          " Show " + removedN + " from removed cabs");
        const bulk = el("button", { type: "button", class: "ghost small", text: "Forget cards from removed cabs", onclick: forgetRemoved });
        kids.push(el("div", { class: "pick-removed" }, tog, bulk));
      }
    }
    host.replaceChildren(...kids.filter(Boolean));
  };

  const signOut = () => window.exvs2CardSignOut();
  const changeCard = () => busy(null, async () => {
    if (status && status.signedInCard) await api("/api/card/logout", {});
    if (location.hash === "#change") history.replaceState(null, "", location.pathname);
    await showLogin();
    banner("Choose a card, then sign in. Picking a name still needs the access code or this PC's cab folder.");
  });
  window.exvs2AfterCardSignOut = showLogin;
  window.exvs2CardChange = changeCard;

  const zero = $("#zerocards");
  if (zero) { zero.hidden = !(status.cardServer && status.cardServer.cards === 0);
    if (!zero.hidden) zero.replaceChildren("This Client has no cards yet. ", el("a", { href: "/settings#import", text: "Import your old card server" }), " in Settings, or insert a card on a cab once, then sign in here."); }
  const folders = await api("/api/card/folders");
  // Cab cards are listed in #card-picks (masked). Keep #localcards for older tests / a short note only.
  $("#localcards").replaceChildren();
  const hint = $("#nocards");
  if (hint) {
    hint.hidden = folders.length > 0 || !status.local;
    if (!folders.length && status.local) hint.replaceChildren(el("span", {}, "No game folder with a card.ini yet. Add your game folder on ", el("a", { href: "/cabs", text: "Game folders" }), " and its card shows here as a one-click sign-in."));
    else if (!folders.length) hint.replaceChildren(el("span", { text: "One-click card sign-in only works on the PC running this Client. Type your access code below." }));
    else hint.hidden = true;
  }
  await drawPicks();
  $("#cardform").addEventListener("submit", e => { e.preventDefault();
    const ac = val("ac");
    if (!ac) { banner("Enter your card's access code.", "warn"); $("#ac").focus(); return; }
    const masked = maskAccess(ac);
    busy(e.submitter, async () => { await api("/api/card/login", { accessCode: ac, pin: $("#acpin")?.value || "" }); $("#ac").value = ""; if ($("#acpin")) $("#acpin").value = ""; await showMine({ masked }); }); });
  // [2026-11-27 plan §9.3] optional card PIN (owner only)
  const drawPin = async () => {
    const box = $("#pinbox"); if (!box) return;
    try {
      const p = await api("/api/card/pin");
      box.hidden = false; $("#pincur").hidden = !p.set;
      $("#pinstate").textContent = p.set ? "A PIN is set: access-code sign-in also asks for it." : "No PIN set.";
    } catch { box.hidden = true; }
  };
  if ($("#pinform")) $("#pinform").addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => {
    const r = await api("/api/card/pin", { current: $("#pincur").value, next: $("#pinnew").value });
    $("#pincur").value = ""; $("#pinnew").value = "";
    banner(r.set ? "Card PIN saved." : "Card PIN removed."); await drawPin(); }); });
  if ($("#renform")) $("#renform").addEventListener("submit", e => { e.preventDefault(); busy(e.submitter, async () => { await api("/api/card/name", { name: val("newname"), revision: +e.target.dataset.rev }); banner("Renamed. It shows on your next card insert."); await showMine(); }); });
  // #cardout is handled by the document-level Sign out delegation.
  $("#cardchange")?.addEventListener("click", changeCard);

  if (status.signedInCard && location.hash !== "#change") { try { await showMine(); } catch { } }
  else if (location.hash === "#change") await changeCard();
};


pages.logs = async () => {
  if (!status.operatorAccess) return banner("Operator only.", "warn");
  // [2026-11-28] Ring buffer: only the newest CAP lines are kept and painted (the oldest drop off), and the box has a
  // fixed height that fills the window, so the page never grows. In Settings (a frame whose height follows its content)
  // a "% of the viewport" height would grow the frame forever, so the height comes from the outer window instead.
  const CAP = 2000;
  const fitLog = () => {
    const b = $("#log"); if (!b) return;
    if (!EMBED) { b.style.height = ""; return; }
    let h = 700; try { h = window.parent.innerHeight || h; } catch { }
    b.style.height = Math.max(260, Math.round(h - 300)) + "px";
  };
  fitLog(); if (EMBED) { try { window.parent.addEventListener("resize", fitLog); } catch { } }
  let after = 0; const lines = [];
  const rank = { debug: 0, info: 1, warn: 2, error: 3 };
  let painted = [];
  let filterKey = null;
  const box = () => $("#log");
  const cls = l => ({ warn: "w", error: "e", debug: "d" }[l.level] || "");
  const fmt = l => `${new Date(l.at).toLocaleTimeString()} ${l.level.toUpperCase().padEnd(5)} [${l.source}] ${l.text}`;
  const shownOf = () => {
    const min = rank[$("#lvl").value] ?? 0, q = $("#filter").value.toLowerCase();
    const hits = lines.filter(l => (rank[l.level] ?? 1) >= min && (!q || l.text.toLowerCase().includes(q) || l.source.toLowerCase().includes(q)));
    return hits.length > CAP ? hits.slice(-CAP) : hits;
  };
  const paint = (shown, force) => {
    const elBox = box();
    const ids = shown.map(l => l.seq);
    const key = ($("#lvl").value || "") + "\0" + ($("#filter").value || "");
    if (!force && filterKey === key && painted.length) {
      let drop = 0;
      while (drop < painted.length && (ids.length === 0 || painted[drop] !== ids[0])) drop++;
      let ok = drop < painted.length || painted.length === 0;
      const kept = painted.length - drop;
      if (ok && kept > ids.length) ok = false;
      for (let i = 0; i < kept && ok; i++) if (painted[drop + i] !== ids[i]) ok = false;
      if (ok) {
        for (let i = 0; i < drop; i++) if (elBox.firstChild) elBox.removeChild(elBox.firstChild);
        for (let i = kept; i < shown.length; i++) elBox.append(el("div", { class: cls(shown[i]), text: fmt(shown[i]) }));
        painted = ids;
        filterKey = key;
        return;
      }
    }
    elBox.replaceChildren(...shown.map(l => el("div", { class: cls(l), text: fmt(l) })));
    painted = ids;
    filterKey = key;
  };
  const draw = (force) => {
    const elBox = box();
    const follow = $("#follow").checked;
    const nearBottom = elBox.scrollHeight - elBox.scrollTop - elBox.clientHeight < 48;
    const shown = shownOf();
    paint(shown, force);
    // Auto-scroll only when Follow is on and the view was already at the bottom (or this is the first paint).
    if (follow && (force || nearBottom || elBox.scrollTop === 0)) elBox.scrollTop = elBox.scrollHeight;
    return shown;
  };
  const poll = async () => {
    if (document.hidden) return;
    const got = await api("/api/op/logs?after=" + after);
    if (got.length) {
      lines.push(...got);
      after = got[got.length - 1].seq;
      if (lines.length > CAP) lines.splice(0, lines.length - CAP);
      draw();
    }
  };
  $("#lvl").addEventListener("change", () => draw(true)); $("#filter").addEventListener("input", () => draw(true));
  $("#copy").addEventListener("click", async () => { const t = $("#log").innerText; try { await navigator.clipboard.writeText(t); banner("Copied."); } catch { banner("Select the log text and copy it.", "warn"); } });
  document.addEventListener("visibilitychange", () => { if (!document.hidden) poll().catch(() => { }); });
  await poll(); setInterval(() => poll().catch(() => { }), 1500);
};

// Opt-in browser notifications (Settings → Notifications) while a page is open.
let lastSearch = null, lastSeats = null;
function notifyLoop() {
  if (!("Notification" in window)) return;
  setInterval(async () => {
    if (Notification.permission !== "granted") return;
    try {
      const s = await api("/api/status"); const mm = s.matchmaking;
      if (!s.notifications) return;
      if (lastSearch !== null && (mm.searching ?? 0) > lastSearch) new Notification("EXVS2", { body: "Someone is searching on your matchmaking server." });
      if (lastSeats !== null && (mm.inMatch ?? 0) > lastSeats) new Notification("EXVS2", { body: "A match was found on your matchmaking server." });
      lastSearch = mm.searching ?? 0; lastSeats = mm.inMatch ?? 0;
    } catch { }
  }, 10000);
}

document.addEventListener("DOMContentLoaded", async () => {
  try { await loadStatus(); } catch (e) { banner(e.message, "bad"); }
  // The Client window may finish opening after this first status; retry so Browse… flags and "Pick a database file…" appear.
  if (status?.operatorAccess && !status.folderPicker && !status.pathPicker && !status.oldServerPicker) {
    (async () => {
      for (let i = 0; i < 20; i++) {
        await new Promise(r => setTimeout(r, 250));
        try { await loadStatus(); } catch { return; }
        if (status.folderPicker || status.pathPicker || status.oldServerPicker) return;
      }
    })();
  }
  notifyLoop();
  integrityLoop();
  teamUpLoop();
  topUpdateLoop();
  roomAutoOpenLoop();
  if (status?.operatorAccess) watchHttpsFallbackAsk();
  try { await (pages[document.body.dataset.page] || (() => { }))(); } catch (e) { banner(e.message, "bad"); }
  if (["index", "home", "cabs"].includes(document.body.dataset.page) && status?.operatorAccess) lmIpBanner().catch(() => { });
  if (["index", "cabs", "games"].includes(document.body.dataset.page) && status?.operatorAccess) noCardWatch();
});


// [2026-11-30] Client-owned card on Game folders (never shows the raw card values; never edits card.ini).
function cardCell(f) {
  const parts = [];
  if (f.hasClientCard) {
    const using = f.useClientCard !== false;
    parts.push(el("span", { class: "pill " + (using ? "ok" : ""), "data-i18n": using ? "extra.card_client" : "extra.card_folder",
      text: using ? ("Client card" + (f.clientCardMasked ? ": " + f.clientCardMasked : "")) : "Folder card.ini",
      title: f.clientCardMasked || "" }));
    // [2026-12-02 item 28] a leftover card.ini is not used: one plain line, no switch to it (only a way back if an
    // earlier build switched this cab to its folder card)
    if (using && f.hasCard) parts.push(" ", el("span", { class: "muted", text: "This cab uses its own card on this Client. The card file left in this folder isn't used." }));
    if (!using) parts.push(" ", el("button", { type: "button", class: "ghost", "data-i18n": "extra.card_use_client", text: "Use the Client card",
      title: window.t ? window.t("extra.card_use_help") : "The folder's card.ini is never changed. You can switch back at any time.",
      onclick: ev => { ev.stopPropagation(); setClientCard(fid(f), f.name, true, ev.target); } }));
    if (f.offerCopyStats) {
      const copy = el("button", { type: "button", class: "ghost", "data-i18n": "extra.card_copy_stats", text: "Copy local progress",
        onclick: ev => { ev.stopPropagation(); copyFolderStats(fid(f), f.name, ev.target, f.cardKind === "knownDefault"); } });
      parts.push(" ", copy);
    }
  } else if (f.hasCard) {
    parts.push(el("span", { class: "pill ok", "data-i18n": "app.has_card", text: "Has card" }));
  } else {
    parts.push(el("span", { class: "muted", "data-i18n": "common.no_card_ini", text: "No card.ini" }));
  }
  if (f.cardKind === "knownDefault")
    parts.push(" ", el("span", { class: "pill warn", "data-i18n": "extra.card_default", text: "Default card", title: f.cardReason || "" }));
  else if (f.cardKind === "invalid")
    parts.push(" ", el("span", { class: "pill warn", "data-i18n": "extra.card_invalid", text: "Invalid card", title: f.cardReason || "" }));
  return el("span", {}, ...parts);
}
async function setClientCard(id, name, on, btn) {
  await busy(btn, async () => {
    const r = await api("/api/op/games/client-card", { name: id || name, useClientCard: on ? "1" : "0" });
    banner(r.useClientCard ? (window.t ? window.t("extra.card_use_client") : "Use the Client card") : (window.t ? window.t("extra.card_use_folder") : "Use the folder card.ini"), r.ok === false ? "bad" : "ok");
    if (window.exvs2RefreshFolders) await window.exvs2RefreshFolders();
  });
}
async function copyFolderStats(id, name, btn, warnDefault) {
  const key = warnDefault ? "extra.card_copy_stats_default_warn" : "extra.card_copy_stats_confirm";
  const fallback = warnDefault
    ? "This folder card looks like a shared default. Copy only if you are sure this progress is yours. The folder card and its public leaderboard row are left as they are. Continue?"
    : "Copy this Client's local name and progress onto the Client card. The folder card and its public leaderboard row are left as they are. Continue?";
  if (!confirm(window.t ? window.t(key) : fallback)) return;
  await busy(btn, async () => {
    const r = await api("/api/op/games/copy-card-stats", { name: id || name });
    banner(r.message || "Done.", r.ok === false ? "bad" : "ok");
    if (window.exvs2RefreshFolders) await window.exvs2RefreshFolders();
  });
}

// [2026-11-24] A running cab that is in a match with no card loaded (Class and Mix Match greyed out, e.g. after a
// test-menu reset and the "resume interrupted time rental" screen). Hook 1.3.0-dev16 with Trace on reports the card
// state; with an older hook nothing is known and nothing is shown. Red card under the banner, same look as the
// tables warning; redrawn only when the list changes, removed when it empties.
function drawNoCard(cabs) {
  let box = document.getElementById("nocard-warning");
  if (!cabs.length) { box?.remove(); return; }
  if (!box) {
    box = el("section", { id: "nocard-warning", class: "card tables-import tables-warn nocard-warn", role: "alert", "data-nodirty": "" });   // no style="": the CSP drops it
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  }
  const sig = JSON.stringify(cabs.map(c => [c.id, c.name]));
  if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  box.replaceChildren(
    el("h2", { text: "Playing without a card" }),
    el("p", { text: "These cabs are in a match with no card loaded, so Class and Mix Match are grayed out:" }),
    el("ul", {}, cabs.map(c => el("li", { translate: "no", text: c.name }))),
    el("p", { text: "Touch the card at the attract screen before pressing Start. If online stays grayed out after a test-menu reset, restart that cab, or turn on Clear rental on test reset in the hook settings." }));
}
async function noCardWatch() {
  const once = async () => {
    try {
      const r = await api("/api/op/nocard");
      drawNoCard(r.cabs || []);
      drawPilotClaim(r.pilotClaim || null);
    } catch { }
  };
  await once();
  pollVisible(once, 3000);
}
function drawPilotClaim(claim) {
  let box = document.getElementById("pilot-claim-warning");
  if (!claim || !claim.message) { box?.remove(); return; }
  if (!box) {
    box = el("section", { id: "pilot-claim-warning", class: "card tables-import tables-warn nocard-warn", role: "alert", "data-nodirty": "" });
    const bannerEl = document.getElementById("banner");
    (bannerEl?.parentElement || document.querySelector("main") || document.body).insertBefore(box, bannerEl ? bannerEl.nextSibling : null);
  }
  const sig = JSON.stringify([claim.holder || "", claim.message]);
  if (box.dataset.sig === sig) return;
  box.dataset.sig = sig;
  const titleKey = "extra.pilot_claim_title";
  const bodyKey = claim.holder === "legacy" ? "extra.pilot_claim_legacy" : "extra.pilot_claim_other";
  box.replaceChildren(
    el("h2", { "data-i18n": titleKey, text: "This card is already claimed" }),
    el("p", { "data-i18n": bodyKey, text: claim.message }),
    el("p", { class: "hint", "data-i18n": "extra.shared_card_help", text: "A popular launcher's unused defaults, or a copied game folder, can give many people the same card. The first one to play claims that player on the matchmaker. A unique card avoids that; it does not take over the existing public board row." }));
}

// [2026-11-21 current room] When one of this Client's cabs goes from no live room to a live room, open the Current
// room page once. The setting (Settings and the Current room page, on by default) can turn this off. Mid-edit shows a
// toast with Open instead of leaving the page. The first successful poll only remembers rooms already in progress, so
// opening the UI mid-match doesn't jump. A failed poll is retried and does not count as the first look.
const ROOMS_SEEN = "exvs2.roomsSeen";
function roomsSeen() { try { const a = JSON.parse(localStorage.getItem(ROOMS_SEEN) || "[]"); return Array.isArray(a) ? a.filter(x => typeof x === "string") : []; } catch { return []; } }
function markRoomSeen(key) { const a = roomsSeen().filter(x => x !== key); a.push(key); try { localStorage.setItem(ROOMS_SEEN, JSON.stringify(a.slice(-60))); } catch { } }
function roomToast(text) {
  $("#roomtoast")?.remove();
  const t = el("div", { id: "roomtoast", class: "banner roomtoast", role: "status" },
    el("span", { text: text + " " }), el("a", { href: "/room", text: "Open" }),
    el("button", { type: "button", class: "linkish", "aria-label": "Close", text: "×", onclick: () => t.remove() }));
  document.body.append(t);
  setTimeout(() => t.remove(), 20000);
}
function roomAutoOpenLoop() {
  if (document.body.dataset.page === "setup") return;
  let primed = false;
  const tick = async () => {
    if (!status || !(status.operatorAccess || status.signedInCard)) return;
    let r;
    try { r = await api("/api/room/current?lite=1"); } catch { return; } // keep un-primed so a later success is still the baseline
    const live = (r.rooms || []).filter(x => x && x.state === "live" && x.key);
    const seen = new Set(roomsSeen());
    const fresh = live.filter(x => !seen.has(x.key));
    if (!primed) {
      for (const x of live) markRoomSeen(x.key);
      primed = true;
      return;
    }
    if (!fresh.length) return;
    for (const x of fresh) markRoomSeen(x.key);
    if (!r.autoOpen || document.body.dataset.page === "room") return;
    // [2026-11-22] An open Current room tab reloads itself and asks for focus (server push), so this tab stays put.
    try { const t = await api("/api/tabs"); if (t && t.room > 0) return; } catch { }
    if (midEdit()) roomToast("A cab here joined a match.");
    else location.href = "/room";
  };
  tick(); setInterval(tick, 5000);
}

// [2026-11-20 post-match summary] The game's own network numbers for one match (MatchNet on the server): per player
// input delay and stalls (only cabs at this Client report them), per link rtt / max rtt / loss. Shared by the Current
// room page and the card's match history.
// [2026-11-20 battle stats] The players' battle numbers from the same saved results (PlayResultGroup). A column shows only
// when some player in this match has a non-zero value for it. "saved" players have their whole result here; "seen"
// players (results saved on another Client) only have what the cabs here listed about them.
// [2026-11-22] The game's burst_type: 0 Extend, 1 Fighting, 2 Shooting (IB has F / S / E; the old "Covering" name was
// a previous game's burst 0). Same numbers as the card editor's burst chips and the matchmaker's own web UI.
const BURST_NAMES = { 0: "Extend", 1: "Fighting", 2: "Shooting" };
const burstName = b => b == null || b === "" ? "\u2014" : (BURST_NAMES[b] || "Burst " + b);
window.exvs2BurstName = burstName;
// [2026-11-22] Class ids 1-4 by the game's own names (they stay in Latin letters in every language), as on the
// matchmaker's leaderboards. Unknown ids show the number.
const CLASS_TIERS = { 1: "Pilot", 2: "Valiant", 3: "Ace", 4: "Extreme" };
window.exvs2ClassName = id => CLASS_TIERS[id] || (id ? String(id) : "\u2014");
// Suit names from the old server's MobileSuits.json (Settings > Image source folder) for the "MS #id" the server falls
// back to when playerlist-labels.json has no name. Loaded once; missing = names stay "MS #id".
let suitNamesP = null, suitNames = null, suitPilots = null, suitCosts = null;
function loadSuitNames() {
  // [2026-12-06 room data] plus /api/suit-names: names this Client learned from its servers and other players, so every
  // suit id has a name even with no image folder (pictures still need the image folder)
  if (!suitNamesP) suitNamesP = Promise.all([
    fetch("/api/catalog/MobileSuits.json", { credentials: "same-origin" }).then(r => r.ok ? r.json() : []).catch(() => []),
    fetch("/api/suit-names", { credentials: "same-origin" }).then(r => r.ok ? r.json() : {}).catch(() => ({})),
  ]).then(([rows, extra]) => {
      suitNames = new Map();
      suitPilots = new Map();
      suitCosts = new Map();
      for (const r of (Array.isArray(rows) ? rows : [])) {
        const id = Number(r.Id ?? r.ID ?? 0);
        if (!Number.isFinite(id) || id <= 0) continue;
        if (r.Value != null && String(r.Value) !== "") suitNames.set(id, String(r.Value));
        if (r.Pilot != null && String(r.Pilot) !== "" && String(r.Pilot) !== "-") suitPilots.set(id, String(r.Pilot));
        const cost = Number(r.Cost);
        if (Number.isFinite(cost) && cost > 0) suitCosts.set(id, cost);
      }
      for (const [k, v] of Object.entries(extra?.suits || {})) {
        const id = Number(k);
        if (Number.isFinite(id) && id > 0 && v && !suitNames.has(id)) suitNames.set(id, String(v));
      }
      return suitNames;
    });
  return suitNamesP;
}
window.exvs2LoadSuitNames = loadSuitNames;
// [2026-12-08 profile] a suit's cost (1500 to 3000) from the data catalog, or undefined when the Client doesn't have it
window.exvs2SuitCost = id => suitCosts?.get(Number(id));
window.exvs2SuitLabel = p => suitLabel(p);
function suitDisplay(id, name) {
  const n = Number(id);
  const fromId = Number.isFinite(n) && n > 0 ? suitNames?.get(n) : null;
  if (fromId) return fromId;
  const raw = name == null ? "" : String(name);
  if (raw && !/^MS #\d+$/.test(raw)) return raw;
  const m = raw.match(/^MS #(\d+)$/);
  if (m) { const fromName = suitNames?.get(+m[1]); if (fromName) return fromName; }
  if (raw) return raw;
  return Number.isFinite(n) && n > 0 ? "MS #" + n : "—";
}
const suitLabel = p => suitDisplay(p && p.suitId, (p && (p.suitName || p.name)) || "");
window.exvs2SuitDisplay = suitDisplay;
function suitPilotName(id) {
  const n = Number(id);
  return Number.isFinite(n) && n > 0 ? (suitPilots?.get(n) || "") : "";
}
// Pictures from the operator image folder (same /api/img paths as the Gauge UI picker). A dashed name tile is shown when the file is missing, the id is unknown, or a suit has no pilot.
// [2026-11-22] Current room polls every 1–3 s. Replacing an <img> (or setting src to a missing fallback) re-fires onerror and flickers the no-pilot tile. Update in place only when the src actually changes, and never point a failed image at another URL.
function gamePicPath(kind, id) {
  const n = Number(id);
  if (!Number.isFinite(n) || n <= 0) return "";
  return "/api/img/" + (kind === "pilot" ? ("pilots/" + n + "_0.webp") : ("mobile_suits/" + n + ".webp"));
}
// suitPilots not yet loaded: try the file. Once loaded, a missing Pilot name means no portrait (don't 404 on every poll).
function hasPilotPortrait(id) {
  const n = Number(id);
  if (!Number.isFinite(n) || n <= 0) return false;
  if (!suitPilots) return true;                 // catalog not loaded yet: try the file
  if (suitPilots.has(n)) return true;
  if (suitNames && suitNames.has(n)) return false; // known suit with no Pilot name: no portrait, skip the 404
  return true;                                  // unknown id (or the catalog failed to load): try the file
}
function picPlaceholder(wrap, alt) {
  let ph = wrap.querySelector(".ms-pic-ph");
  if (!ph) { ph = el("span", { class: "ms-pic-ph" }); wrap.append(ph); }
  ph.textContent = alt || "—";
  return ph;
}
function bindPicError(img, wrap) {
  if (img.dataset.boundErr === "1") return;
  img.dataset.boundErr = "1";
  img.addEventListener("error", () => {
    if (img.dataset.failed === "1") return;
    img.dataset.failed = "1";
    img.hidden = true;   // leave src as-is: clearing it, or pointing it at a missing fallback, re-fires error
    picPlaceholder(wrap, img.alt);
  });
}
// Set or clear an existing picture node without replacing it. Same src + already-failed: leave the placeholder.
function setPicSrc(img, wrap, path, alt) {
  if (alt != null) { img.alt = alt; wrap.title = alt; }
  const cur = img.getAttribute("src") || "";
  if (!path) {
    img.hidden = true;
    picPlaceholder(wrap, alt);
    return false;
  }
  if (cur === path) {
    if (img.dataset.failed === "1") { img.hidden = true; picPlaceholder(wrap, alt); }
    return false;
  }
  img.dataset.failed = "";
  img.hidden = false;
  wrap.querySelector(".ms-pic-ph")?.remove();
  bindPicError(img, wrap);
  img.setAttribute("src", path);
  return true;
}
function updateGamePic(wrap, kind, id, alt) {
  if (!wrap) return gamePic(kind, id, alt);
  const path = gamePicPath(kind, id);
  wrap.className = "ms-pic ms-pic-" + (kind === "pilot" ? "pilot" : "suit");
  if (alt != null) wrap.title = alt || "";
  wrap.dataset.kind = kind;
  wrap.dataset.id = path ? String(Number(id)) : "";
  let img = wrap.querySelector("img");
  if (!path) {
    if (img) { img.hidden = true; }
    picPlaceholder(wrap, alt);
    return wrap;
  }
  if (!img) {
    img = el("img", { alt: alt || "", loading: "lazy", decoding: "async" });
    wrap.prepend(img);
  }
  setPicSrc(img, wrap, path, alt);
  return wrap;
}
function gamePic(kind, id, alt) {
  const wrap = el("span", { class: "ms-pic ms-pic-" + (kind === "pilot" ? "pilot" : "suit"), title: alt || "" });
  wrap.dataset.kind = kind;
  updateGamePic(wrap, kind, id, alt);
  return wrap;
}
function updateSuitPics(box, id, name, opts) {
  opts = opts || {};
  const n = Number(id);
  const label = suitDisplay(id, name);
  const pilot = suitPilotName(id);
  const showPilot = hasPilotPortrait(id);
  if (!box) return suitPics(id, name, opts);
  box.className = "ms-pair" + (opts.fav ? " fav" : "") + (opts.compact ? " compact" : "");
  box.title = opts.title || (pilot ? (label + " / " + pilot) : label);
  let suitEl = box.querySelector(".ms-pic-suit"), pilotEl = box.querySelector(".ms-pic-pilot");
  if (!suitEl) { suitEl = gamePic("suit", n, label); box.prepend(suitEl); } else updateGamePic(suitEl, "suit", n, label);
  if (!pilotEl) { pilotEl = gamePic("pilot", showPilot ? n : 0, pilot); suitEl.after(pilotEl); } else updateGamePic(pilotEl, "pilot", showPilot ? n : 0, pilot);
  const nameEl = box.querySelector(".ms-pair-name");
  if (opts.showName !== false) {
    const text = (opts.fav ? "Fav: " : "") + (label || "—");
    if (nameEl) { nameEl.textContent = text; nameEl.className = "ms-pair-name" + (opts.fav ? " muted" : ""); }
    else box.append(el("span", { class: "ms-pair-name" + (opts.fav ? " muted" : ""), text }));
  } else if (nameEl) nameEl.remove();
  return box;
}
function suitPics(id, name, opts) {
  opts = opts || {};
  const n = Number(id);
  const label = suitDisplay(id, name);
  const pilot = suitPilotName(id);
  const box = el("div", { class: "ms-pair" + (opts.fav ? " fav" : "") + (opts.compact ? " compact" : ""), title: opts.title || (pilot ? (label + " / " + pilot) : label) });
  box.append(gamePic("suit", n, label), gamePic("pilot", hasPilotPortrait(n) ? n : 0, pilot));
  if (opts.showName !== false) box.append(el("span", { class: "ms-pair-name" + (opts.fav ? " muted" : ""), text: (opts.fav ? "Fav: " : "") + (label || "—") }));
  if (opts.extra) box.append(opts.extra);
  return box;
}
// [2026-11-24] Battle stages for Replays and Match history. The id is the game's own stage id (replay header,
// SaveVsmResult / SaveVsmOnResult / SaveVsmToResult stage_id). Ids and Japanese names match the game data's
// Stages.json on the operator's PC; the English names below are the series' official English names and the other
// languages come from the i18n tables (en.json "stage.name.<id>", machine translated like the rest). An id the table
// doesn't know uses the name from Stages.json in the image source folder (Japanese, loaded at runtime), then "Stage #id".
// Pictures: images/stages/mini/<id>.webp from the same image folder as suit pictures (never shipped with the Client);
// a dashed tile with the name shows when the file isn't there.
const STAGE_NAMES = {
  1: "Side 7", 5: "African Desert", 8: "Newtype Laboratory", 15: "REBIRTH", 23: "Torrington Base", 24: "New Hong Kong",
  25: "Gigafloat", 27: "Lantau Island", 31: "Abandoned Colony (Near Earth)", 33: "Minsry", 34: "Armory One",
  64: "Capital Territory", 67: "Agricultural Plant", 68: "Axis", 69: "Hill Country", 71: "Academic City Metis", 72: "Guiana Highlands",
};
let stageNamesP = null, stageCatalog = null;
function loadStageNames() {
  if (!stageNamesP) stageNamesP = fetch("/api/catalog/Stages.json", { credentials: "same-origin" }).then(r => r.ok ? r.json() : []).catch(() => [])
    .then(rows => {
      stageCatalog = new Map();
      for (const r of (Array.isArray(rows) ? rows : [])) {
        const id = Number(r.Id ?? r.ID ?? -1);
        if (Number.isFinite(id) && id > 0 && r.Value != null && String(r.Value) !== "" && String(r.Value) !== "None") stageCatalog.set(id, String(r.Value));
      }
      return stageCatalog;
    });
  return stageNamesP;
}
const stageKnown = id => { const n = Number(id); return Number.isFinite(n) && n > 0 && n < 255; };
// { text, key, fromGame }: key is the i18n key when the name is in the table (so i18n.js translates it)
function stageInfo(id) {
  const n = Number(id);
  if (!stageKnown(n)) return null;
  if (STAGE_NAMES[n]) return { id: n, text: STAGE_NAMES[n], key: "stage.name." + n };
  const g = stageCatalog?.get(n);
  if (g) return { id: n, text: g, fromGame: true };
  return { id: n, text: "Stage #" + n };
}
const stageName = id => stageInfo(id)?.text || "";
// Picture + name chip. opts.size: "sm" (match card header) or "lg" (opened replay).
function stageChip(id, opts) {
  opts = opts || {};
  const s = stageInfo(id);
  if (!s) return null;
  const nameEl = el("span", { class: "stage-name", text: s.text, "data-i18n": s.key || null, "data-no-i18n": s.fromGame ? "" : null });
  const wrap = el("span", { class: "stage-pic", title: s.text });
  const img = el("img", { alt: s.text, loading: "lazy", decoding: "async" });
  wrap.append(img);
  setPicSrc(img, wrap, "/api/img/stages/mini/" + s.id + ".webp", s.text);
  // opts.mid: stacked (picture over name) for the middle of a match, between the two teams.
  // opts.banner: the in-game VS loading screen look (framed wide picture, name caption under it inside the frame).
  const chip = el("span", { class: "stage-chip" + (opts.size === "lg" ? " lg" : "") + (opts.mid ? " mid" : "") + (opts.banner ? " banner" : ""), "data-stage": String(s.id) }, wrap, nameEl);
  // a name that only the game data has: fill it in once Stages.json is loaded
  if (!STAGE_NAMES[s.id] && !stageCatalog) loadStageNames().then(() => {
    const t = stageInfo(s.id); if (!t || t.text === s.text) return;
    nameEl.textContent = t.text; if (t.fromGame) nameEl.setAttribute("data-no-i18n", "");
    img.alt = t.text; wrap.title = t.text;
  });
  return chip;
}
window.exvs2StageName = stageName;
window.exvs2StageInfo = stageInfo;
window.exvs2StageChip = stageChip;
window.exvs2LoadStageNames = loadStageNames;
window.exvs2GamePic = gamePic;
window.exvs2SuitPics = suitPics;
window.exvs2UpdateGamePic = updateGamePic;
window.exvs2UpdateSuitPics = updateSuitPics;
window.exvs2GamePicPath = gamePicPath;
window.exvs2SetPicSrc = setPicSrc;
window.exvs2HasPilotPortrait = hasPilotPortrait;
window.exvs2SuitPilotName = suitPilotName;
// [2026-12-06 room data] "shared" = the player's own result, sent by their own Client through the matchmaker: as full as "saved"
const fullBattle = p => p.battle && (p.battle.source === "saved" || p.battle.source === "shared");
function battleView(s) {
  const ps = (s.players || []).filter(p => p.battle);
  if (!ps.length) return null;
  const b = p => p.battle;
  const signed = v => (v > 0 ? "+" : "") + v;
  const cols = [
    { h: "Result", always: true, v: p => b(p).win == null ? "—" : b(p).win ? "Win" : "Loss", cls: p => b(p).win == null ? "" : b(p).win ? "ok" : "bad" },
    { h: "Suit", always: true, v: p => suitPics(p.suitId, p.suitName, { compact: true }) },
    { h: "Burst", always: true, v: p => burstName(b(p).burstType) },
    { h: "Score", k: "score" }, { h: "Rank", k: "rank", v: p => b(p).rank ? "#" + b(p).rank : "—" },
    { h: "Kills", k: "kills", title: "Foes this player shot down (from their own result)." },
    { h: "Shot down", any: p => b(p).shotDown || b(p).shotDownByHere, v: p => b(p).shotDown != null ? String(b(p).shotDown) : b(p).shotDownByHere != null ? `${b(p).shotDownByHere} by players here` : "—",
      title: "Times this player was shot down. For players saved on another Client: only the shoot-downs by players at this Client." },
    { h: "Damage dealt", k: "givenDamage" }, { h: "Damage taken", k: "takenDamage" },
    { h: "Best combo", k: "bestCombo", title: "The game's combo_given_damage: damage of their biggest combo." },
    { h: "Overheats", k: "overheats" },
    { h: "Overlimit", any: p => b(p).overlimit, v: p => !fullBattle(p) ? "—" : b(p).overlimit ? "Yes" : "No" },
    { h: "EX bursts", k: "burstUses" },
    { h: "One-on-one", any: p => b(p).oneOnOne, v: p => !fullBattle(p) ? "—" : b(p).oneOnOne ? "Yes" : "No" },
    { h: "Rating", any: p => b(p).rateAfter, v: p => b(p).rateAfter == null ? "—" : el("span", { class: "ratechg" }, el("span", { class: "rate-line", text: `${b(p).rateBefore} → ${b(p).rateAfter}` }), " ", el("span", { class: "rate-delta", text: `(${signed(b(p).rateChange)})` })), cls: () => "rating" },
    { h: "Badge pts", k: "badgePoints", v: p => b(p).badgePoints == null ? "—" : signed(b(p).badgePoints) },
    { h: "Win streak", k: "winStreak" },
    { h: "Notes", any: p => (b(p).feats || []).length, v: p => (b(p).feats || []).join(", ") || "", cls: () => "notes" },
  ].map(c => ({ ...c, any: c.any || (c.k ? (p => b(p)[c.k]) : null), v: c.v || (p => b(p)[c.k] == null ? "—" : String(b(p)[c.k])) }))
    .filter(c => c.always || ps.some(p => c.any(p)));
  const head = el("tr", {}, [el("th", { text: "Player" }), ...cols.map(c => el("th", { text: c.h, title: c.title || "" }))]);
  const rows = ps.map(p => el("tr", { class: p.you ? "me" : "" },
    el("td", {}, el("span", { "data-name": p.hidden ? null : p.name, "data-profile": p.hidden || p.cpu ? null : p.name, "data-ppilot": !p.hidden && !p.cpu && /^[1-9][0-9]{0,9}$/.test(String(p.pilotId || "")) ? String(p.pilotId) : null, text: p.name + (p.you ? " (you)" : "") }),
      p.battle.source === "saved" ? (p.here ? el("span", { class: "pill", title: "This player's own result is saved at this Client", text: "here" }) : null)
        : p.battle.source === "shared" ? el("span", { class: "pill", title: "Sent by this player's own Client.", text: "shared" })
        : el("span", { class: "pill warn", title: "This player's result is saved on another Client. Only what the cabs here saw about them is shown.", text: p.cpu ? "CPU" : "other Client" })),
    ...cols.map(c => {
      const v = c.v(p);
      const td = el("td", { class: c.cls ? c.cls(p) : "" });
      if (v instanceof Node) td.append(v); else td.textContent = v == null ? "—" : String(v);
      return td;
    })));
  // [2026-11-22] The dialog is wide enough for every column at 1080p/1440p; the scroll box is only a narrow-window fallback.
  const box = el("div", { class: "battlesum" }, el("div", { class: "scrollx" }, el("table", { class: "tbl" }, el("thead", {}, head), el("tbody", {}, rows))));
  const extra = [];
  if (s.elapsedSeconds) extra.push(`Match length ${Math.floor(s.elapsedSeconds / 60)}:${String(s.elapsedSeconds % 60).padStart(2, "0")}.`);
  if (ps.some(p => !fullBattle(p) && !p.cpu)) extra.push("Players marked \u201cother Client\u201d have their result saved on another Client, so this one only knows their suit, burst, win/loss and the shoot-downs by players here. Their full result shows when their Client is up to date.");
  if (extra.length) box.append(el("p", { class: "hint", text: extra.join(" ") }));
  return box;
}
window.exvs2BattleSummary = battleView;

function netDelayLabel(n) {
  if (!n) return "\u2014";
  if (n.delayMin != null && n.delayMax != null) {
    const avg = n.delayAvg != null ? ", avg " + (Math.round(n.delayAvg * 10) / 10) : ", avg not recorded";
    const r = `${n.delayMin}\u2013${n.delayMax}f${avg}`;
    if (n.delaySource === "adaptive" || n.delayMin !== n.delayMax) return `Adaptive (${r})`;
    return `${n.delayMin}f${n.delaySource === "fixed" ? "" : " (reported)"}`;
  }
  // Old reports kept only the start and final delay: those prove change, not the full history or its average.
  if (n.startDelay > 0 && n.inputDelay > 0 && n.startDelay !== n.inputDelay) {
    return `Adaptive (observed ${Math.min(n.startDelay, n.inputDelay)}\u2013${Math.max(n.startDelay, n.inputDelay)}f, avg not recorded)`;
  }
  if (n.delaySource === "adaptive") {
    if (n.delayLabel?.startsWith("Adaptive")) return n.delayLabel;
    const reported = n.inputDelay > 0 ? `${n.inputDelay}f reported, ` : "";
    return `Adaptive (${reported}range and avg not recorded)`;
  }
  if (n.delaySource === "fixed") return n.delayLabel || (n.inputDelay != null ? `${n.inputDelay}f` : "\u2014");
  return n.inputDelay > 0 ? `${n.inputDelay}f (reported)` : (n.delayLabel || "\u2014");
}
window.exvs2DelayLabel = netDelayLabel;
function netSummaryView(s) {
  const box = el("div", { class: "netsum" });
  const bv = s && s.hasBattle ? battleView(s) : null;
  if (bv) box.append(el("h4", { text: "Battle" }), bv, el("h4", { text: "Network" }));
  if (!s || !s.hasNetwork) { box.append(el("p", { class: "muted", text: "No network data" })); return box; }
  const fx = v => v == null ? "—" : String(v);
  const pct = v => v == null ? "—" : (Math.round(v * 100) / 100) + "%";
  const names = Object.fromEntries((s.players || []).map(p => [p.key, p.name]));
  const team = t => t === "yours" ? "Your team" : t === "theirs" ? "Opponents" : "Not placed";
  const head = el("tr", {}, ["Player", "Team", "Suit", "Input delay", "Start delay", "Stalls", "Worst ping", "Ping spike", "Loss"].map(h => el("th", { text: h, "data-i18n": h === "Loss" ? "extra.packet_loss" : null })));
  const rows = (s.players || []).map(p => el("tr", { class: (p.you ? "me " : "") + ((p.worstMaxRtt ?? 0) >= 150 || (p.worstLossPercent ?? 0) > 0 || (p.net && (p.net.waitsUnrescued != null ? p.net.waitsUnrescued >= 10 : (p.net.stallFrames ?? 0) >= 60)) ? "laggy" : "") },
    el("td", {}, el("span", { "data-name": p.hidden ? null : p.name, "data-profile": p.hidden || p.cpu ? null : p.name, "data-ppilot": !p.hidden && !p.cpu && /^[1-9][0-9]{0,9}$/.test(String(p.pilotId || "")) ? String(p.pilotId) : null, text: p.name + (p.you ? " (you)" : "") }), p.here ? el("span", { class: "pill", title: "A cab at this Client", text: "here" }) : null),
    el("td", { text: p.cpu ? "CPU" : team(p.team) }),
    el("td", {}, suitPics(p.suitId, p.suitName, { compact: true })),
    el("td", { text: p.net ? netDelayLabel(p.net) : "—", title: p.net ? (p.net.delayLabel && p.net.inputDelay != null ? "Reported " + p.net.inputDelay + "f at save" : "") : (p.cpu ? "" : "Their Client didn't share their delay and stalls (older Clients don't).") }),
    el("td", { text: p.net ? p.net.startDelay + "f" : "—" }),
    el("td", { text: p.net ? `${p.net.stalls}× · ${p.net.stallFrames}f${p.net.waitsUnrescued != null ? ` · ${p.net.waitsUnrescued} not rescued` : ""}` : "—", title: p.net && p.net.waitsUnrescued != null ? `The game counts ${p.net.stalls}× · ${p.net.stallFrames}f, but the hook got ${p.net.waitsRescued ?? 0} of those waits in time (rescued). ${p.net.waitsUnrescued} real waits for another player's input.` : "" }),
    el("td", { text: p.worstRtt == null ? "—" : p.worstRtt + " ms" }),
    el("td", { text: p.worstMaxRtt == null ? "—" : p.worstMaxRtt + " ms" }),
    el("td", { text: pct(p.worstLossPercent) })));
  box.append(el("div", { class: "scrollx" }, el("table", { class: "tbl" }, el("thead", {}, head), el("tbody", {}, rows))));
  if ((s.flags || []).length) box.append(el("ul", { class: "netflags" }, s.flags.map(f => el("li", { text: f }))));
  else box.append(el("p", { class: "ok", text: "No ping spikes, packet loss or long stalls in this match." }));
  // [2026-12-13 lag waits] information, not a warning (e.g. different input delays per cab are by design)
  if ((s.info || []).length) box.append(el("ul", { class: "netinfo muted" }, s.info.map(f => el("li", { text: f }))));
  if ((s.links || []).length) {
    const d = el("details", {}, el("summary", { text: `Every link (${s.links.length}, as each cab measured it)` }),
      el("table", { class: "tbl" }, el("thead", {}, el("tr", {}, ["From", "To", "Ping", "Max ping", "Loss"].map(h => el("th", { text: h, "data-i18n": h === "Loss" ? "extra.packet_loss" : null })))),
        el("tbody", {}, s.links.map(l => el("tr", { class: l.maxRtt >= 150 || l.lossPercent > 0 ? "laggy" : "" },
          el("td", { text: names[l.from] || l.from }), el("td", { text: names[l.to] || l.to }),
          el("td", { text: l.rtt + " ms" }), el("td", { text: l.maxRtt + " ms" }), el("td", { text: pct(l.lossPercent) }))))));
    box.append(d);
  }
  box.append(el("p", { class: "hint", text: `From the game's own report at the end of the match (${s.reporters} cab${s.reporters === 1 ? "" : "s"} at this Client${s.sharedReports ? `, ${s.sharedReports} shared by other players' Clients` : ""}). Delay and stalls are in frames (60 per second); "stalls" are the times the game paused waiting for another cab.${(s.players || []).some(p => !p.cpu && !p.net) ? " Players whose Client didn't share their report have only the ping the cabs here measured." : ""}` }));
  return box;
}
window.exvs2NetSummary = netSummaryView;
async function openNetSummary(resultId, title) {
  const d = el("dialog", { class: "netdlg" });
  const body = el("div", {}, el("p", { class: "muted mo-loading", text: "Loading…" }));
  d.append(el("h3", { text: title || "Post-match summary" }), body, el("form", { method: "dialog", class: "row end" }, el("button", { text: "Close" })));
  d.addEventListener("close", () => d.remove());
  document.body.append(d); d.showModal();
  try { const [r] = await Promise.all([api(`/api/card/match/${encodeURIComponent(resultId)}/net`), loadSuitNames()]); body.replaceChildren(netSummaryView(r.summary)); }
  catch (e) { body.replaceChildren(el("p", { class: "bad", text: e.message })); }
}
window.exvs2OpenNetSummary = openNetSummary;

// [2026-11-19] item 34: the game folders' lmnfig.ini disagree on the LM IP. Never pick silently: list each folder's
// address and offer to set them all to one address on this PC (preview, backups, only while every cab is closed).
async function lmIpBanner() {
  const r = await api("/api/op/lm/ips");
  $("#lmipfix")?.remove();
  if (!r.disagree) return;
  const box = el("section", { id: "lmipfix", class: "banner warn" });
  const list = el("ul", {}, r.folders.map(f => el("li", { text: `${f.name}: ${f.lmIp || "(none)"}${f.lmIp && !f.onThisPc ? " (not an address on this PC)" : ""}` })));
  const pick = el("select", { id: "lmipchoice" });
  pick.setAttribute("aria-label", "LM IP for every folder");
  const pickWrap = fillIpPicker(pick, { choices: (r.locals || []).map(l => ({ value: l.ip, label: `${l.ip} (${l.adapter}${l.cabNetwork ? ", cabs' network" : ""}${l.virtual ? ", VPN/virtual" : ""}${l.usedBy ? " · " + l.usedBy : ""})` })), current: r.suggested || "" });
  const warn = el("p", { class: "fielderr", hidden: "" });
  const paintWarn = () => { const v = ipPickerValue(pick); const msg = ((r.locals || []).find(l => l.ip === v) || {}).warn || ""; warn.textContent = msg; warn.hidden = !msg; };
  pick.addEventListener("change", paintWarn);
  pickWrap.querySelector(".ipcustom")?.addEventListener("input", paintWarn);
  paintWarn();

  const out = el("div");
  const preview = el("button", { type: "button", text: "Preview" });
  const apply = el("button", { type: "button", text: "Set all", hidden: true });
  let ids = [];
  preview.addEventListener("click", () => busy(preview, async () => {
    if (!ipPickerCheck(pick)) return;
    const p = await api("/api/op/lm/unify/preview", { ip: ipPickerValue(pick) });
    ids = p.previews.map(x => x.id).filter(Boolean);
    out.replaceChildren(...p.previews.map(x => el("p", { class: "hint", text: `${x.name}: ` + (x.rows.map(row => `${row.file} ${row.setting} ${row.before} → ${row.after}`).join("; ") || x.notes.join(" ")) })));
    if (p.message) out.append(el("p", { text: p.message }));
    apply.hidden = !ids.length || !!p.message;
  }));
  apply.addEventListener("click", () => busy(apply, async () => {
    if (!ipPickerCheck(pick)) return;
    const ip = ipPickerValue(pick);
    const res = await api("/api/op/lm/unify/apply", { ip, previews: ids });
    banner(res.ok ? `Every folder now uses ${ip} as the LM IP (backups made; Undo per folder on Game folders). The stand-in LM is restarting on it.` : "Not every folder was saved: " + res.results.filter(x => !x.ok).map(x => x.message).join(" "), res.ok ? "" : "bad");
    if (res.ok) box.remove();
  }));
  box.append(el("b", { text: "The game folders don't agree on the LM IP (lmnfig.ini)." }), list,
    el("p", { text: `The stand-in LM is on ${r.lmBound || "no address yet"}. Cabs whose lmnfig.ini names another address won't find it.` + (r.cabsRunning.length ? ` Close the cabs first (${r.cabsRunning.join(", ")} running).` : "") }),
    el("div", { class: "row" }, pickWrap, preview, apply), warn, out);
  ($("#banner") || $("main")).after(box);
}

// [2026-11-22] The desktop Client reuses a live web UI tab (SSE on loopback only). Current room buttons always open a
// new tab; on a new game, open Current room tabs reload and request focus. This cannot force a browser to raise a tab:
// window.focus is best-effort, with a title flash and an already-permitted notification as fallbacks. Never ask for
// notification permission just because the Client button was pressed.
(() => {
  if (window.top !== window.self || !window.EventSource || !["127.0.0.1", "localhost", "[::1]", "::1"].includes(location.hostname)) return;
  let id = "", flash = null, originalTitle = document.title, markTimer = null;
  // [2026-11-22] Native raise: browsers ignore window.focus() from a background tab (Zen/Firefox and Chromium alike).
  // The tab puts a short one-time marker in its title for a few seconds; the Client (Windows) finds the browser window
  // whose title has it and raises that window. Only works while this is the active tab of its window (that's the only
  // tab whose title the window shows); otherwise the title flash below is all there is. The title is put back afterwards.
  const MARK_MS = 3500;
  const bare = t => String(t || "").replace(/^\u27e6EXVS2 [0-9a-f]{4,16}\u27e7 /, "").replace(/^• /, "");
  const markTitle = marker => {
    if (!/^[0-9a-f]{4,16}$/.test(marker || "")) return false;
    if (markTimer) clearInterval(markTimer);
    const tag = `\u27e6EXVS2 ${marker}\u27e7 `, until = Date.now() + MARK_MS;
    const put = () => { if (!document.title.startsWith(tag)) document.title = tag + bare(document.title); };
    put();
    // page code (settings tabs, i18n, card name) may set the title meanwhile: keep the marker on, then take it off
    markTimer = setInterval(() => { if (Date.now() < until) { put(); return; } clearInterval(markTimer); markTimer = null; document.title = bare(document.title); }, 150);
    return true;
  };
  const focusTab = marker => {
    try { window.focus(); } catch { }
    if (flash) clearInterval(flash);
    originalTitle = bare(document.title);
    const marked = markTitle(marker);
    let n = 0;
    const startFlash = () => {
      flash = setInterval(() => { document.title = (++n % 2 ? "• " : "") + originalTitle; if (n >= 16) { clearInterval(flash); flash = null; document.title = originalTitle; } }, 600);
    };
    // the marker has to stay put while the Client looks for it; flash afterwards (only matters if it wasn't raised)
    if (marked) setTimeout(() => { if (document.visibilityState !== "visible" || !document.hasFocus()) startFlash(); }, MARK_MS + 50);
    else startFlash();
    if (typeof Notification !== "undefined" && Notification.permission === "granted" && document.visibilityState !== "visible") {
      try {
        const notice = new Notification("EXVS2 Client", { body: originalTitle, tag: "exvs2-web-ui", silent: true });
        notice.onclick = () => { window.focus(); notice.close(); };
        setTimeout(() => notice.close(), 10000);
      } catch { }
    }
  };
  const post = (action, query = "") => id && fetch(`/api/tabs/${id}/${action}${query}`, { method: "POST", credentials: "same-origin", keepalive: true }).catch(() => {});
  const room = location.pathname === "/room";
  // [2026-12-02] The Client's own window is "shell", not a browser tab: otherwise its Open in browser button asked the
  // server to bring forward the newest web UI tab, which was this window itself, so the browser never opened.
  const channel = new EventSource("/api/tabs/events?kind=" + (room ? "room" : SHELL ? "shell" : "ui"));
  channel.addEventListener("hello", e => { try { id = JSON.parse(e.data).id; } catch { } });
  channel.addEventListener("focus", async e => {
    let msg; try { msg = JSON.parse(e.data); } catch { return; }
    // Marker first (so it's in the window title by the time the Client looks), then acknowledge, then navigate.
    // Only navigate this origin's own route, never a protocol-relative URL.
    const marker = typeof msg.marker === "string" ? msg.marker : "";
    markTitle(marker);
    await post("ack", "?nonce=" + encodeURIComponent(msg.nonce || ""));
    focusTab(marker);
    const p = msg.path;
    if (p && /^\/(?!\/)/.test(p) && !/[\\\r\n]/.test(p)) {
      const dest = new URL(p, location.origin);
      if (dest.origin === location.origin && dest.href !== location.href) {
        try { sessionStorage.setItem("exvs2.focus-after-nav", marker || "1"); } catch { }
        location.assign(dest.href);
      }
    }
  });
  channel.addEventListener("room", e => {
    if (!room) return;
    let marker = ""; try { marker = JSON.parse(e.data).marker || ""; } catch { }
    // the marker goes on the reloaded page (the Client keeps looking for a few seconds)
    try { sessionStorage.setItem("exvs2.focus-after-nav", marker || "1"); } catch { }
    location.reload();
  });
  document.addEventListener("visibilitychange", () => { if (document.visibilityState === "visible") post("active"); });
  window.addEventListener("focus", () => post("active"));
  window.addEventListener("pagehide", () => channel.close());
  try { const m = sessionStorage.getItem("exvs2.focus-after-nav"); if (m) { sessionStorage.removeItem("exvs2.focus-after-nav"); focusTab(m === "1" ? "" : m); } } catch { }
  // This applies to nav, toast, and other Current room links, including clicks from Current room itself.
  document.addEventListener("click", e => {
    const a = e.target.closest?.("a[href]"); if (!a) return;
    // [2026-12-01] Not inside the Client's own window: there Current room loads in the window like every other page.
    if (SHELL) { if (a.target === "_blank") { try { const u = new URL(a.href, location.href); if (u.origin === location.origin) a.removeAttribute("target"); } catch { } } return; }
    try { const u = new URL(a.href, location.href); if (u.origin === location.origin && u.pathname === "/room") { a.target = "_blank"; a.rel = "noopener"; } } catch { }
  }, true);
})();

// [2026-11-27 plan §6-§7] Settings → Security: where secrets are kept, the optional passphrase, and matchmaker signatures.
const SEC_BACKENDS = { dpapi: "Windows data protection (DPAPI)", ss: "Linux Secret Service (keyring)", kf: "Key file (secrets.key, only your user can read it)", plain: "Not encrypted" };
const SIG_STATES = { signed: "Signed", unsigned: "Unsigned", changed: "Key changed: answers refused", refused: "Refused", untrusted: "Not on the trust list", unknown: "Not seen yet" };
async function drawSecurity() {
  if (!$("#securitysec")) return;
  const s = await api("/api/op/secrets");
  $("#secbackend").textContent = "Stored with: " + (SEC_BACKENDS[s.backend] || s.label || s.backend);
  $("#secprobes").replaceChildren(...(s.probes || []).map(p => el("li", { text: p.ok ? `${SEC_BACKENDS[p.id] || p.id}: available` : `${SEC_BACKENDS[p.id] || p.id}: not used (${p.why})` })));
  $("#seclocked").hidden = $("#secunlockrow").hidden = !s.locked;
  $("#secpassbox").hidden = !s.keyFile;
  $("#secpasscur").hidden = !s.passphrase;
  $("#secpassstate").textContent = s.passphrase ? "The key file has a passphrase." : "The key file has no passphrase.";
  $("#secbackup").hidden = !s.backup;
  if (s.backup) $("#secbackup").textContent = `Your old unencrypted secret files were copied to data/${s.backup} (only your user can read it) before they were encrypted. Delete that folder yourself once everything works.`;
  const m = await api("/api/op/mmtrust");
  $("#mmsigmode").value = m.mode;
  const act = (label, action, body) => el("button", { type: "button", class: "ghost", text: label, onclick: e => busy(e.target, async () => { await api("/api/op/mmtrust/" + action, body); await drawSecurity(); }) });
  // One row per matchmaker: saved or advertised name, HTTPS address, HTTP mentioned only as secondary text. Trust / Forget key apply to both.
  const serverCell = x => {
    const title = x.name || x.origin;
    const also = x.httpOrigin ? (x.name ? `${x.origin} (also ${x.httpOrigin})` : `also ${x.httpOrigin}`) : (x.name ? x.origin : "");
    return el("td", {}, el("div", { text: title }), also ? el("div", { class: "muted", text: also }) : "");
  };
  $("#mmsigservers tbody").replaceChildren(...(m.servers || []).map(x => el("tr", {},
    serverCell(x), el("td", { class: "mono", text: x.serverId || "—" }),
    el("td", { text: (SIG_STATES[x.state] || x.state) + (x.newServerId ? " → " + x.newServerId : "") }),
    el("td", {}, ...(x.state === "changed" ? [act("Accept new key", "accept", { origin: x.origin })] : []),
      ...(x.pinned ? [act("Trust", "trust", { origin: x.origin, label: x.name || "", serverId: x.serverId || "" }), act("Forget key", "unpin", { origin: x.origin })] : [])))));
  if (!(m.servers || []).length) $("#mmsigservers tbody").replaceChildren(el("tr", {}, el("td", { colspan: 4, class: "muted", text: "No matchmaker answered with a signature yet." })));
  $("#mmtrusted").replaceChildren(...(m.trusted || []).map(x => {
    const named = x.label && x.label !== x.serverId;
    return el("li", {}, named ? el("span", { text: x.label + " " }) : "", el("span", { class: "mono", text: x.serverId }), " ", act("Remove", "untrust", { serverId: x.serverId }));
  }));
  if (!(m.trusted || []).length) $("#mmtrusted").replaceChildren(el("li", { class: "muted", text: "The trust list is empty." }));
}
if (document.getElementById("securitysec")) {
  $("#mmsigmode").addEventListener("change", e => busy(null, async () => { try { await api("/api/op/mmtrust/mode", { mode: e.target.value }); } finally { await drawSecurity(); } }));
  $("#mmtrustadd").addEventListener("click", e => busy(e.target, async () => { await api("/api/op/mmtrust/trust", { spki: $("#mmtrustkey").value.trim(), label: $("#mmtrustlabel").value.trim() }); $("#mmtrustkey").value = $("#mmtrustlabel").value = ""; banner("Added to the trust list."); await drawSecurity(); }));
  $("#secunlockbtn").addEventListener("click", e => busy(e.target, async () => { await api("/api/op/secrets/unlock", { passphrase: $("#secunlock").value }); $("#secunlock").value = ""; banner("Secrets unlocked."); await drawSecurity(); }));
  $("#secpassbtn").addEventListener("click", e => busy(e.target, async () => {
    const next = $("#secpassnew").value;
    if (!next && !confirm("Remove the passphrase? The key file is then usable by anyone who can read your user's files.")) return;
    await api("/api/op/secrets/passphrase", { current: $("#secpasscur").value, next });
    $("#secpasscur").value = $("#secpassnew").value = ""; banner(next ? "Passphrase saved." : "Passphrase removed."); await drawSecurity(); }));
}

// [2026-12-08 private rooms] One code prompt for locked (private) rooms, shared by the Open rooms tab and the Players page.
// The player types the room's code; the join goes through the same /api/card/rooms/join as the My rooms code join, so only the
// right code joins. When the prompt knows which listed room was clicked (roomId), the joined room must be that one: a code for
// a different room is refused and the player is taken out of it again. Errors show as one plain line inside the prompt.
window.exvs2PrivateRoomPrompt = (room, opts = {}) => {
  if (!status.signedInCard) { banner("Sign in with your card on My card to join a room.", "warn"); return; }
  document.getElementById("privroomdlg")?.remove();
  const name = room && room.name ? `"${room.name}"` : "this private room";
  const input = el("input", { id: "privroomcode", class: "roomcode-in", autocomplete: "off", spellcheck: "false", placeholder: "Room code",
    "aria-label": "Room code", maxlength: 13, autocapitalize: "characters" });
  const err = el("p", { class: "privroom-err", role: "alert", hidden: true });
  const join = el("button", { type: "submit", text: "Join" });
  const cancel = el("button", { type: "button", class: "ghost", text: "Cancel" });
  const form = el("form", { class: "privroom-form", novalidate: true },
    el("h2", {}, lockIcon(), ` Join ${name}`),
    el("p", { class: "hint", text: "This room is private. Type its code to join (six letters or digits; a dash is fine)." }),
    el("div", { class: "row" }, input, join), err,
    el("div", { class: "row privroom-foot" }, cancel));
  const dlg = el("dialog", { id: "privroomdlg", class: "privroomdlg" }, form);
  document.body.append(dlg);
  const showErr = m => { err.textContent = m; err.hidden = !m; };
  cancel.addEventListener("click", () => dlg.close());
  dlg.addEventListener("close", () => dlg.remove());
  form.addEventListener("submit", async e => {
    e.preventDefault();
    const code = input.value.trim();
    if (!code) { showErr("Type the room code."); input.focus(); return; }
    showErr(""); join.disabled = true;
    try {
      const r = await api("/api/card/rooms/join", { code });
      const got = r && r.room ? r.room.roomId : null;
      if (room && room.roomId && got && got !== room.roomId) {
        try { await api("/api/card/rooms/leave", { roomId: got }); } catch { }
        showErr(`That code is for a different room, not ${name}. Check the code and try again.`);
        input.select(); return;
      }
      dlg.close();
      banner(r && r.picked ? `Joined ${name} and picked it for your cab. Re-insert your card, then choose Custom Match.` : `Joined ${name}.`);
      if (opts.after) await opts.after();
    } catch (ex) {
      showErr(ex.code === "not_found" ? "That code doesn't match an open room today. Check the code and try again." : ex.message);
      input.select();
    } finally { join.disabled = false; }
  });
  dlg.showModal();
  input.focus();
};
const lockIcon = () => { const s = document.createElementNS("http://www.w3.org/2000/svg", "svg"); s.setAttribute("viewBox", "0 0 16 16"); s.setAttribute("class", "roomlock"); s.setAttribute("aria-hidden", "true");
  s.innerHTML = '<rect x="3" y="7" width="10" height="7" rx="1.5" fill="none" stroke="currentColor" stroke-width="1.6"/><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2" fill="none" stroke="currentColor" stroke-width="1.6"/>'; return s; };
