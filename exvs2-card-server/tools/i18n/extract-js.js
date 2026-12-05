// Lists the UI strings in the web UI's JS files (string literals, template literals and "a" + b chains),
// as JSON lines {file, text} where interpolations are {0}, {1}... Used by tools/i18n/build-en.py.
// Needs acorn and acorn-walk (npm i acorn acorn-walk in any folder on NODE_PATH).
"use strict";
const fs = require("fs"), path = require("path");
const acorn = require("acorn"), walk = require("acorn-walk");
const dir = process.argv[2];
const NON_UI_KEYS = new Set(["class", "id", "type", "name", "value", "href", "for", "role", "autocomplete", "inputmode", "pattern", "accept", "method", "src", "rel", "target", "min", "max", "step", "width", "height", "colspan", "rowspan", "lang", "dir", "headers", "credentials", "mode", "cache", "kind", "code", "error", "state", "key", "status", "event", "op", "action", "variant", "tag", "list", "form", "download", "style", "tabindex", "spellcheck", "wrap", "loading", "decoding", "referrerpolicy", "sandbox", "enctype", "datetime", "scope", "inputMode", "behavior", "block", "inline", "fill", "stroke", "viewBox", "d"]);
const NON_UI_CALLS = new Set(["querySelector", "querySelectorAll", "$", "$$", "closest", "matches", "addEventListener", "removeEventListener", "getElementById", "getAttribute", "removeAttribute", "hasAttribute", "toggleAttribute", "add", "remove", "toggle", "contains", "getItem", "setItem", "removeItem", "fetch", "api", "apiConfirm", "createElement", "createElementNS", "startsWith", "endsWith", "includes", "indexOf", "split", "join", "replace", "replaceAll", "padStart", "padEnd", "test", "match", "localeCompare", "toLocaleString", "toLocaleDateString", "toLocaleTimeString", "get", "set", "has", "delete", "postMessage", "dispatchEvent", "Event", "CustomEvent", "Intl", "DateTimeFormat", "NumberFormat", "RegExp", "animate", "insertAdjacentElement", "scrollIntoView", "setProperty", "getPropertyValue", "open", "assign", "URL", "URLSearchParams", "append_param", "pushState", "replaceState", "focus", "Error", "warn", "log", "debug", "info", "error"]);
const out = [];
for (const f of fs.readdirSync(dir).filter(f => f.endsWith(".js") && !["theme.js", "i18n.js", "anim.js"].includes(f))) {
  const src = fs.readFileSync(path.join(dir, f), "utf8");
  const ast = acorn.parse(src, { ecmaVersion: "latest", sourceType: "script", allowHashBang: true });
  const skip = new Set();
  // pass 1: the parts of each outermost "a" + b chain are reported as one pattern, not one by one
  walk.fullAncestor(ast, (node, _st, anc) => {
    const parent = anc[anc.length - 2];
    if (node.type === "BinaryExpression" && node.operator === "+" && !(parent && parent.type === "BinaryExpression" && parent.operator === "+")) {
      const flat = n => { if (n.type === "BinaryExpression" && n.operator === "+") { if (n !== node) skip.add(n); flat(n.left); flat(n.right); } else if (n.type === "Literal" || (n.type === "TemplateLiteral" && n.expressions.length === 0)) skip.add(n); }; flat(node);
    }
  });
  const emit = (text, node) => out.push({ file: f, text, line: src.slice(0, node.start).split("\n").length });
  walk.fullAncestor(ast, (node, _st, anc) => {
    if (skip.has(node)) return;
    const parent = anc[anc.length - 2];
    const isStr = node.type === "Literal" && typeof node.value === "string";
    const isTpl = node.type === "TemplateLiteral" && !(parent && parent.type === "TaggedTemplateExpression");
    const isCat = node.type === "BinaryExpression" && node.operator === "+" && !(parent && parent.type === "BinaryExpression" && parent.operator === "+");
    if (!isStr && !isTpl && !isCat) return;
    // context filters
    if (parent) {
      if (parent.type === "Property" && parent.key === node) return;
      if (parent.type === "Property" && parent.value === node) { const k = parent.key.name || parent.key.value; if (NON_UI_KEYS.has(k) || /^data-|^on|^aria-(?!label)/.test(k)) return; }
      if (parent.type === "BinaryExpression" && ["===", "!==", "==", "!=", "in", "<", ">"].includes(parent.operator)) return;
      if (parent.type === "SwitchCase" || parent.type === "MemberExpression" || parent.type === "ImportDeclaration") return;
      if (parent.type === "ArrayExpression") { const gp = anc[anc.length - 3]; if (gp && gp.type === "CallExpression" && gp.callee.property && gp.callee.property.name === "includes") return; }
      if (parent.type === "CallExpression" || parent.type === "NewExpression") {
        const c = parent.callee, name = c.type === "Identifier" ? c.name : c.property && c.property.name;
        const idx = parent.arguments.indexOf(node);
        if (NON_UI_CALLS.has(name)) return;
        if (name === "el" && idx === 0) return;
        if ((name === "setAttribute") && idx === 0) return;
        if (name === "setAttribute" && idx === 1) { const a = parent.arguments[0]; if (!(a.type === "Literal" && ["title", "placeholder", "aria-label", "alt", "label"].includes(a.value))) return; }
      }
      if (parent.type === "AssignmentExpression" && parent.right === node && parent.left.type === "MemberExpression") {
        const p = parent.left.property.name;
        if (["className", "id", "href", "src", "value", "type", "name", "hash", "search", "pathname", "cssText", "display", "width", "height"].includes(p)) return;
        if (parent.left.object.type === "MemberExpression" && ["dataset", "style"].includes(parent.left.object.property.name)) return;
      }
    }
    let text = "";
    if (isStr) text = node.value;
    else if (isTpl) { node.quasis.forEach((q, i) => { text += q.value.cooked ?? q.value.raw; if (i < node.expressions.length) text += "{" + i + "}"; }); }
    else {
      const parts = []; const flat = n => { if (n.type === "BinaryExpression" && n.operator === "+") { flat(n.left); flat(n.right); } else parts.push(n); }; flat(node);
      if (!parts.some(p => p.type === "Literal" && typeof p.value === "string")) return;
      let i = 0;
      for (const p of parts) {
        if (p.type === "Literal" && typeof p.value === "string") text += p.value;
        else if (p.type === "TemplateLiteral" && p.expressions.length === 0) text += p.quasis[0].value.cooked;
        else text += "{" + (i++) + "}";
      }
      if (i === 0) { emit(text, node); return; }
    }
    emit(text, node);
  });
}
process.stdout.write(out.map(o => JSON.stringify(o)).join("\n") + "\n");
