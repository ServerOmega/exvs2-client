"use strict";
// [2026-11-23] Looks for the web UI (Settings > Language & look, and the top-bar menu). Loaded from theme.js in <head>.
// Each look is skins.css (scoped to <html data-skin=...>) plus the markup here: the top-left logo, header decoration,
// the small header readout, the sidebar decoration and the sidebar heading. Everything is our own SVG/CSS: no game art,
// no official emblems. VS Mobile's logo is the Windows Client's own icon (src/Exvs2.Client/client.ico, as /exvs2-icon.png).
// No inline style attributes (the CSP drops them): positions are classes in skins.css.
window.exvs2Skins = {
  order: ["vsm", "fed", "zeon", "hud", "frame", "neo"],
  names: {"vsm": "Default", "fed": "Federation", "zeon": "Zaku", "hud": "Cockpit HUD", "frame": "Frame Glow", "neo": "Zeon"},
  // hand-drawn 24x24 line icons for the top bar and sidebar
  icons: {
    home: "<path d=\"M3 11.5L12 4l9 7.5\"/><path d=\"M5.5 9.5V20h5v-5.5h3V20h5V9.5\"/>",
    status: "<path d=\"M2 12h4l2.5-6 4 12 3-8 1.5 2H22\"/>",
    room: "<rect x=\"5\" y=\"3\" width=\"14\" height=\"18\" rx=\"1\"/><path d=\"M9 3v18M15 12h.01\"/><path d=\"M12 8l2 2-2 2\"/>",
    servers: "<rect x=\"3\" y=\"4\" width=\"18\" height=\"6\" rx=\"1\"/><rect x=\"3\" y=\"14\" width=\"18\" height=\"6\" rx=\"1\"/><path d=\"M7 7h.01M7 17h.01M11 7h6M11 17h6\"/>",
    // [2026-12-08] Players + Servers page: the players glyph with a small server badge (bottom right)
    playersrv: "<circle cx=\"8\" cy=\"7.5\" r=\"3\"/><path d=\"M2.5 19.5c.6-3.4 2.8-5.3 5.5-5.3 1.7 0 3.1.6 4.1 1.8\"/><circle cx=\"15.6\" cy=\"7.6\" r=\"2.2\"/><path d=\"M13.6 11.9c1.9-.4 3.9.1 5.2 1.2\"/><rect x=\"14\" y=\"14.2\" width=\"8\" height=\"3.2\" rx=\".7\"/><rect x=\"14\" y=\"18.4\" width=\"8\" height=\"3.2\" rx=\".7\"/><path d=\"M16 15.8h.01M16 20h.01M18 15.8h2M18 20h2\"/>",
    players: "<circle cx=\"9\" cy=\"8\" r=\"3.2\"/><path d=\"M3 20c.6-3.6 3-5.5 6-5.5s5.4 1.9 6 5.5\"/><circle cx=\"17\" cy=\"9\" r=\"2.4\"/><path d=\"M16 14.6c2.6 0 4.4 1.7 5 4.4\"/>",
    cabs: "<path d=\"M6 21V5l2-2h8l2 2v16\"/><rect x=\"8\" y=\"5.5\" width=\"8\" height=\"6\" rx=\".5\"/><path d=\"M4 14h16M8 17h.01M12 17h.01M16 17h.01M4 21h16\"/>",
    settings: "<circle cx=\"12\" cy=\"12\" r=\"3\"/><path d=\"M12 2.5v3M12 18.5v3M2.5 12h3M18.5 12h3M5.3 5.3l2.1 2.1M16.6 16.6l2.1 2.1M5.3 18.7l2.1-2.1M16.6 7.4l2.1-2.1\"/>",
    card: "<rect x=\"2.5\" y=\"5\" width=\"19\" height=\"14\" rx=\"1.5\"/><circle cx=\"8\" cy=\"11\" r=\"2.2\"/><path d=\"M4.8 16c.6-1.6 1.8-2.4 3.2-2.4s2.6.8 3.2 2.4M14 10h5M14 13.5h4\"/>",
    history: "<path d=\"M3.5 12a8.5 8.5 0 1 0 2.5-6\"/><path d=\"M3 4v4h4\"/><path d=\"M12 7.5V12l3 2\"/>",
    friends: "<circle cx=\"8\" cy=\"8.5\" r=\"3\"/><circle cx=\"16\" cy=\"8.5\" r=\"3\"/><path d=\"M2.5 19.5c.5-3.2 2.6-5 5.5-5 1.6 0 3 .6 4 1.6 1-1 2.4-1.6 4-1.6 2.9 0 5 1.8 5.5 5\"/>",
    teams: "<path d=\"M12 2.5l8 3v6c0 4.8-3.4 8.4-8 10-4.6-1.6-8-5.2-8-10v-6z\"/><path d=\"M8.5 12l2.5 2.5 4.5-5\"/>",
    rooms: "<rect x=\"3\" y=\"3\" width=\"7.5\" height=\"7.5\"/><rect x=\"13.5\" y=\"3\" width=\"7.5\" height=\"7.5\"/><rect x=\"3\" y=\"13.5\" width=\"7.5\" height=\"7.5\"/><path d=\"M17.25 14v6.5M14 17.25h6.5\"/>",
    replays: "<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M10 8.5v7l5.5-3.5z\"/>",
    lb: "<path d=\"M3 21h18M5 21v-6h4v6M10 21V9h4v12M15 21v-9h4v9\"/><path d=\"M12 3l1 2 2 .3-1.5 1.4.4 2.1L12 7.8l-1.9 1 .4-2.1L9 5.3l2-.3z\"/>",
    stats: "<path d=\"M3 3v18h18\"/><path d=\"M7 15l4-4 3 3 6-7\"/><path d=\"M16 7h4v4\"/>",
    play: "<path d=\"M7 4.5v15l13-7.5z\"/>",
  },
  parts: {
    vsm: {
      title: "Pilot",
      logo: "<img src=\"/exvs2-icon.png\" width=\"52\" height=\"52\" alt=\"\">",
      deco: "<div class=\"glowbar\"></div>",
      hud: "<div class=\"sk-live\"><i></i><i></i><i></i><b>LIVE</b></div>",
      sidedeco: "<div class=\"side-trim\"></div><div class=\"side-cuts\"></div>",
    },
    fed: {
      title: "Pilot menu",
      logo: "<svg viewBox=\"0 0 52 52\" width=\"52\" height=\"52\" aria-hidden=\"true\"><defs><linearGradient id=\"sk-fed-vfin\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\"><stop offset=\"0\" stop-color=\"#ffe86a\"/><stop offset=\".4\" stop-color=\"#ffd21f\"/><stop offset=\"1\" stop-color=\"#c99200\"/></linearGradient></defs> <path d=\"M3 3.5 L13.5 3.5 L26 42 L17 49 L2.2 11 Z\" fill=\"url(#sk-fed-vfin)\" stroke=\"#6b5000\" stroke-width=\"1.15\" stroke-linejoin=\"round\"/> <path d=\"M49 3.5 L38.5 3.5 L26 42 L35 49 L49.8 11 Z\" fill=\"url(#sk-fed-vfin)\" stroke=\"#6b5000\" stroke-width=\"1.15\" stroke-linejoin=\"round\"/> <path d=\"M26 14 L29.2 41 L26 49 L22.8 41 Z\" fill=\"url(#sk-fed-vfin)\" stroke=\"#6b5000\" stroke-width=\"1.15\" stroke-linejoin=\"round\"/></svg>",
      deco: "",
      hud: "<span class=\"unit\">UNIT<b>01</b></span>",
      sidedeco: "<div class=\"side-trim\"></div>",
    },
    zeon: {
      title: "Pilot console",
      logo: "<svg viewBox=\"0 0 52 52\" width=\"52\" height=\"52\"><defs><radialGradient id=\"sk-zeon-me\" cx=\"50%\" cy=\"50%\" r=\"50%\"><stop offset=\"0\" stop-color=\"#fff2c0\"/><stop offset=\".35\" stop-color=\"#ff3a20\"/><stop offset=\"1\" stop-color=\"#ff1a10\" stop-opacity=\"0\"/></radialGradient></defs> <path d=\"M6 14 L14 6 H38 L46 14 V38 L38 46 H14 L6 38Z\" fill=\"#3c4a30\" stroke=\"#121610\" stroke-width=\"2\"/><path d=\"M6 20h40v12H6z\" fill=\"#0b0d0a\"/><path d=\"M6 20h40M6 32h40\" stroke=\"#6b7a58\"/> <circle cx=\"30\" cy=\"26\" r=\"9\" fill=\"url(#sk-zeon-me)\"/><circle cx=\"30\" cy=\"26\" r=\"2.6\" fill=\"#fff6d8\"/><circle cx=\"12\" cy=\"12\" r=\"1.6\" fill=\"#9aa38c\"/><circle cx=\"40\" cy=\"12\" r=\"1.6\" fill=\"#9aa38c\"/><circle cx=\"12\" cy=\"40\" r=\"1.6\" fill=\"#9aa38c\"/><circle cx=\"40\" cy=\"40\" r=\"1.6\" fill=\"#9aa38c\"/></svg>",
      deco: "<div class=\"rivets\"></div><div class=\"hazard\"></div>",
      hud: "<div class=\"monoeye\"><i class=\"rail\"></i><i class=\"eye\"></i></div>",
      sidedeco: "<div class=\"side-rail\"></div>",
    },
    hud: {
      title: "// Pilot systems",
      logo: "<svg viewBox=\"0 0 52 52\" width=\"52\" height=\"52\" fill=\"none\" stroke=\"#ffb000\" stroke-width=\"2\"><circle cx=\"26\" cy=\"26\" r=\"15\"/><circle cx=\"26\" cy=\"26\" r=\"3\" fill=\"#ffb000\"/><path d=\"M26 4v10M26 38v10M4 26h10M38 26h10\"/><path d=\"M6 6h8M6 6v8M46 6h-8M46 6v8M6 46h8M6 46v-8M46 46h-8M46 46v-8\" stroke=\"#46ff9a\"/></svg>",
      deco: "<div class=\"ticks\"></div>",
      hud: "<div class=\"radar\"><svg viewBox=\"0 0 64 64\" width=\"64\" height=\"64\" fill=\"none\" stroke=\"#ffb000\" stroke-opacity=\".7\"><circle cx=\"32\" cy=\"32\" r=\"30\"/><circle cx=\"32\" cy=\"32\" r=\"20\"/><circle cx=\"32\" cy=\"32\" r=\"10\"/><path d=\"M32 2v60M2 32h60\" stroke-opacity=\".35\"/></svg><i class=\"sweep\"></i><b class=\"sk-hud1\"></b><b class=\"sk-hud2\"></b><b class=\"sk-hud3 f\"></b></div> <dl class=\"readout\"><div><dt>SYS</dt><dd class=\"g\">NOMINAL</dd></div><div><dt>LINK</dt><dd>3/3</dd></div><div><dt>CABS</dt><dd>2/4</dd></div><div><dt>PING</dt><dd>38<small>ms</small></dd></div></dl>",
      sidedeco: "",
    },
    frame: {
      title: "Pilot frame",
      logo: "<svg viewBox=\"0 0 52 52\" width=\"52\" height=\"52\"><path d=\"M26 2 L31 20 L26 50 L21 20Z\" fill=\"#f6f7fa\" stroke=\"#9aa0ad\"/><path d=\"M26 8 L28.5 20 L26 42 L23.5 20Z\" fill=\"#ff1e3c\" class=\"sk-logo1\"/> <path d=\"M8 34 L20 28 L22 34 L10 40Z M44 34 L32 28 L30 34 L42 40Z\" fill=\"#e8eaef\" stroke=\"#9aa0ad\"/><path d=\"M12 35l8-4M40 35l-8-4\" stroke=\"#ff1e3c\" stroke-width=\"1.6\"/></svg>",
      deco: "<svg class=\"frame-lines frame-lines-top\" viewBox=\"0 0 1280 20\" preserveAspectRatio=\"none\"><path d=\"M600 5 H800 L808 12 H880\"/><path d=\"M1000 5 H1180 L1188 12 H1280\"/></svg><svg class=\"frame-lines frame-lines-bot\" viewBox=\"0 0 1280 20\" preserveAspectRatio=\"none\"><path d=\"M0 14 H300 L308 7 H560 L567 14 H940 L947 7 H1280\"/></svg>",
      hud: "",
      sidedeco: "<svg class=\"side-lines\" viewBox=\"0 0 264 800\" preserveAspectRatio=\"none\"><path d=\"M252 0 V120 L240 140 V400 L252 420 V800\"/><path d=\"M240 260 H222 L214 268\"/><path d=\"M252 600 H230 L222 592\"/></svg>",
    },
    neo: {
      title: "Command",
      logo: "<svg viewBox=\"0 0 52 52\" width=\"52\" height=\"52\"><defs><linearGradient id=\"sk-neo-gd\" x1=\"0\" y1=\"0\" x2=\"1\" y2=\"1\"><stop offset=\"0\" stop-color=\"#fff0b8\"/><stop offset=\".45\" stop-color=\"#d9a740\"/><stop offset=\"1\" stop-color=\"#7a5518\"/></linearGradient> <linearGradient id=\"sk-neo-rb\" x1=\"0\" y1=\"0\" x2=\"1\" y2=\"1\"><stop offset=\"0\" stop-color=\"#c3172c\"/><stop offset=\".5\" stop-color=\"#6e0a16\"/><stop offset=\"1\" stop-color=\"#2a0308\"/></linearGradient></defs> <path d=\"M26 1 L51 26 L26 51 L1 26Z\" fill=\"url(#sk-neo-gd)\"/><path d=\"M26 6 L46 26 L26 46 L6 26Z\" fill=\"#1a0306\"/><path d=\"M26 9 L43 26 L26 43 L9 26Z\" fill=\"url(#sk-neo-rb)\"/> <path d=\"M26 9 L26 43 M9 26 L43 26\" stroke=\"#ff6a7a\" stroke-opacity=\".35\"/><path d=\"M26 14 L33 26 L26 38 L19 26Z\" fill=\"none\" stroke=\"url(#sk-neo-gd)\" stroke-width=\"1.6\"/><circle cx=\"26\" cy=\"26\" r=\"2.4\" fill=\"#ffe7a0\"/></svg>",
      deco: "<div class=\"trim\"></div>",
      hud: "",
      sidedeco: "<div class=\"side-trim\"></div>",
    },
  },
};
