#!/usr/bin/env python3
"""Builds the bundled CJK font subsets for the web UI (wwwroot/fonts/cjk/).

Chinese (Traditional / Simplified) and Korean text is drawn with Noto Sans TC / SC / KR (SIL Open Font License 1.1),
cut down to exactly the characters in that language's string table, at Regular (400) and Bold (700), as woff2.
Japanese uses the already bundled M PLUS 1p. Anything outside a subset (player names, strings added later) falls
back to the system's CJK fonts (see i18n.css), so a missing glyph never shows as a box when Windows has its fonts.

  pip install fonttools brotli
  # Variable fonts from https://github.com/google/fonts/tree/main/ofl/notosans{tc,sc,kr}
  python3 tools/i18n/build-fonts.py /path/to/fonts     # folder with NotoSansTC[wght].ttf, NotoSansSC[wght].ttf,
                                                       # NotoSansKR[wght].ttf and OFL.txt
Also writes fonts/cjk/coverage.json (the characters each subset was built for), which the tests use to check that a
table edit didn't add characters the subset lacks; re-run this script after translating new strings.
"""
import json, sys, pathlib, io
from fontTools.ttLib import TTFont
from fontTools.varLib import instancer
from fontTools import subset

ROOT = pathlib.Path(__file__).resolve().parents[2]
WWW = ROOT / "src/Exvs2.CardServer/Web/wwwroot"
OUT = WWW / "fonts/cjk"
SRC = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "/tmp/i18n-tools/fonts")
FONTS = {"zh-Hant": "TC", "zh-Hans": "SC", "ko": "KR"}
# Always in: CJK / fullwidth punctuation and symbols the tables or the UI may use.
EXTRA = "　、。，．・：；？！「」『』（）〔〕［］｛｝〈〉《》【】〜～…‥—–―‐／＼＋－＝＜＞％＆＊＃＠￥・·“”‘’→←↑↓✓✕"

def needed(text):
    # Latin, digits and ASCII punctuation come from "EXVS2 Latin" (M PLUS 1p); only the rest goes in the subset.
    return sorted({c for c in text if ord(c) > 0x24F and not c.isspace()} | set(EXTRA))

def build(loc, tag, chars):
    src = SRC / f"NotoSans{tag}[wght].ttf"
    sizes = {}
    for name, wght in (("Regular", 400), ("Bold", 700)):
        f = TTFont(src)
        f = instancer.instantiateVariableFont(f, {"wght": wght})
        opts = subset.Options()
        opts.flavor = "woff2"
        opts.layout_features = ["kern", "liga", "locl", "vert", "palt", "halt", "ccmp", "ljmo", "vjmo", "tjmo"]
        opts.name_IDs = ["*"]; opts.name_legacy = True; opts.name_languages = ["*"]
        opts.notdef_outline = True; opts.hinting = False; opts.desubroutinize = True
        sub = subset.Subsetter(opts)
        sub.populate(unicodes=[ord(c) for c in chars])
        sub.subset(f)
        out = OUT / f"NotoSans{tag}-Sub-{name}.woff2"
        f.flavor = "woff2"; f.save(out)
        sizes[name] = out.stat().st_size
    return sizes

def main():
    OUT.mkdir(parents=True, exist_ok=True)
    cov = {}
    for loc, tag in FONTS.items():
        text = "".join(json.loads((WWW / f"i18n/{loc}.json").read_text(encoding="utf-8")).values())
        chars = needed(text)
        sizes = build(loc, tag, chars)
        cov[loc] = "".join(chars)
        print(f"{loc}: {len(chars)} characters, Regular {sizes['Regular']/1024:.0f} KB, Bold {sizes['Bold']/1024:.0f} KB")
    (OUT / "coverage.json").write_text(json.dumps(cov, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    lic = (SRC / "OFL.txt").read_text(encoding="utf-8")
    (OUT / "OFL-Noto.txt").write_text(
        "Noto Sans TC / SC / KR subsets (NotoSans{TC,SC,KR}-Sub-*.woff2), cut from the Google Fonts variable fonts by\n"
        "tools/i18n/build-fonts.py. Reserved Font Name: none. Modified version (subset and instanced at wght 400 / 700).\n\n" + lic,
        encoding="utf-8")

main()
