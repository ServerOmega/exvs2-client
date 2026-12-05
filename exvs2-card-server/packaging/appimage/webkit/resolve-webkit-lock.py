#!/usr/bin/env python3
"""Regenerate webkit-bundle.lock: the exact Debian 12 (bookworm) packages the AppImage bundles for WebKitGTK.

Maintainer tool, not part of the build: run it when the pinned WebKitGTK should move (security updates), review the
diff, commit the new lock. The build (bundle-webkit.sh) only downloads what the lock names and checks every SHA-256.

  python3 resolve-webkit-lock.py [SNAPSHOT_TIMESTAMP]        e.g. 20261201T000000Z

It reads the bookworm, bookworm-updates and bookworm-security package indexes from snapshot.debian.org at that
timestamp, takes the newest version of each package, and follows Depends (first alternative) from libwebkit2gtk-4.1-0
and libjavascriptcoregtk-4.1-0. Data-only packages the window never reads (Perl, dictionaries, ISO codes, XKB data, MIME
database, icon themes) are skipped too. Packages that must come from the user's PC are never followed or bundled: glibc and the
GCC runtime, the GL / EGL / GBM / DRM / Vulkan / Mesa stack (GPU drivers), X11 / xcb / Wayland client libraries, fontconfig
and FreeType, udev / systemd / SELinux. Debian 12 (glibc 2.36) is the oldest base on purpose: the AppImage then runs on
any distro with glibc 2.36 or newer. Python standard library only.
"""
import lzma, re, subprocess, sys, urllib.request

SNAP = sys.argv[1] if len(sys.argv) > 1 else "20261201T000000Z"
BASE = "https://snapshot.debian.org/archive/%s/" + SNAP + "/"
INDEXES = [("debian", "bookworm"), ("debian", "bookworm-updates"), ("debian-security", "bookworm-security")]
ROOTS = ["libwebkit2gtk-4.1-0", "libjavascriptcoregtk-4.1-0"]

# Never bundled: these belong to the user's PC (drivers, display server, C runtime, fonts, session services).
EXCLUDE = re.compile(r"""^(
  libc6|libc-bin|libgcc-s1|libstdc\+\+6|gcc-1\d-base|libc6-dev|
  libgl1|libglx0|libegl1|libgles2|libgles1|libopengl0|libglvnd0|libglx-mesa0|libgl1-mesa-dri|libegl-mesa0|libgbm1|libglapi-mesa|
  libdrm[0-9a-z-]*|libvulkan1|mesa-[a-z0-9-]+|libllvm\d+|
  libx11-6|libx11-xcb1|libx11-data|libxau6|libxdmcp6|libxcb[0-9a-z-]*|libx(ext|render|randr|i|fixes|cursor|composite|damage|inerama|tst|ss|t|mu|xf86vm|shmfence|res|v)[0-9]*|libice6|libsm6|x11-common|
  libwayland-[a-z0-9-]+|
  libfontconfig1|fontconfig-config|fontconfig|libfreetype6|fonts-[a-z0-9-]+|
  libudev1|libsystemd0|libselinux1|init-system-helpers|debconf|dpkg|
  libnvidia[a-z0-9-]*|nvidia-[a-z0-9-]*|
  libasound2-data|libpulse0|libpipewire-0\.3-0|libjack[a-z0-9-]*|
  adwaita-icon-theme|gtk-update-icon-cache|libgtk-3-bin|dconf-gsettings-backend|dconf-service|libdconf1|gsettings-desktop-schemas|
  xdg-desktop-portal[a-z0-9-]*|bubblewrap|xdg-dbus-proxy|libwebkit2gtk-4\.1-dev|ca-certificates|openssl|
  gstreamer1\.0-[a-z0-9-]+|perl-base|libtext-iconv-perl|emacsen-common|dictionaries-common|hunspell-en-us|iso-codes|xkb-data|shared-mime-info|libcap2-bin|hicolor-icon-theme
)$""", re.X)

def fetch_index(archive, suite):
    url = BASE % archive + "dists/%s/main/binary-amd64/Packages.xz" % suite
    print("index", url, file=sys.stderr)
    data = lzma.decompress(urllib.request.urlopen(url, timeout=300).read()).decode("utf-8", "replace")
    return [p for p in data.split("\n\n") if p.strip()], archive

def parse(stanza):
    d, key = {}, None
    for line in stanza.split("\n"):
        if line[:1] in " \t" and key:
            d[key] += "\n" + line
        elif ":" in line:
            key, v = line.split(":", 1)
            d[key] = v.strip()
    return d

def vgt(a, b):
    return subprocess.call(["dpkg", "--compare-versions", a, "gt", b]) == 0

pkgs, provides = {}, {}
for archive, suite in INDEXES:
    stanzas, archive = fetch_index(archive, suite)
    for s in stanzas:
        d = parse(s)
        if d.get("Architecture") not in ("amd64", "all"):
            continue
        d["_archive"] = archive
        n = d["Package"]
        if n not in pkgs or vgt(d["Version"], pkgs[n]["Version"]):
            pkgs[n] = d
for n, d in pkgs.items():
    for alt in (d.get("Provides") or "").split(","):
        alt = alt.strip().split(" ")[0]
        if alt:
            provides.setdefault(alt, []).append(n)

def deps(d):
    out = []
    for field in ("Pre-Depends", "Depends"):
        for group in (d.get(field) or "").split(","):
            group = group.strip()
            if group:
                out.append([re.sub(r"[ (:].*", "", a.strip()) for a in group.split("|")])
    return out

chosen, skipped, queue = {}, set(), list(ROOTS)
while queue:
    n = queue.pop(0)
    if n in chosen or n in skipped:
        continue
    if EXCLUDE.match(n):
        skipped.add(n); continue
    if n not in pkgs:
        cands = provides.get(n, [])
        if not cands:
            print("unresolved:", n, file=sys.stderr); continue
        queue.append(cands[0]); continue
    chosen[n] = pkgs[n]
    for group in deps(pkgs[n]):
        for alt in group:
            if EXCLUDE.match(alt):
                skipped.add(alt); break
            if alt in pkgs or alt in provides:
                queue.append(alt); break

with open("webkit-bundle.lock", "w") as f:
    f.write("# Debian 12 (bookworm) packages bundled for WebKitGTK in the AppImage. Generated by resolve-webkit-lock.py, do not edit.\n")
    f.write("# snapshot %s\n# name\tversion\tsize\tsha256\turl\n" % SNAP)
    for n in sorted(chosen):
        d = chosen[n]
        url = BASE % d["_archive"] + d["Filename"]
        f.write("%s\t%s\t%s\t%s\t%s\n" % (n, d["Version"], d["Size"], d["SHA256"], url))
print("%d packages, %.1f MB compressed; left to the host: %s" % (
    len(chosen), sum(int(d["Size"]) for d in chosen.values()) / 1e6, ", ".join(sorted(skipped))), file=sys.stderr)
