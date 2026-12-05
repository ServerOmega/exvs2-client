"use strict";
// [2026-11-23] Controls > Test input: a live controller picture. Two layouts, both our own SVG drawings (no game,
// arcade-maker or console-maker art, logos or trademarked shapes; colours come from the page's look):
// - Arcade: an 8-button fight-stick layout, stick and buttons only — no cabinet plate or panel art. Geometry is in
//   millimetres, lever at (0,0), x right, y up: the classic two-row arc (each row rises in the middle, the right
//   column drops lower, bottom row staggered left), 30 mm plungers in a ~33 mm bezel. The buttons are the PS4-order
//   DirectInput numbers a PS4-mode stick (Razer Panthera and the like) reports: top row 1 □, 4 △, 6 R1, 5 L1;
//   bottom row 2 ✕, 3 ○, 8 R2, 7 L2. Share 9 / Options 10 / PS 13 / Touchpad 14 sit along the top edge, and the
//   cab's Start / Coin / Card / Test / Service / Kill lines sit underneath as chips.
// - Gamepad: a generic PlayStation-style pad (two grips, touchpad, D-pad, two sticks, ✕ ○ □ △ face buttons,
//   L1/R1/L2/R2, Share, Options, PS). DirectInput sections use the PS4 numbers above; an XInput section
//   (Mode xinput-native) uses XInput's: A ✕ 1, B ○ 2, X □ 3, Y △ 4, LB 5, RB 6, View 7, Menu 8, LS 9, RS 10.
// Every button carries both names, Xbox first: A/✕ B/○ X/□ Y/△, LB/L1 RB/R1 LT/L2 RT/R2, View/Share, Menu/Options,
// Guide/PS. The PlayStation face names are drawn as plain shapes (cv-sym), not glyphs or logos.
// The cap shows the pad number, then the game action bound to it (letter and role) from the cab's controller binds
// as edited on this page. Unbound buttons still show their number and stay dimmed. Start / Coin / ... chips show the
// button number they are bound to (several actions may share one number). EXVS2_NOIR_MAP is the fallback only when
// that section has no button-number binds (the usual EXVS stick: A on □ 1, B on △ 4, C on R1 6, D on ✕ 2).
// binds.js calls setBinds(binds, { xinput }) when the chosen section, its mode or a bind changes.
// binds.js also feeds what Test input already works out: the game actions the pressed keys / buttons trigger and
// the stick / D-pad / direction keys. Combo buttons (A+B, ...) light every face button they press, and a physical
// button whose bind is that combo. Press and tilt animate only under Animations: Full (motion.css levels).
// The pick (Auto / Arcade / Gamepad) is remembered in this browser ("exvs2.ctlviz"). Auto shows the Gamepad only
// while the last input came from an XInput / Xbox-style pad. DirectInput sticks (a Razer Panthera, other fight
// sticks, a PlayStation pad in DirectInput) stay on the Arcade panel.
(() => {
  const KEY = "exvs2.ctlviz", LAYOUTS = ["auto", "arcade", "gamepad"];
  const FACES = ["A", "B", "C", "D"], MENU = ["Start", "Coin", "Card", "Test", "Service", "Kill"];
  const COMBO = { AB: ["A", "B"], BC: ["B", "C"], AC: ["A", "C"], ABC: ["A", "B", "C"] };
  const COMBO_LETTER = { AB: "A+B", BC: "B+C", AC: "A+C", ABC: "A+B+C" };
  const ROLE = { A: "Shoot", B: "Melee", C: "Jump", D: "Search" };
  const SLOTS = ["T1", "T2", "T3", "T4", "B1", "B2", "B3", "B4"];
  const ls = (k, v) => { try { if (v === undefined) return localStorage.getItem(k); if (v === null) localStorage.removeItem(k); else localStorage.setItem(k, v); } catch { } return null; };

  // 8-button fight-stick layout, millimetres. Lever centre = (0, 0), x right, y up.
  // Button diameter 30 mm, bezel ~33 mm. Each bottom button sits under its top column, offset left 3.47 / 3.56 / 3.30 / 3.98 mm.
  const NOIR_GEOM = {
    lever: [0, 0],
    T1: [85.60, 14.56], T2: [118.54, 26.42], T3: [153.08, 21.93], T4: [186.10, 7.70],
    B1: [82.13, -23.88], B2: [114.98, -11.94], B3: [149.78, -16.26], B4: [182.12, -30.81],
    diameter: 30, bezel: 33
  };
  // Physical buttons: Xbox name / PlayStation name, and their numbers in DirectInput (PS4 order) and XInput.
  const PHYS = {
    square: { xb: "X", ps: "square", di: 1, xi: 3 }, cross: { xb: "A", ps: "cross", di: 2, xi: 1 },
    circle: { xb: "B", ps: "circle", di: 3, xi: 2 }, triangle: { xb: "Y", ps: "triangle", di: 4, xi: 4 },
    l1: { xb: "LB", ps: "L1", di: 5, xi: 5 }, r1: { xb: "RB", ps: "R1", di: 6, xi: 6 },
    l2: { xb: "LT", ps: "L2", di: 7, xi: null }, r2: { xb: "RT", ps: "R2", di: 8, xi: null },
    share: { xb: "View", ps: "Share", di: 9, xi: 7 }, options: { xb: "Menu", ps: "Options", di: 10, xi: 8 },
    l3: { xb: "LS", ps: "L3", di: 11, xi: 9 }, r3: { xb: "RS", ps: "R3", di: 12, xi: 10 },
    ps: { xb: "Guide", ps: "PS", di: 13, xi: null }, touch: { xb: "", ps: "Touchpad", di: 14, xi: null },
  };
  // Arcade slot → physical button (a PS4-mode stick: top row □ △ R1 L1, bottom row ✕ ○ R2 L2; Share / Options / PS / Touchpad on top).
  const ARCADE_PHYS = { T1: "square", T2: "triangle", T3: "r1", T4: "l1", B1: "cross", B2: "circle", B3: "r2", B4: "l2", AX9: "share", AX10: "options", AX13: "ps", AX14: "touch" };
  // 1-based hook button numbers for each arcade slot (DirectInput, PS4 order).
  const NOIR_NUMBERS = Object.fromEntries(Object.entries(ARCADE_PHYS).map(([s, p]) => [s, PHYS[p].di]));
  const GAMEPAD_PHYS = { GP_CROSS: "cross", GP_CIRCLE: "circle", GP_SQUARE: "square", GP_TRIANGLE: "triangle", GP_L1: "l1", GP_R1: "r1", GP_L2: "l2", GP_R2: "r2", GP_SHARE: "share", GP_OPTIONS: "options", GP_PS: "ps", GP_TOUCH: "touch", GP_L3: "l3", GP_R3: "r3" };
  const gamepadNumbers = xinput => Object.fromEntries(Object.entries(GAMEPAD_PHYS).map(([s, p]) => [s, xinput ? PHYS[p].xi : PHYS[p].di]));
  // Fallback only when the current controller section has no button-number binds to read: the usual EXVS stick
  // (A □ 1, B △ 4, C R1 6 across the top, D ✕ 2 under A).
  const EXVS2_NOIR_MAP = { T1: "A", T2: "B", T3: "C", T4: "", B1: "D", B2: "", B3: "", B4: "", AX9: "", AX10: "", AX13: "", AX14: "" };
  const GAMEPAD_FALLBACK = { GP_CROSS: "A", GP_CIRCLE: "B", GP_SQUARE: "C", GP_TRIANGLE: "D", GP_SHARE: "Coin", GP_OPTIONS: "Start" };

  // ---- pure mapping (tested in Node) ----
  function partsFor(actions) {
    const out = new Set();
    for (const a of actions || []) {
      if (COMBO[a]) COMBO[a].forEach(x => out.add(x));
      else if (FACES.includes(a) || MENU.includes(a)) out.add(a);
    }
    return out;
  }
  const clamp = v => Math.max(-1, Math.min(1, Number(v) || 0));
  // direction keys ("Up", ...), a D-pad word ("Up-Right") or axes → { x, y } in -1..1, y down; small moves ignored
  function stickFrom(src) {
    let x = 0, y = 0;
    const dirs = new Set([...(src?.dirs || []), ...String(src?.dpad || "").split(/[-+ ]/).filter(Boolean)]);
    if (dirs.has("Left")) x -= 1; if (dirs.has("Right")) x += 1; if (dirs.has("Up")) y -= 1; if (dirs.has("Down")) y += 1;
    const ax = src?.axes;
    if (!x && !y && ax) {
      if (Array.isArray(ax)) { x = clamp(ax[0]); y = clamp(ax[1]); }
      else if ("Left stick X" in ax) { x = clamp(ax["Left stick X"]); y = -clamp(ax["Left stick Y"]); }   // XInput: up is +
      else { x = clamp(ax.X); y = clamp(ax.Y); }
    }
    if (Math.hypot(x, y) < 0.25) return { x: 0, y: 0 };
    const m = Math.hypot(x, y); if (m > 1) { x /= m; y /= m; }
    return { x: Math.round(x * 100) / 100, y: Math.round(y * 100) / 100 };
  }
  const dirWords = s => [s.y < -0.4 ? "Up" : s.y > 0.4 ? "Down" : "", s.x < -0.4 ? "Left" : s.x > 0.4 ? "Right" : ""].filter(Boolean);
  function pickLayout(pick, lastPadIsGamepad) { return pick === "arcade" || pick === "gamepad" ? pick : lastPadIsGamepad ? "gamepad" : "arcade"; }

  const splitTokens = v => String(v || "").split(",").map(s => s.trim()).filter(Boolean);
  const hasControllerBinds = binds => !!(binds && Object.values(binds).some(v => splitTokens(v).some(t => /^\d+$/.test(t))));
  function labelOf(action, num) {
    const n = num == null || num === "" ? "" : String(num);
    if (!action) return { action: "", letter: "", role: "", num: n };
    if (ROLE[action]) return { action, letter: action, role: ROLE[action], num: n };
    if (COMBO_LETTER[action]) return { action, letter: COMBO_LETTER[action], role: "", num: n };
    return { action, letter: action, role: "", num: n };
  }
  function numbersForAction(binds, action) {
    return splitTokens(binds && binds[action]).filter(t => /^\d+$/.test(t));
  }
  function actionForNumbers(acts) {
    const list = [...new Set(acts || [])];
    const faces = FACES.filter(a => list.includes(a));
    for (const [k, parts] of Object.entries(COMBO)) {
      if (list.includes(k) || (parts.length === faces.length && parts.every(p => faces.includes(p)))) return k;
    }
    if (faces.length === 1) return faces[0];
    const combo = list.find(a => COMBO[a]);
    if (combo) return combo;
    const menu = MENU.find(a => list.includes(a));
    if (menu) return menu;
    return list[0] || "";
  }
  // Hook button numbers in a section → the label to draw on each physical slot. Null / no numbers → EXVS2_NOIR_MAP.
  // opts.xinput: the section reads its pad in XInput (gamepad numbers follow XInput; the arcade panel stays DirectInput).
  function labelsFromBinds(binds, opts) {
    const out = {};
    const byNum = new Map();
    const has = hasControllerBinds(binds);
    if (has) {
      for (const [action, val] of Object.entries(binds)) {
        for (const t of splitTokens(val)) {
          if (!/^\d+$/.test(t)) continue;
          if (!byNum.has(t)) byNum.set(t, []);
          byNum.get(t).push(action);
        }
      }
    }
    const fill = (numbers, fallback) => {
      for (const slot of Object.keys(numbers)) {
        const n = numbers[slot];
        if (n == null) out[slot] = labelOf("", "");
        else if (has) out[slot] = labelOf(actionForNumbers(byNum.get(String(n)) || []), n);
        else out[slot] = labelOf(fallback[slot] || "", n);
      }
    };
    fill(NOIR_NUMBERS, EXVS2_NOIR_MAP);
    fill(gamepadNumbers(!!opts?.xinput), GAMEPAD_FALLBACK);
    for (const action of MENU) {
      const nums = has ? numbersForAction(binds, action) : [];
      out[action] = labelOf(action, nums.join(","));
    }
    return out;
  }

  // ---- drawing ----
  const r2 = n => Math.round(n * 100) / 100;
  const esc = s => String(s || "").replace(/&/g, "&amp;").replace(/</g, "&lt;");
  // PlayStation face names as plain shapes (no glyphs, no logos), centred on (0,0), about 2*s wide.
  function symbol(name, s) {
    const k = r2(s);
    if (name === "cross") return `<path class="cv-sym" d="M${-k} ${-k} L${k} ${k} M${k} ${-k} L${-k} ${k}"/>`;
    if (name === "circle") return `<circle class="cv-sym" r="${k}"/>`;
    if (name === "square") return `<rect class="cv-sym" x="${-k}" y="${-k}" width="${2 * k}" height="${2 * k}"/>`;
    if (name === "triangle") return `<path class="cv-sym" d="M0 ${r2(-k * 1.1)} L${r2(k * 1.1)} ${r2(k * 0.8)} L${r2(-k * 1.1)} ${r2(k * 0.8)} Z"/>`;
    return "";
  }
  // "A/✕", "LB/L1", "View/Share": Xbox name, a slash, then the PlayStation name (a shape for the four face buttons).
  function dualTag(phys, x, y, anchor) {
    const p = PHYS[phys]; if (!p) return "";
    const face = ["cross", "circle", "square", "triangle"].includes(p.ps);
    const txt = p.xb ? `${p.xb}/` : "";
    if (!face) return `<text class="cv-dual" x="${r2(x)}" y="${r2(y + 3.5)}" text-anchor="${anchor || "middle"}">${esc(txt + p.ps)}</text>`;
    // text + shape side by side, centred on x
    const tw = txt.length * 5.6, sw = 9, w = tw + sw, x0 = anchor === "end" ? x - w : anchor === "start" ? x : x - w / 2;
    return `<g class="cv-dualg" data-ps="${p.ps}"><text class="cv-dual" x="${r2(x0)}" y="${r2(y + 3.5)}" text-anchor="start">${esc(txt)}</text>` +
      `<g transform="translate(${r2(x0 + tw + sw / 2)} ${r2(y)})">${symbol(p.ps, 3.4)}</g></g>`;
  }
  function noirLayout() {
    const S = 1.45, gateMm = 26, padL = 16, padR = 16, padB = 12, gap = 13, auxH = 9, padT = 6, tagMm = 6, lampsMm = 12;
    let minX = -gateMm, maxX = gateMm, minY = -gateMm, maxY = gateMm;
    for (const k of SLOTS) {
      const [x, y] = NOIR_GEOM[k], r = NOIR_GEOM.bezel / 2;
      minX = Math.min(minX, x - r); maxX = Math.max(maxX, x + r);
      minY = Math.min(minY, y - r); maxY = Math.max(maxY, y + r);
    }
    const xL = minX - padL, xR = maxX + padR;
    const yTop = maxY + tagMm + gap + auxH + padT, yBot = minY - tagMm - lampsMm - padB;
    const ox = -xL * S, oy = yTop * S;
    return {
      S, ox, oy, btnR: (NOIR_GEOM.diameter / 2) * S, bezR: (NOIR_GEOM.bezel / 2) * S,
      ballR: 19 * S, gateR: gateMm * S, travel: 16 * S,
      W: r2((xR - xL) * S), H: r2((yTop - yBot) * S),
      auxY: maxY + tagMm + gap + auxH / 2, lampY: minY - tagMm - lampsMm / 2 - 2, yTop, yBot, xL, xR,
      xy: (x, y) => [r2(ox + x * S), r2(oy - y * S)]
    };
  }
  // One round button. Without phys (gamepad): pad number on top, bound action letter in the middle, role under it.
  // With phys (arcade): the Xbox / PlayStation name on top inside the cap, the letter and role under it, and the pad
  // number in a small badge on the bezel (the rows are too close together for text between them).
  function roundBtn(slot, cx, cy, L, btnR, bezR, extraClass, phys) {
    const unused = !L.action ? " cv-unused" : "";
    const part = L.action ? ` data-part="${L.action}"` : "";
    const long = (L.letter || "").length > 2 ? " cv-long" : "";
    const keyY = r2(btnR * (phys ? 0.3 : 0.14)), roleY = r2(btnR * (phys ? 0.7 : 0.6));
    const top = phys ? dualTag(phys, 0, r2(-btnR * 0.5)) : `<text class="cv-num" y="${r2(-btnR * 0.56)}">${esc(L.num)}</text>`;
    const bx = r2(bezR * 0.74), by = r2(-bezR * 0.74);
    const badge = phys ? `<g class="cv-badge" transform="translate(${bx} ${by})"><circle r="8"/><text class="cv-num" y="3">${esc(L.num)}</text></g>` : "";
    return `<g class="cv-btn${extraClass || ""}${unused}" data-slot="${slot}"${part} transform="translate(${cx} ${cy})"><g class="cv-press">` +
      `<circle class="cv-ring" r="${r2(bezR)}"/><circle class="cv-cap" r="${r2(btnR)}"/>` + top +
      `<text class="cv-key${long}" y="${keyY}">${esc(L.letter)}</text>` +
      `<text class="cv-role" y="${roleY}">${esc(L.role)}</text>` +
      `</g>${badge}</g>`;
  }
  // A small pill (Share, Options, touchpad bar...): name tag on it, number and bound action beside the name.
  function pillBtn(slot, x, y, w, h, L, phys, round) {
    const unused = !L.action ? " cv-unused" : "";
    const part = L.action ? ` data-part="${L.action}"` : "";
    const shape = round ? `<circle class="cv-ring" r="${r2(h / 2 + 2)}"/><circle class="cv-cap" r="${r2(h / 2)}"/>`
      : `<rect class="cv-cap" x="${r2(-w / 2)}" y="${r2(-h / 2)}" width="${w}" height="${h}" rx="${r2(Math.min(8, h / 2))}"/>`;
    return `<g class="cv-btn cv-small${unused}" data-slot="${slot}"${part} transform="translate(${x} ${y})"><g class="cv-press">${shape}` +
      `<text class="cv-num" y="${r2(-h / 2 - 3)}">${esc(L.num)}</text>` +
      `<text class="cv-key cv-long" y="3">${esc(L.letter)}</text>` +
      `</g>${dualTag(phys, 0, h / 2 + 7)}</g>`;
  }
  function lampRow(L0, y, x0, step, w) {
    return MENU.map((k, i) => {
      const L = L0[k] || labelOf(k, ""), x = r2(x0 + i * step);
      return `<g class="cv-lamp" data-slot="${k}" data-part="${k}" transform="translate(${x} ${r2(y)})"><rect class="cv-lampbox" x="${r2(-w / 2)}" y="-10" width="${w}" height="20" rx="4"/><text class="cv-lampt" y="${L.num ? -1 : 3}">${k}</text><text class="cv-num" y="9">${esc(L.num)}</text></g>`;
    }).join("");
  }
  function arcadeSvg() {
    const L0 = labelsFromBinds(null), lay = noirLayout(), { xy, btnR, bezR, ballR, gateR, W, H, auxY, lampY } = lay;
    const [lx, ly] = xy(0, 0);
    const aux = [["AX9", 66], ["AX10", 112], ["AX13", 152], ["AX14", 192]].map(([slot, x]) => {
      const [sx, sy] = xy(x, auxY);
      return pillBtn(slot, sx, sy, slot === "AX14" ? 46 : 30, 12, L0[slot], ARCADE_PHYS[slot], slot === "AX13");
    }).join("");
    const buttons = SLOTS.map(slot => {
      const [cx, cy] = xy(...NOIR_GEOM[slot]);
      return roundBtn(slot, cx, cy, L0[slot], btnR, bezR, "", ARCADE_PHYS[slot]);
    }).join("");
    const [, lampSy] = xy(0, lampY);
    const tick = (d, path) => `<path class="cv-dir" data-part="${d}" d="${path}"/>`;
    const g = gateR;
    return `<svg class="cv-svg cv-arcade" viewBox="0 0 ${W} ${H}" role="img" aria-label="Arcade panel">
<g class="cv-aux">${aux}</g>
<g class="cv-stickbase" transform="translate(${lx} ${ly})">
  <g class="cv-dirs">${tick("Up", `M-5 ${r2(-g - 4)} L0 ${r2(-g - 11)} L5 ${r2(-g - 4)} Z`)}${tick("Down", `M-5 ${r2(g + 4)} L0 ${r2(g + 11)} L5 ${r2(g + 4)} Z`)}${tick("Left", `M${r2(-g - 4)} -5 L${r2(-g - 11)} 0 L${r2(-g - 4)} 5 Z`)}${tick("Right", `M${r2(g + 4)} -5 L${r2(g + 11)} 0 L${r2(g + 4)} 5 Z`)}</g>
  <g class="cv-stick"><line class="cv-shaft" x1="0" y1="0" x2="0" y2="0"/><circle class="cv-ball" r="${r2(ballR)}"/></g>
</g>
${buttons}
<g class="cv-lamps">${lampRow(L0, lampSy, W / 2 - 2.5 * 58, 58, 52)}</g>
</svg>`;
  }

  function gamepadSvg() {
    const L0 = labelsFromBinds(null);
    // Generic PlayStation-style silhouette (our own outline): touchpad between the D-pad and the face buttons,
    // both sticks low in the middle, PS button between them. Face diamond: △ top, ○ right, ✕ bottom, □ left.
    const face = (slot, x, y, dx, dy) => roundBtn(slot, x, y, L0[slot], 15, 18.5, " cv-face") +
      dualTag(GAMEPAD_PHYS[slot], x + dx, y + dy, dx < 0 ? "end" : dx > 0 ? "start" : "middle");
    const bar = (slot, x, y, w, h) => {
      const L = L0[slot], unused = !L.action ? " cv-unused" : "", part = L.action ? ` data-part="${L.action}"` : "";
      return `<g class="cv-btn cv-bar${unused}" data-slot="${slot}"${part} transform="translate(${x} ${y})"><g class="cv-press">` +
        `<rect class="cv-cap" x="0" y="0" width="${w}" height="${h}" rx="${Math.min(7, h / 2)}"/>` +
        `<text class="cv-num" x="12" y="${h / 2 + 3.5}">${esc(L.num)}</text>` +
        `<text class="cv-key cv-long" x="${w - 16}" y="${h / 2 + 3.5}">${esc(L.letter)}</text>` +
        `</g>${dualTag(GAMEPAD_PHYS[slot], w / 2, h / 2)}</g>`;
    };
    const stick = (slot, x, y, moving) => {
      const L = L0[slot], unused = !L.action ? " cv-unused" : "", part = L.action ? ` data-part="${L.action}"` : "";
      return `<g class="${moving ? "cv-stickbase" : "cv-rstick"}" transform="translate(${x} ${y})"><circle class="cv-gate" r="25"/>` +
        (moving ? `<g class="cv-stick"><circle class="cv-ball" r="17"/></g>` : `<circle class="cv-ball" r="17"/>`) + `</g>` +
        `<g class="cv-btn cv-stickbtn${unused}" data-slot="${slot}"${part} transform="translate(${x} ${y + 37})"><text class="cv-num" x="-20" y="3.5">${esc(L.num)}</text><text class="cv-key cv-long" x="22" y="3.5">${esc(L.letter)}</text>${dualTag(GAMEPAD_PHYS[slot], 0, 0)}</g>`;
    };
    return `<svg class="cv-svg cv-gamepad" viewBox="0 0 480 356" role="img" aria-label="Gamepad">
${bar("GP_L2", 52, 8, 104, 20)}${bar("GP_R2", 324, 8, 104, 20)}
${bar("GP_L1", 52, 32, 104, 18)}${bar("GP_R1", 324, 32, 104, 18)}
<path class="cv-shell" d="M112 58 C150 50 330 50 368 58 C416 68 446 104 458 160 C470 220 470 282 438 300 C410 316 382 296 360 262 C346 242 330 236 310 236 H170 C150 236 134 242 120 262 C98 296 70 316 42 300 C10 282 10 220 22 160 C34 104 64 68 112 58 Z"/>
${pillBtn("GP_TOUCH", 240, 98, 128, 64, L0.GP_TOUCH, "touch")}
${pillBtn("GP_SHARE", 150, 74, 24, 12, L0.GP_SHARE, "share")}${pillBtn("GP_OPTIONS", 316, 74, 24, 12, L0.GP_OPTIONS, "options")}
<g class="cv-dpad" transform="translate(104 150)"><path class="cv-dpadbg" d="M-9 -32 H9 V-9 H32 V9 H9 V32 H-9 V9 H-32 V-9 H-9 Z"/>
<path class="cv-dir" data-part="Up" d="M-8 -31 H8 V-11 L0 -3 L-8 -11 Z"/><path class="cv-dir" data-part="Down" d="M-8 31 H8 V11 L0 3 L-8 11 Z"/>
<path class="cv-dir" data-part="Left" d="M-31 -8 V8 H-11 L-3 0 L-11 -8 Z"/><path class="cv-dir" data-part="Right" d="M31 -8 V8 H11 L3 0 L11 -8 Z"/></g>
${face("GP_TRIANGLE", 372, 118, 0, -27)}${face("GP_SQUARE", 338, 152, -22, 0)}${face("GP_CIRCLE", 406, 152, 22, 0)}${face("GP_CROSS", 372, 186, 0, 28)}
${pillBtn("GP_PS", 240, 196, 0, 18, L0.GP_PS, "ps", true)}
${stick("GP_L3", 176, 206, true)}${stick("GP_R3", 304, 206, false)}
<g class="cv-lamps">${lampRow(L0, 340, 240 - 2.5 * 74, 74, 68)}</g>
</svg>`;
  }

  function applyLabels() {
    const box = state.box; if (!box) return;
    const labels = labelsFromBinds(state.binds, state.opts);
    box.querySelectorAll("[data-slot]").forEach(n => {
      const slot = n.getAttribute("data-slot");
      const L = labels[slot] || labelOf("", "");
      const num = n.querySelector(".cv-num");
      if (n.classList.contains("cv-lamp")) { if (num) num.textContent = L.num || ""; const t = n.querySelector(".cv-lampt"); if (t) t.setAttribute("y", L.num ? "-1" : "3"); return; }
      n.classList.toggle("cv-unused", !L.action);
      if (L.action) n.setAttribute("data-part", L.action); else n.removeAttribute("data-part");
      const key = n.querySelector(".cv-key"), role = n.querySelector(".cv-role");
      if (key) { key.textContent = L.letter || ""; if (!n.classList.contains("cv-small") && !n.classList.contains("cv-bar") && !n.classList.contains("cv-stickbtn")) key.classList.toggle("cv-long", (L.letter || "").length > 2); }
      if (role) role.textContent = L.role || "";
      if (num) num.textContent = L.num || "";
    });
    lastKey = "";
  }
  function setBinds(binds, opts) {
    state.binds = binds && typeof binds === "object" ? binds : null;
    state.opts = { xinput: !!opts?.xinput };
    applyLabels();
    render();
  }

  const ARCADE = () => arcadeSvg();
  const GAMEPAD = () => gamepadSvg();

  function mount(host) {
    if (!host || host.querySelector(".ctlviz")) return host?.querySelector(".ctlviz") || null;
    const box = document.createElement("div");
    box.className = "ctlviz"; box.dataset.layout = "arcade";
    box.innerHTML = `<div class="cv-head"><h3>Live controller</h3><div class="cv-pick" role="radiogroup" aria-label="Controller picture">` +
      LAYOUTS.map(l => `<button type="button" class="ghost small" role="radio" data-cvpick="${l}">${{ auto: "Auto", arcade: "Arcade", gamepad: "Gamepad" }[l]}</button>`).join("") +
      `</div></div><div class="cv-stage"><div class="cv-view" data-view="arcade">${ARCADE()}</div><div class="cv-view" data-view="gamepad">${GAMEPAD()}</div></div>` +
      `<p class="hint cv-hint">Lights the game buttons your keys and pad buttons press, with the binds as edited. The stick follows the direction keys, the D-pad and the pad's stick.</p>` +
      `<p class="mono cv-now" aria-live="off"></p>`;   // static markup of our own; labels are translated like any page text
    host.append(box);
    box.querySelectorAll("[data-cvpick]").forEach(b => b.addEventListener("click", () => { setPick(b.dataset.cvpick); }));
    state.box = box;
    applyLabels();
    render();
    return box;
  }

  const state = { box: null, src: { keyboard: { actions: [], dirs: [] }, pad: { actions: [], dpad: "", axes: null, gamepad: false } }, lastPad: false, pick: null, binds: null, opts: { xinput: false } };
  const pick = () => { const v = ls(KEY); return LAYOUTS.includes(v) ? v : "auto"; };
  function setPick(v) { ls(KEY, LAYOUTS.includes(v) && v !== "auto" ? v : null); render(); }

  // binds.js: update("keyboard", { actions, dirs }) / update("pad", { actions, dpad, axes, gamepad })
  function update(kind, s) {
    if (!state.src[kind]) return;
    state.src[kind] = { ...state.src[kind], ...s };
    if (kind === "pad" && ((s.actions && s.actions.length) || s.dpad || stickFrom({ axes: s.axes }).x || stickFrom({ axes: s.axes }).y)) state.lastPad = !!s.gamepad;
    if (kind === "keyboard" && ((s.actions && s.actions.length) || (s.dirs && s.dirs.length))) state.lastPad = false;
    render();
  }
  function current() {
    const k = state.src.keyboard, p = state.src.pad;
    const lit = partsFor([...k.actions, ...p.actions]);
    const sk = stickFrom({ dirs: k.dirs }), sp = stickFrom({ dpad: p.dpad, axes: p.axes });
    const stick = Math.hypot(sk.x, sk.y) >= Math.hypot(sp.x, sp.y) ? sk : sp;
    return { lit, stick, layout: pickLayout(pick(), state.lastPad), binds: state.binds, labels: labelsFromBinds(state.binds, state.opts) };
  }
  let lastKey = "";
  function render() {
    const box = state.box; if (!box) return;
    const c = current();
    const dirs = dirWords(c.stick);
    const key = [c.layout, pick(), [...c.lit].sort().join(","), c.stick.x, c.stick.y, JSON.stringify(c.labels)].join("|");
    if (key === lastKey) return;   // nothing changed: no DOM work
    lastKey = key;
    box.dataset.layout = c.layout;
    box.querySelectorAll("[data-cvpick]").forEach(b => { const on = b.dataset.cvpick === pick(); b.classList.toggle("on", on); b.setAttribute("aria-checked", String(on)); });
    box.querySelectorAll(".cv-view").forEach(v => { v.hidden = v.dataset.view !== c.layout; });
    const view = box.querySelector(`.cv-view[data-view="${c.layout}"]`);
    view.querySelectorAll(".on").forEach(n => n.classList.remove("on"));
    view.querySelectorAll("[data-part]").forEach(n => {
      const p = n.getAttribute("data-part");
      const on = c.lit.has(p) || dirs.includes(p) || (COMBO[p] && COMBO[p].every(x => c.lit.has(x)));
      n.classList.toggle("on", !!on);
    });
    const travel = c.layout === "arcade" ? (noirLayout().travel) : 10;
    const tx = c.stick.x * travel, ty = c.stick.y * travel;
    view.querySelectorAll(".cv-stick").forEach(st => {
      st.style.setProperty("transform", `translate(${tx}px, ${ty}px)`);
      st.classList.toggle("on", !!(c.stick.x || c.stick.y));
      const shaft = st.querySelector(".cv-shaft"); if (shaft) { shaft.setAttribute("x2", String(-tx)); shaft.setAttribute("y2", String(-ty)); }
    });
    const now = box.querySelector(".cv-now");
    const words = [...dirs, ...FACES.filter(x => c.lit.has(x)).map(x => `${x} ${ROLE[x]}`), ...MENU.filter(x => c.lit.has(x))];
    // one span per word, so each is translated on its own ("Up", "A Shoot", "Start")
    const kids = []; words.forEach((w, i) => { if (i) kids.push(document.createTextNode(" + ")); const sp = document.createElement("span"); sp.textContent = w; kids.push(sp); });
    now.replaceChildren(...kids);
    now.hidden = kids.length === 0;
    box.classList.toggle("cv-live", words.length > 0);
  }

  window.exvs2CtlViz = { mount, update, setPick, pick, current, partsFor, stickFrom, pickLayout, dirWords, setBinds, labelsFromBinds, LAYOUTS, EXVS2_NOIR_MAP, NOIR_GEOM, NOIR_NUMBERS, PHYS, ARCADE_PHYS, GAMEPAD_PHYS, gamepadNumbers, ROLE };
})();
