"use strict";
// Small fake DOM for the My card / profile Node tests.
class Text { constructor(t) { this.nodeType = 3; this.textContent = String(t); this.children = []; this.parentNode = null; } }
class El {
  constructor(tag, ns) {
    this.nodeType = 1; this.tagName = String(tag).toUpperCase(); this.namespaceURI = ns || null;
    this.children = []; this.parentNode = null; this.attrs = {}; this.listeners = {}; this.dataset = {};
    this.style = { setProperty() {}, width: "" }; this.hidden = false; this._cls = new Set(); this.value = ""; this.checked = false;
    const self = this;
    this.classList = {
      add: (...c) => c.forEach(x => self._cls.add(x)), remove: (...c) => c.forEach(x => self._cls.delete(x)), contains: c => self._cls.has(c),
      toggle: (c, on) => { const want = on === undefined ? !self._cls.has(c) : !!on; want ? self._cls.add(c) : self._cls.delete(c); return want; },
    };
  }
  get firstChild() { return this.children[0]; }
  get className() { return [...this._cls].join(" "); }
  set className(v) { this._cls = new Set(String(v).split(/\s+/).filter(Boolean)); }
  get textContent() { return this.children.map(c => c.textContent).join(""); }
  set textContent(v) { this.children = []; if (v !== "" && v != null) this.append(String(v)); }
  setAttribute(k, v) { this.attrs[k] = String(v); if (k.startsWith("data-")) this.dataset[k.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase())] = String(v); if (k === "class") this.className = v; if (k === "hidden") this.hidden = true; }
  getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
  hasAttribute(k) { return k in this.attrs; }
  removeAttribute(k) { delete this.attrs[k]; if (k === "hidden") this.hidden = false; }
  toggleAttribute(k, on) { on ? this.setAttribute(k, "") : this.removeAttribute(k); }
  append(...kids) {
    if (String(this.tagName) === "HEAD") for (const k of kids) if (k && k.tagName === "SCRIPT") queueMicrotask(() => { k.dispatch("load"); k.onload?.(); }); for (const k of kids.flat(Infinity)) { if (k == null) continue; const n = k instanceof El || k instanceof Text ? k : new Text(k); if (n.parentNode) n.parentNode.children = n.parentNode.children.filter(c => c !== n); n.parentNode = this; this.children.push(n); } }
  replaceChildren(...kids) { this.children.forEach(c => c.parentNode = null); this.children = []; this.append(...kids); }
  remove() { if (this.parentNode) { this.parentNode.children = this.parentNode.children.filter(c => c !== this); this.parentNode = null; } }
  replaceWith(n) { if (!this.parentNode) return; const i = this.parentNode.children.indexOf(this); this.parentNode.children[i] = n; n.parentNode = this.parentNode; this.parentNode = null; }
  after(...ns) { if (!this.parentNode) return; const p = this.parentNode, i = p.children.indexOf(this); p.children.splice(i + 1, 0, ...ns); ns.forEach(n => n.parentNode = p); }
  addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
  removeEventListener(t, f) { this.listeners[t] = (this.listeners[t] || []).filter(x => x !== f); }
  dispatch(t, e = {}) { for (const f of this.listeners[t] || []) f(Object.assign({ target: this, preventDefault() {}, stopPropagation() {} }, e)); }
  click() { this.dispatch("click"); }
  focus() { if (this.ownerDoc) this.ownerDoc.activeElement = this; }
  scrollIntoView() {}
  showModal() { this.open = true; }
  close() { this.open = false; this.dispatch("close"); }
  *all() { for (const c of this.children) if (c instanceof El) { yield c; yield* c.all(); } }
  matches(sel) { return sel.split(",").map(s => s.trim()).some(s => matchOne(this, s)); }
  querySelectorAll(sel) { return [...this.all()].filter(e => e.matches(sel)); }
  querySelector(sel) { return this.querySelectorAll(sel)[0] || null; }
  closest(sel) { let n = this; while (n) { if (n instanceof El && n.matches(sel)) return n; n = n.parentNode; } return null; }
}
// selectors: tag, #id, .cls, [attr], [attr=v], combined like "dialog.pf" or "button.x[role=tab]"
function matchOne(e, sel) {
  const parts = sel.match(/^[a-zA-Z][\w-]*|#[\w-]+|\.[\w-]+|\[[^\]]+\]/g) || [];
  if (!parts.length) return false;
  return parts.every(p => {
    if (p[0] === "#") return e.attrs.id === p.slice(1);
    if (p[0] === ".") return e._cls.has(p.slice(1));
    if (p[0] === "[") { const m = p.slice(1, -1).match(/^([\w-]+)(?:=["']?([^"'\]]*)["']?)?$/); if (!m) return false; if (!(m[1] in e.attrs)) return false; return m[2] === undefined || e.attrs[m[1]] === m[2]; }
    return e.tagName === p.toUpperCase();
  });
}
function makeDocument(page) {
  const doc = { listeners: {}, activeElement: null, readyState: "complete", cookie: "" };
  const mk = (tag, ns) => { const e = new El(tag, ns); e.ownerDoc = doc; return e; };
  doc.createElement = t => mk(t);
  doc.createElementNS = (ns, t) => mk(t, ns);
  doc.createTextNode = t => new Text(t);
  doc.documentElement = mk("html"); doc.head = mk("head"); doc.body = mk("body");
  doc.documentElement.append(doc.head, doc.body); doc.body.dataset.page = page;
  doc.byId = {};
  doc.add = (tag, id, parent) => { const e = mk(tag); e.setAttribute("id", id); (parent || doc.body).append(e); doc.byId[id] = e; return e; };
  doc.getElementById = id => doc.byId[id] || [...doc.documentElement.all()].find(e => e.attrs.id === id) || null;
  doc.querySelector = s => doc.documentElement.matches(s) ? doc.documentElement : doc.documentElement.querySelector(s);
  doc.querySelectorAll = s => doc.documentElement.querySelectorAll(s);
  doc.addEventListener = (t, f) => { (doc.listeners[t] ||= []).push(f); };
  doc.removeEventListener = (t, f) => { doc.listeners[t] = (doc.listeners[t] || []).filter(x => x !== f); };
  doc.dispatchEvent = ev => { for (const f of doc.listeners[ev.type] || []) f(ev); return true; };
  return doc;
}
function elFactory(doc) {
  return (tag, attrs = {}, ...kids) => {
    const e = doc.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (v == null || v === false) continue;
      if (k === "class") e.className = v; else if (k.startsWith("on")) e.addEventListener(k.slice(2), v); else if (k === "text") e.textContent = v;
      else if (k === "hidden") { e.hidden = true; e.setAttribute("hidden", ""); }
      else if (k === "checked") e.checked = true;
      else e.setAttribute(k, v === true ? "" : v);
    }
    e.append(...kids.flat(Infinity).filter(k => k != null));
    return e;
  };
}
module.exports = { El, Text, makeDocument, elFactory };
