"use strict";
// [2026-12-08] Shared picture paths for the pictures a player imported from their own card server files
// (Settings > Image source > Import pictures). Nothing is bundled: every path is served at runtime by /api/img from the
// imported copy or the live image folder, and a missing picture falls back to text.
//
//   window.exvs2CardPics.paths.playerLevel(level)   -> ["/api/img/player_level/0/<level>.webp"]         level 1..1000
//   window.exvs2CardPics.paths.badge(id)            -> ["/api/img/Badge/<id>.png", "/api/img/badges/<id>.webp"]  (two pack layouts)
//   window.exvs2CardPics.paths.cost(cost)           -> ["/api/img/cost/<cost>.webp"]                   cost 1500/2000/2500/3000
//   window.exvs2CardPics.paths.mastery(id)          -> ["/api/img/mastery/mobile_suit/<id>.webp"]      mastery id 0..22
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
      return [url(`player_level/${v}/${n}.webp`)];
    },
    badge(id) {
      const n = int(id);
      if (!(n > 0)) return [];
      return [url(`Badge/${n}.png`), url(`badges/${n}.webp`)];
    },
    cost(cost) {
      const n = int(cost);
      return COSTS.includes(n) ? [url(`cost/${n}.webp`)] : [];
    },
    mastery(id) {
      const n = int(id);
      return n >= 0 && n <= 22 ? [url(`mastery/mobile_suit/${n}.webp`)] : [];
    },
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

  window.exvs2CardPics = { paths, pic, masteryRowForUses, masteryIdForUses, KINDS: ["playerLevel", "badge", "cost", "mastery"] };
})();
