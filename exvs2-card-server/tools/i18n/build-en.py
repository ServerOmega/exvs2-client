#!/usr/bin/env python3
"""Builds the English string table (wwwroot/i18n/en.json) from the web UI's HTML, JS and the server's ApiException
messages. Existing keys keep their names, so re-running only adds new strings and lists removed ones.
Usage: python3 tools/i18n/build-en.py [--write]
Hand keys: i18n.* and extra.* are never removed; add them to en.json directly.
   (needs beautifulsoup4; JS via tools/i18n/extract-js.js + acorn)"""
import json, os, re, subprocess, sys, hashlib
from pathlib import Path
from bs4 import BeautifulSoup, Comment

ROOT = Path(__file__).resolve().parents[2]
WWW = ROOT / "src/Exvs2.CardServer/Web/wwwroot"
EN = WWW / "i18n/en.json"
SKIP_HTML = {"anim-preview.html"}

def norm(s): return re.sub(r"\s+", " ", s).strip()

css_words = set()
for f in WWW.glob("*.css"):
    css_words |= set(re.findall(r"\.([A-Za-z_][\w-]*)", f.read_text(encoding="utf-8")))
for f in WWW.glob("*.html"):
    for m in re.findall(r'class="([^"]*)"', f.read_text(encoding="utf-8")): css_words |= set(m.split())
TAGS = set("a b i p div span li ul ol tr td th table tbody thead button input select option label form h1 h2 h3 h4 section details summary small strong em code pre img dialog nav aside main footer header br hr textarea fieldset legend kbd svg path".split())

def is_ui(t):
    s = norm(re.sub(r"\{\d+\}", " ", t))
    letters = re.findall(r"[A-Za-z]", s)
    if len(letters) < 2: return False
    if re.match(r"^(/|https?:|#|\.|data:|\w+://)", s) or "=>" in s or "${" in s: return False
    if re.search(r"[{}]|^\w[\w-]*:\s*[\w#.-]+;?$|(^|;)\s*[a-z-]+\s*:\s*[^;]+;", s): return False   # css / code
    if ";" in s and not re.search(r"[A-Za-z]{2,} [A-Za-z]{2,}", s): return False
    if " " not in s and "/" in s: return False                                   # paths and file names
    if re.fullmatch(r"#?[0-9a-fA-F]{3,8}", s): return False
    if re.fullmatch(r"[\w.\-]+\.(json|js|css|html|ini|exe|dll|log|db|txt|png|webp|zip)", s, re.I): return False
    toks = s.split()
    if all(w in css_words or w in TAGS or re.fullmatch(r"[a-z][a-z0-9_-]*", w) and len(toks) == 1 for w in toks): return False
    if len(toks) == 1 and not re.match(r"[A-Z]", s) and not re.search(r"[’'.!?…]", s): return False
    if re.fullmatch(r"[a-z]{1,6}", s): return False
    if re.fullmatch(r"(i18n|extra|common)\.[a-z0-9_.]+", s): return False        # a data-i18n key name, not text
    if re.fullmatch(r"(GET|POST|PUT|DELETE|Content-Type|X-Requested-With|application/json)", s): return False
    if re.search(r"\b(querySelector|innerHTML|textContent)\b", s): return False
    if re.fullmatch(r"[MmLlHhVvCcSsQqTtAaZz0-9 .,\-]+", s) and re.search(r"\d", s): return False   # svg path data
    return True

TAG_RE = re.compile(r"<(?:%s)(?:\s[^<>]*)?/?>|</(?:%s)>" % ("|".join(sorted(TAGS)), "|".join(sorted(TAGS))))

def html_fragment(s):
    """Text nodes and labelled attributes inside an HTML string a script assigns (innerHTML templates)."""
    soup = BeautifulSoup(s, "html.parser")
    out = []
    for t in soup.find_all(string=True):
        if isinstance(t, Comment) or t.parent.name in ("script", "style"): continue
        v = norm(t)
        if v and re.search(r"[A-Za-z]{2}", v): out.append(v)
    for e in soup.find_all(True):
        for a in ("title", "placeholder", "aria-label", "alt", "label"):
            if e.get(a) and re.search(r"[A-Za-z]{2}", e[a]): out.append(norm(e[a]))
    return out

def html_strings():
    out = []
    for f in sorted(WWW.glob("*.html")):
        if f.name in SKIP_HTML: continue
        soup = BeautifulSoup(f.read_text(encoding="utf-8"), "html.parser")
        for t in soup.find_all(string=True):
            if t.parent.name in ("script", "style") or isinstance(t, Comment): continue
            if t.find_parent(attrs={"translate": "no"}) or t.find_parent(attrs={"data-no-i18n": True}): continue
            s = norm(t)
            if t.parent.name == "title": s = s.split(" · ")[0]
            if s and re.search(r"[A-Za-z]{2}", s): out.append((f.name, s))
        for e in soup.find_all(True):
            for a in ("title", "placeholder", "aria-label", "alt", "label"):
                if e.get(a) and re.search(r"[A-Za-z]{2}", e[a]): out.append((f.name, norm(e[a])))
    return out

def js_strings():
    env = dict(os.environ); env["NODE_PATH"] = env.get("NODE_PATH", "/tmp/i18n-tools/node_modules")
    r = subprocess.run(["node", str(ROOT / "tools/i18n/extract-js.js"), str(WWW)], capture_output=True, text=True, env=env, check=True)
    out = []
    for line in r.stdout.splitlines():
        if not line.strip(): continue
        o = json.loads(line); s = norm(o["text"])
        if TAG_RE.search(s):
            for v in html_fragment(re.sub(r"\{\d+\}", "", s) if "{" in s else s):
                if is_ui(v) or re.fullmatch(r"[A-Z][\w ()/.%+-]*", v): out.append((o["file"], v))
            continue
        if is_ui(s): out.append((o["file"], s))
    return out

UI_CS = {"ClientRuntime.cs", "LmModule.cs", "SetupWizard.cs", "TestMenuOptions.cs", "PresenceText.cs", "RestartRisk.cs", "SeatRestart.cs", "LmSettingsPreview.cs",
         # Status, labels and notes the pages show as sent (binds, exe patches, hook DLL switches, replays).
         "ClientBinds.cs", "InputBinds.cs", "InputBindsService.cs", "GameFolderService.cs", "ExePatchService.cs", "HookDllSettings.cs", "ReplayStore.cs", "ExactExeRunning.cs", "CabFileIo.cs"}

def cs_strings():
    out = []
    for f in sorted((ROOT / "src").rglob("*.cs")):
        if "/obj/" in str(f) or "/bin/" in str(f): continue
        src = f.read_text(encoding="utf-8")
        for m in re.finditer(r'ApiException\(\s*\d+\s*,\s*"[^"]*"\s*,\s*(\$?)"((?:[^"\\]|\\.)*)"\s*\)', src):
            s = m.group(2).replace('\\"', '"').replace("\\n", " ")
            if m.group(1):
                i = 0
                def rep(_):
                    nonlocal i; i += 1; return "{%d}" % (i - 1)
                s = re.sub(r"\{[^{}]+\}", rep, s)
            s = norm(s)
            if is_ui(s): out.append(("server", s))
        # Status and check texts the pages show as they come (LM state, restart checks, Setup steps, cab settings).
        if f.name in UI_CS:
            for line in src.split("\n"):
                st = line.strip()
                if st.startswith("//") or re.search(r"\bLog\.(Info|Warn|Error|Debug)|Console\.|_log\.|\bTrace\(", st): continue
                for m in re.finditer(r'(\$?)"((?:[^"\\]|\\.){4,})"', line):
                    s = m.group(2).replace('\\"', '"')
                    if not re.match(r"[A-Z][A-Za-z]", s) or re.search(r"/api/|\\\\", s): continue
                    if m.group(1):
                        i = 0
                        def rep2(_):
                            nonlocal i; i += 1; return "{%d}" % (i - 1)
                        s = re.sub(r"\{[^{}]+\}", rep2, s)
                    s = norm(s)
                    if is_ui(s) and (" " in s or len(s) > 3): out.append(("server", s))
    return out

def slug(s):
    w = re.findall(r"[A-Za-z0-9]+", re.sub(r"\{\d+\}", " x ", s).lower())[:5]
    return "_".join(w) or "s"

def main():
    old = json.loads(EN.read_text(encoding="utf-8")) if EN.exists() else {}
    hand = lambda k: k.startswith(("i18n.", "extra."))
    by_text = {v: k for k, v in old.items() if not hand(k)}
    found = {}
    for file, s in html_strings() + js_strings() + cs_strings():
        found.setdefault(s, set()).add(file.rsplit(".", 1)[0])
    # Hand-written keys stay: i18n.* (picker, notice) and extra.* (texts the scripts assemble from pieces the
    # extractor can't see as one string, e.g. "{0} running" or "{0} free seats").
    new = {k: v for k, v in old.items() if hand(k)}
    used = set(new)
    for s in sorted(found, key=lambda x: (sorted(found[x])[0], x)):
        if s in by_text: k = by_text[s]
        else:
            pre = "common" if len(found[s]) > 1 else sorted(found[s])[0]
            k = f"{pre}.{slug(s)}"
            if k in used or k in old: k += "_" + hashlib.sha1(s.encode()).hexdigest()[:4]
        used.add(k); new[k] = s
    gone = [k for k in old if k not in new]
    print(f"{len(new)} strings ({len(new) - len(old) + len(gone)} new, {len(gone)} no longer found)")
    for k in gone: print("  gone:", k, "=", old[k][:80])
    if "--write" in sys.argv:
        EN.parent.mkdir(exist_ok=True)
        EN.write_text(json.dumps(dict(sorted(new.items())), ensure_ascii=False, indent=1) + "\n", encoding="utf-8")

main()
