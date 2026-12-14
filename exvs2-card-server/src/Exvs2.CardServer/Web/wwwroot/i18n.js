"use strict";
// [2026-11-22] Web UI languages (en, ja, zh-Hant, zh-Hans, ko, es, pt). Loaded from theme.js in <head>, before the page's own
// scripts. String tables: /i18n/{locale}.json, key -> text, English is the source and the fallback.
// - Markup can name a key: data-i18n="key" (text), data-i18n-attr="placeholder:key title:key".
// - Everything else is translated by its English source text: text nodes and title / placeholder / aria-label / alt /
//   label attributes are looked up in en.json (exact text, then patterns with {0} {1}), including text the scripts add
//   later (MutationObserver), alert/confirm/prompt messages and the page title. So app.js and the pages need no
//   per-string edits, and other branches that change them still merge.
// - Not translated: anything inside [translate="no"] / [data-no-i18n], form values, and text that isn't in the tables
//   (player, suit and pilot names come from game data or the players and stay as they are).
// - Non-English tables are machine translated: the picker says so, a one-time banner links to where corrections go.
(function () {
  var KEY = "exvs2.lang", SRV = "exvs2.lang.server", SEEN = "exvs2.lang.mtSeen.";
  var LOCALES = [["en", "English"], ["ja", "日本語"], ["zh-Hant", "繁體中文"], ["zh-Hans", "简体中文"], ["ko", "한국어"], ["es", "Español"], ["pt", "Português"]];
  var REPORT = "https://github.com/ServerOmega/exvs2-card-server/issues/new";
  var ATTRS = ["title", "placeholder", "aria-label", "alt", "label"];
  var SKIP = { SCRIPT: 1, STYLE: 1, TEXTAREA: 1, CODE: 1, PRE: 1, KBD: 1, NOSCRIPT: 1 };
  var ver = (document.currentScript && document.currentScript.src.split("?")[1]) || "";
  // Its stylesheet, parser-inserted so it applies before the first paint (fonts, CJK line breaking, the notice).
  if (document.readyState === "loading" && !document.getElementById("i18n-css")) document.write('<link id="i18n-css" rel="stylesheet" href="/i18n.css' + (ver ? "?" + ver : "") + '">');
  function ls(k, v) { try { if (v === undefined) return localStorage.getItem(k); if (v === null) localStorage.removeItem(k); else localStorage.setItem(k, v); } catch (e) { } return null; }
  function known(l) { for (var i = 0; i < LOCALES.length; i++) if (LOCALES[i][0] === l) return l; return null; }
  function fromBrowser() {
    var list = navigator.languages && navigator.languages.length ? navigator.languages : [navigator.language || "en"];
    for (var i = 0; i < list.length; i++) {
      var l = String(list[i] || "").toLowerCase();
      if (l.indexOf("ja") === 0) return "ja";
      if (l.indexOf("ko") === 0) return "ko";
      if (/^es(?:[-_]|$)/.test(l)) return "es";   // es-419, es-ES, es-MX ...
      if (/^pt(?:[-_]|$)/.test(l)) return "pt";   // pt-BR, pt-PT ...
      if (l.indexOf("zh") === 0) return /hant|-tw|-hk|-mo/.test(l) ? "zh-Hant" : "zh-Hans";
      if (l.indexOf("en") === 0) return "en";
    }
    return "en";
  }
  function pick() { return known(ls(KEY)) || known(ls(SRV)) || fromBrowser(); }
  var loc = pick(), en = null, tbl = null, exact = null, pats = [], ready = false, orig = new WeakMap(), origAttr = new WeakMap(), applying = false;
  var root = document.documentElement;
  root.setAttribute("lang", loc);
  if (loc !== "en") root.classList.add("i18n-pending");
  var unhide = setTimeout(function () { root.classList.remove("i18n-pending"); }, 1500);
  var loading = null;   // started below, as soon as load() exists: the tables download while the page parses

  function norm(s) { return s.replace(/\s+/g, " ").trim(); }
  function esc(s) { return s.replace(/[.*+?^$()|[\]\\]/g, "\\$&"); }
  function index() {
    exact = new Map(); pats = [];
    for (var k in en) {
      var v = norm(en[k]); if (!v) continue;
      if (/\{\d+\}/.test(v)) {
        // A placeholder may be empty ("Team {0}{1}" shows as "Team 1"); patterns that are only placeholders are skipped.
        var order = [], lit = v.replace(/\{\d+\}/g, "").trim().length, re = "^" + esc(v).replace(/\\?\{(\d+)\\?\}/g, function (_, n) { order.push(+n); return "(.*?)"; }) + "$";
        if (lit < 2) continue;
        // "cab{1}" / "card{0} in": a placeholder glued to a word holds an English plural or verb ending ("s", "s are", " is").
        var suffix = {}; v.replace(/[A-Za-z]\{(\d+)\}/g, function (_, n) { suffix[n] = true; return _; });
        // Required literals (length >= 2) let us skip a regex when the string can't match. Without that, 768 patterns
        // that use (.*?) take several seconds on one long Settings hint and freeze the web UI while the language switches.
        var lits = v.split(/\{\d+\}/).filter(function (p) { return p.length >= 2; });
        try { pats.push({ re: new RegExp(re), key: k, order: order, lit: lit, suffix: suffix, lits: lits }); } catch (e) { }
      } else if (!exact.has(v)) exact.set(v, k);
    }
    pats.sort(function (a, b) { return b.lit - a.lit; });   // the most specific pattern wins
  }
  var PLURAL = /^(?:e?s)?(?: (?:is|are|was|were|has|have))?$/;
  function fill(s, args) { return s.replace(/\{(\d+)\}/g, function (m, n) { return args[+n] !== undefined ? args[+n] : m; }); }
  function text(k) { return (tbl && tbl[k] != null && tbl[k] !== "") ? tbl[k] : (en && en[k] != null ? en[k] : null); }
  // English source text -> this locale's text, or null when the text isn't in the tables.
  function tr(src, depth) {
    if (!exact) return null;
    var s = norm(src); if (!s) return null;
    var k = exact.get(s);
    if (k) return text(k);
    if (depth > 1 || s.length > 2000) return null;
    for (var i = 0; i < pats.length; i++) {
      var p = pats[i], miss = false;
      for (var li = 0; li < p.lits.length; li++) if (s.indexOf(p.lits[li]) < 0) { miss = true; break; }
      if (miss) continue;
      var m = p.re.exec(s); if (!m) continue;
      var args = [];
      for (var j = 0; j < p.order.length; j++) {
        var a = m[j + 1], n = p.order[j];
        if (p.suffix[n] && PLURAL.test(a)) { args[n] = ""; continue; }   // other languages don't inflect: drop it
        var t = tr(a, (depth || 0) + 1); args[n] = t != null ? t : a;
      }
      return fill(text(p.key), args);
    }
    // "First sentence. Second sentence." built from two strings: translate the parts.
    var parts = s.split(/(?<=[.!?…:])\s+(?=[A-Z(“"])/);
    if (parts.length > 1 && parts.length < 8) {
      var outp = [], any = false;
      for (var p = 0; p < parts.length; p++) { var tp = tr(parts[p], (depth || 0) + 1); if (tp != null) any = true; outp.push(tp != null ? tp : parts[p]); }
      if (any) return outp.join(loc === "ja" || loc.indexOf("zh") === 0 ? "" : " ");
    }
    // "3 / 16 cabs · 13 free seats · isolated": status lines joined with " · ".
    var dots = s.split(" · ");
    if (dots.length > 1 && dots.length < 10) {
      var outd = [], anyd = false;
      for (var q = 0; q < dots.length; q++) { var td = dots[q] ? tr(dots[q], (depth || 0) + 1) : null; if (td != null) anyd = true; outd.push(td != null ? td : dots[q]); }
      if (anyd) return outd.join(" · ");
    }
    return null;
  }
  function keep(src, out) { var lead = /^\s*/.exec(src)[0], tail = /\s*$/.exec(src)[0]; return lead + out + tail; }
  function skipped(n) {
    for (var e = n.nodeType === 1 ? n : n.parentElement; e; e = e.parentElement) {
      if (SKIP[e.tagName] || e.getAttribute("translate") === "no" || e.hasAttribute("data-no-i18n") || e.isContentEditable) return true;
      if (e.hasAttribute("data-i18n")) return n.nodeType !== 1 || n !== e ? true : false;
    }
    return false;
  }
  function doText(n) {
    var o = orig.get(n), cur = n.data;
    var src = o && cur === o.out ? o.src : cur;
    if (!/[A-Za-z]/.test(src)) return;
    var t = loc === "en" ? null : tr(src, 0);
    var out = t != null ? keep(src, t) : src;
    orig.set(n, { src: src, out: out });
    if (out !== cur) n.data = out;
  }
  function doAttrs(e) {
    var m = origAttr.get(e); if (!m) { m = {}; origAttr.set(e, m); }
    for (var i = 0; i < ATTRS.length; i++) {
      var a = ATTRS[i], cur = e.getAttribute(a); if (cur == null || !/[A-Za-z]/.test(cur)) continue;
      if (a === "label" && e.tagName !== "OPTION" && e.tagName !== "OPTGROUP" && e.tagName !== "TRACK") continue;
      var o = m[a], src = o && cur === o.out ? o.src : cur, t = loc === "en" ? null : tr(src, 0), out = t != null ? t : src;
      m[a] = { src: src, out: out };
      if (out !== cur) e.setAttribute(a, out);
    }
  }
  function doKeyed(e) {
    var k = e.getAttribute("data-i18n"); if (k) { var v = text(k); if (v != null && e.textContent !== v) e.textContent = v; }
    var ka = e.getAttribute("data-i18n-attr");
    if (ka) ka.split(/[\s,;]+/).forEach(function (pair) { var p = pair.split(":"); if (p.length === 2) { var v = text(p[1]); if (v != null) e.setAttribute(p[0], v); } });
  }
  function apply(node) {
    if (!ready) return;
    applying = true;
    try {
      if (node.nodeType === 3) { if (!skipped(node)) doText(node); return; }
      if (node.nodeType !== 1 && node.nodeType !== 9) return;
      var start = node.nodeType === 9 ? node.documentElement : node;
      if (start.nodeType === 1 && skipped(start) && !start.hasAttribute("data-i18n")) return;
      var w = document.createTreeWalker(start, 5, {
        acceptNode: function (n) {
          if (n.nodeType === 1) return (SKIP[n.tagName] || n.getAttribute("translate") === "no" || n.hasAttribute("data-no-i18n")) ? 2 : 1;
          return n.parentElement && n.parentElement.hasAttribute("data-i18n") ? 3 : 1;
        }
      });
      var n = start;
      do {
        if (n.nodeType === 1) { if (n.hasAttribute("data-i18n") || n.hasAttribute("data-i18n-attr")) doKeyed(n); doAttrs(n); }
        else doText(n);
      } while ((n = w.nextNode()));
      doTitle();
    } finally { applying = false; }
  }
  var titleSrc = null, titleOut = null;
  function doTitle() {
    var cur = document.title; if (!cur) return;
    var src = cur === titleOut ? titleSrc : cur, i = src.indexOf(" · ");
    var head = i < 0 ? src : src.slice(0, i), t = loc === "en" ? null : tr(head, 0);
    var out = t != null ? t + (i < 0 ? "" : src.slice(i)) : src;
    titleSrc = src; titleOut = out;
    if (out !== cur) document.title = out;
  }
  // alert / confirm / prompt messages come from the scripts (and the server's error text) in English.
  function trMsg(m) {
    if (loc === "en" || m == null) return m;
    var s = String(m), whole = tr(s, 0); if (whole != null) return whole;
    return s.split(/\n\n/).map(function (p) { var t = tr(p, 0); return t != null ? t : p; }).join("\n\n");
  }
  ["alert", "confirm", "prompt"].forEach(function (f) {
    var real = window[f]; if (!real) return;
    window[f] = function (msg) { var a = [].slice.call(arguments); a[0] = trMsg(msg); return real.apply(window, a); };
  });
  var mo = new MutationObserver(function (list) {
    if (applying || !ready) return;
    for (var i = 0; i < list.length; i++) {
      var r = list[i];
      if (r.type === "childList") { for (var j = 0; j < r.addedNodes.length; j++) apply(r.addedNodes[j]); }
      else if (r.type === "characterData") apply(r.target);
      else if (r.type === "attributes") { if (r.attributeName === "data-i18n" || r.attributeName === "data-i18n-attr") apply(r.target); else if (!skipped(r.target)) { applying = true; try { doAttrs(r.target); } finally { applying = false; } } }
    }
    if (document.title !== titleOut) { applying = true; try { doTitle(); } finally { applying = false; } }
  });
  function getJson(u) { return fetch(u, { credentials: "same-origin" }).then(function (r) { if (!r.ok) throw new Error(u + " " + r.status); return r.json(); }); }
  function load(l) {
    var q = ver ? "?" + ver : "";
    return Promise.all([en ? Promise.resolve(en) : getJson("/i18n/en.json" + q), l === "en" ? Promise.resolve({}) : getJson("/i18n/" + l + ".json" + q)])
      .then(function (r) { en = r[0]; if (!exact) index(); tbl = r[1]; });
  }
  loading = load(loc);
  function start() {
    loading.then(function () {
      ready = true;
      apply(document);
      mo.observe(document, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ATTRS.concat(["data-i18n", "data-i18n-attr"]) });
      new MutationObserver(function () { if (document.title !== titleOut) { applying = true; try { doTitle(); } finally { applying = false; } } })
        .observe(document.querySelector("title") || document.head, { childList: true, characterData: true, subtree: true });
      renderPickers(); notice();
    }).catch(function (e) { if (window.console) console.warn("i18n:", e); })
      .then(function () { clearTimeout(unhide); root.classList.remove("i18n-pending"); });
    // The Client's default language (Settings / Setup). Applied live when this browser hasn't picked its own.
    getJson("/api/i18n").then(function (j) {
      var srv = known(j && j.language) || "";
      if (srv !== (ls(SRV) || "")) ls(SRV, srv || null);
      if (!known(ls(KEY))) { var want = srv || fromBrowser(); if (want !== loc) setLocale(want, false); }
    }).catch(function () { });
  }
  // Switch the page language live (from the English source of every node). persist: save as this browser's pick.
  function setLocale(l, persist) {
    l = known(l) || (l === "" ? null : null);
    if (persist) ls(KEY, l || null);
    var want = l || pick();
    return load(want).then(function () {
      loc = want; root.setAttribute("lang", loc); apply(document); renderPickers(); notice(true);
      try { window.dispatchEvent(new CustomEvent("exvs2:language", { detail: { locale: loc } })); } catch (e) { }
    });
  }
  // ---- language pickers and the machine translation notice ----
  function el(tag, attrs, kids) {
    var e = document.createElement(tag);
    for (var k in attrs || {}) { if (k === "text") e.textContent = attrs[k]; else e.setAttribute(k, attrs[k]); }
    (kids || []).forEach(function (c) { if (c) e.append(c); });
    return e;
  }
  function reportUrl() {
    var name = LOCALES.filter(function (x) { return x[0] === loc; })[0];
    var title = "Translation correction (" + loc + "): " + (document.title.split(" · ")[0] || location.pathname);
    var body = "Language: " + (name ? name[1] : loc) + " (" + loc + ")\nPage: " + location.pathname + "\n\nWhat it says now:\n\nWhat it should say:\n";
    return REPORT + "?labels=translation&title=" + encodeURIComponent(title) + "&body=" + encodeURIComponent(body);
  }
  function options(sel, withAuto) {
    if (withAuto) sel.append(el("option", { value: "", "data-i18n": "i18n.auto" }));
    LOCALES.forEach(function (x) { sel.append(el("option", { value: x[0], lang: x[0], translate: "no", text: x[1] })); });
  }
  function mtNote(cls) {
    var p = el("p", { class: "i18n-mt-note " + (cls || "") }, [el("span", { "data-i18n": "i18n.mt.short" }), document.createTextNode(" "),
      el("a", { href: reportUrl(), target: "_blank", rel: "noopener noreferrer", "data-i18n": "i18n.mt.report", class: "i18n-report" })]);
    p.hidden = loc === "en";
    return p;
  }
  // <div data-i18n-picker="client"> (Settings, Setup step 1): the Client's default, saved on the server.
  // The top bar gets a small per-browser menu next to the theme menu.
  function renderPickers() {
    document.querySelectorAll("[data-i18n-picker]").forEach(function (box) {
      var sel = box.querySelector("select.i18n-pick");
      if (!sel) {
        var id = "langpick-" + (box.getAttribute("data-i18n-picker") || "client");
        sel = el("select", { id: id, class: "i18n-pick" }); options(sel, true);
        var row = el("label", { class: "i18n-row", for: id }, [el("span", { "data-i18n": "i18n.language" })]);
        box.replaceChildren(row, sel, el("p", { class: "hint", "data-i18n": box.getAttribute("data-i18n-hint") || "i18n.client_default_hint" }), mtNote(), el("p", { class: "muted i18n-msg", "aria-live": "polite" }));
        sel.addEventListener("change", function () {
          var v = sel.value, msg = box.querySelector(".i18n-msg");
          fetch("/api/op/language", { method: "POST", credentials: "same-origin", headers: { "Content-Type": "application/json", "X-Requested-With": "exvs2", "X-CSRF-Token": (document.cookie.match(/(?:^|;\s*)exvs2-csrf=([0-9a-f]+)/) || [])[1] || "" }, body: JSON.stringify({ language: v }) })
            .then(function (r) { if (!r.ok) throw new Error(String(r.status)); ls(SRV, v || null); ls(KEY, null); return setLocale(v || fromBrowser(), false); })
            .then(function () { msg.textContent = text("i18n.saved"); })
            .catch(function () { msg.textContent = text("i18n.save_failed"); });
        });
        apply(box);
      }
      sel.value = known(ls(SRV)) || "";
      var note = box.querySelector(".i18n-mt-note"); if (note) { note.hidden = loc === "en"; var a = note.querySelector("a"); if (a) a.href = reportUrl(); }
    });
    var top = document.querySelector("header.top");
    if (top) {
      var tp = document.getElementById("langtop");
      if (!tp) {
        tp = el("select", { id: "langtop", class: "themepick i18n-top", "data-i18n-attr": "aria-label:i18n.language title:i18n.language_this_browser" });
        options(tp, false);
        tp.addEventListener("change", function () { setLocale(tp.value, true); });
        var anchor = document.getElementById("themepick") || document.getElementById("who");
        if (anchor) anchor.after(tp); else top.append(tp);
        doKeyed(tp);
      }
      tp.value = loc;
    }
  }
  // First time a browser shows a non-English language: a dismissible banner (machine translated, report link).
  function notice(fromSwitch) {
    var old = document.getElementById("i18n-mt"); if (old) old.remove();
    if (loc === "en" || ls(SEEN + loc)) return;
    if (!document.body) return;
    var b = el("div", { id: "i18n-mt", class: "i18n-mt", role: "note" }, [
      el("span", { "data-i18n": "i18n.mt.banner" }), document.createTextNode(" "),
      el("a", { href: reportUrl(), target: "_blank", rel: "noopener noreferrer", "data-i18n": "i18n.mt.report" }),
      el("button", { type: "button", class: "ghost i18n-mt-x", "data-i18n": "i18n.mt.dismiss" })]);
    b.querySelector("button").addEventListener("click", function () { ls(SEEN + loc, "1"); b.remove(); });
    document.body.prepend(b);
    apply(b);
  }
  window.exvs2I18n = {
    locales: LOCALES.map(function (x) { return x[0]; }),
    get locale() { return loc; },
    t: function (k) { var v = text(k); return v == null ? k : fill(v, [].slice.call(arguments, 1)); },
    tr: function (s) { var v = loc === "en" ? null : tr(String(s), 0); return v == null ? String(s) : v; },
    setLocale: function (l) { return setLocale(l, true); },
    apply: function (n) { apply(n || document); },
    reportUrl: reportUrl,
  };
  window.t = window.t || window.exvs2I18n.t;
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start); else start();
})();
