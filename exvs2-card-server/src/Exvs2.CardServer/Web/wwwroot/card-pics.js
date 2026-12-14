"use strict";
// [2026-12-08] Shared picture paths for the pictures a player imported from their own card server files
// (Settings > Image source > Import pictures). Nothing is bundled: every path is served at runtime by /api/img from the
// imported copy or the live image folder, and a missing picture falls back to text.
//
//   window.exvs2CardPics.paths.playerLevel(level)   -> ["/api/img/player_level/0/<level>.webp", "/api/img/player_level/<level>.webp"]  level 1..1000
//   window.exvs2CardPics.paths.badge(id)            -> ["/api/img/Badge/<id>.png", "/api/img/badges/<id>.webp", "/api/img/badge/<id>.webp"]  (pack layouts)
//   window.exvs2CardPics.paths.cost(cost)           -> ["/api/img/cost/<cost>.webp", "/api/img/common/cost/<cost>.webp"]  cost 1500/2000/2500/3000
//   window.exvs2CardPics.paths.mastery(id)          -> ["/api/img/mastery/mobile_suit/<id>.webp", "/api/img/mobilesuit/mastery/<id>.webp"]  mastery id 0..22
//   window.exvs2CardPics.paths.suit(id)             -> ["/api/img/mobile_suits/<id>.webp", "/api/img/mobilesuit/<id>_0.webp"]
//   window.exvs2CardPics.paths.navigator(id, costume) -> ["/api/img/navis/<id>.webp" or "navis/<id>_<costume>.webp", the same under navigators/]
//   window.exvs2CardPics.paths.title(id)            -> ["/api/img/titles/<id>.webp", "/api/img/title/texts/<id>.webp"]
//   window.exvs2CardPics.paths.forPath(rel)         -> the /api/img paths to try for an older-layout relative path (rel, then the 1.13.5 layout)
// [2026-12-13 picture packs] Each list tries the earlier pack layout first, then the 1.13.5 layout. The server also maps
// between the two layouts, so pages that ask for one path still find the picture in either pack.
//   window.exvs2CardPics.masteryIdForUses(uses, rows) -> mastery id for a suit's usage count, from data/mastery/MobileSuitFamiliarity.json
//   window.exvs2CardPics.pic(kind, id, text, opts)  -> <img> that tries each path in turn, then becomes a text tile with `text`
//   window.exvs2CardPics.KINDS                      -> ["playerLevel", "badge", "cost", "mastery"]
(() => {
  const int = v => { const n = Number(v); return Number.isInteger(n) ? n : NaN; };
  const url = rel => "/api/img/" + rel;
  const COSTS = [1500, 2000, 2500, 3000];

  const paths = {
    playerLevel(level, variant) {
      const n = int(level), v = variant == null ? 0 : int(variant);
      if (!(n >= 1 && n <= 1000) || !(v >= 0 && v <= 1000)) return [];
      return [url(`player_level/${v}/${n}.webp`), url(`player_level/${n}.webp`)];
    },
    badge(id) {
      const n = int(id);
      if (!(n > 0)) return [];
      return [url(`Badge/${n}.png`), url(`badges/${n}.webp`), url(`badge/${n}.webp`)];
    },
    cost(cost) {
      const n = int(cost);
      return COSTS.includes(n) ? [url(`cost/${n}.webp`), url(`common/cost/${n}.webp`)] : [];
    },
    mastery(id) {
      const n = int(id);
      return n >= 0 && n <= 22 ? [url(`mastery/mobile_suit/${n}.webp`), url(`mobilesuit/mastery/${n}.webp`)] : [];
    },
    suit(id) {
      const n = int(id);
      return n > 0 ? [url(`mobile_suits/${n}.webp`), url(`mobilesuit/${n}_0.webp`)] : [];
    },
    navigator(id, costume) {
      const n = int(id), c = costume == null ? null : int(costume);
      if (!(n > 0)) return [];
      if (c == null) return [url(`navis/${n}.webp`), url(`navigators/${n}_0.webp`)];
      if (!(c >= 0)) return [];
      return [url(`navis/${n}_${c}.webp`), url(`navigators/${n}_${c}.webp`)];
    },
    title(id) {
      const n = int(id);
      return n > 0 ? [url(`titles/${n}.webp`), url(`title/texts/${n}.webp`)] : [];
    },
  };

  // Older-layout relative path -> the paths to try, older layout first. Unknown shapes give just the path itself.
  const shapes = [
    [/^mobile_suits\/(\d+)\.webp$/i, m => paths.suit(m[1])],
    [/^navis\/(\d+)\.webp$/i, m => paths.navigator(m[1])],
    [/^navis\/(\d+)_(\d+)\.webp$/i, m => paths.navigator(m[1], m[2])],
    [/^titles\/(\d+)\.webp$/i, m => paths.title(m[1])],
    [/^ms_skins\/(\d+_\d+)\.webp$/i, m => [url(m[0]), url("mobilesuit/skins/" + m[1] + ".webp")]],
  ];
  paths.forPath = rel => {
    const r = String(rel || "");
    for (const [re, f] of shapes) { const m = re.exec(r); if (m) { const list = f(m); if (list.length) return list; } }
    return [url(r)];
  };

  /** The mastery row for a usage count: the row with the highest MinimumPoint that the count reaches. The last list entry
   *  is a filler row past MASTER, so it is not used. Returns the row, or null when the list isn't available. */
  function masteryRowForUses(uses, rows) {
    const n = Number(uses);
    if (!Array.isArray(rows) || rows.length === 0 || !Number.isFinite(n) || n < 0) return null;
    // The list's last entry is a filler row past MASTER (★0 at 10000 in the imported list): stop at MASTER.
    const all = rows.filter(r => r && Number.isFinite(Number(r.MinimumPoint)));
    const master = all.findIndex(r => Number(r.Level) === 99 || String(r.Description || "").toUpperCase() === "MASTER");
    const list = master >= 0 ? all.slice(0, master + 1) : all;
    let best = null;
    for (const r of list) if (Number(r.MinimumPoint) <= n && (best === null || Number(r.MinimumPoint) > Number(best.MinimumPoint))) best = r;
    return best;
  }
  const masteryIdForUses = (uses, rows) => { const r = masteryRowForUses(uses, rows); return r ? Number(r.Id ?? r.ID ?? 0) : null; };

  /** <img> trying the kind's paths in order; when none can be shown it is replaced by a text tile with the same words. */
  function pic(kind, id, text, opts) {
    opts = opts || {};
    const list = (paths[kind] ? paths[kind](id, opts.variant) : []).slice();
    const label = text == null ? "" : String(text);
    const tile = () => {
      const t = document.createElement("span");
      t.className = "oe-tile cardpic-tile cardpic-" + kind;
      t.textContent = label;
      if (!label) t.hidden = true;   // the caller shows its own text: no empty dashed box
      return t;
    };
    if (!list.length) return tile();
    const img = document.createElement("img");
    img.className = "oe-pic cardpic cardpic-" + kind;
    img.alt = label; img.title = label;
    img.loading = "lazy"; img.decoding = "async";
    if (opts.width) { img.style.maxWidth = opts.width + "px"; img.style.width = "100%"; }
    let i = 0;
    img.addEventListener("error", () => {
      i++;
      if (i < list.length) img.src = list[i];
      else img.replaceWith(tile());
    });
    img.src = list[0];
    return img;
  }

  window.exvs2CardPics = { paths, pic, masteryRowForUses, masteryIdForUses, KINDS: ["playerLevel", "badge", "cost", "mastery", "suit", "navigator", "title"] };
})();
