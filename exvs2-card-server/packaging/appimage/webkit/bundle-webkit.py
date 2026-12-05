#!/usr/bin/env python3
"""Put WebKitGTK into the AppImage's AppDir, so the Client's own window works on a PC that has no WebKitGTK.

  bundle-webkit.py APPDIR [--lock webkit-bundle.lock] [--cache DIR] [--keep-work]

What it does (Python standard library, plus patchelf):
  1. Downloads the Debian 12 (bookworm) packages named in webkit-bundle.lock, every one checked against its SHA-256.
     Debian 12 is the glibc 2.36 baseline: the libraries then run on any distro with glibc 2.36 or newer.
  2. Unpacks them and copies only what the window needs into APPDIR/usr/lib/exvs2-webkit/:
       lib/                                   libwebkit2gtk-4.1, libjavascriptcoregtk-4.1, GTK 3 and their other libraries
       lib/gio/modules/                       GIO modules (TLS, proxy)
       libexec/webkit2gtk-4.1/                WebKitWebProcess, WebKitNetworkProcess, and injected-bundle/
  3. Sets every library's and helper's RPATH to its own folder with patchelf. Nothing is added to LD_LIBRARY_PATH, so
     the games, Proton, gamescope and the browser the Client starts never see these libraries.
  4. Checks that every library a bundled file needs is either bundled or on the short list of things the PC provides
     (glibc, GCC runtime, the GPU / GL / EGL / GBM stack, X11 and Wayland, fontconfig, FreeType). Fails if not.
  5. Writes APPDIR/usr/lib/exvs2-webkit/bundle.json (the Client reads it) and the license texts and source pointers
     (APPDIR/usr/share/licenses/exvs2-client/webkit/).
Never bundled: glibc, libstdc++, GPU drivers, Mesa, libGL / libEGL / libgbm / libdrm / Vulkan, X11 / Wayland libraries.
At run time the Client prefers the PC's own WebKitGTK when it has one (see LinuxBundledWebKit in the Client).
"""
import argparse, glob, io, json, lzma, os, re, shutil, stat, subprocess, sys, tarfile, urllib.request, hashlib

HERE = os.path.dirname(os.path.abspath(__file__))
MULTIARCH = "x86_64-linux-gnu"

# Needed by bundled files but supplied by the PC (see EXCLUDE in resolve-webkit-lock.py).
HOST_OK = re.compile(r"""^(
  ld-linux-x86-64\.so\.2|linux-vdso\.so\.1|libc\.so\.6|libm\.so\.6|libdl\.so\.2|libpthread\.so\.0|librt\.so\.1|libutil\.so\.1|
  libresolv\.so\.2|libnsl\.so\.1|libanl\.so\.1|libgcc_s\.so\.1|libstdc\+\+\.so\.6|
  libGL\.so\.1|libGLX\.so\.0|libGLdispatch\.so\.0|libEGL\.so\.1|libGLESv2\.so\.2|libGLESv1_CM\.so\.1|libOpenGL\.so\.0|libgbm\.so\.1|
  libdrm[a-z_-]*\.so\.\d+|libvulkan\.so\.1|
  libX[a-zA-Z0-9-]*\.so\.\d+|libxcb[a-z0-9-]*\.so\.\d+|libwayland-[a-z-]+\.so\.\d+|libICE\.so\.6|libSM\.so\.6|
  libfontconfig\.so\.1|libfreetype\.so\.6|libudev\.so\.1|libsystemd\.so\.0|libselinux\.so\.1
)$""", re.X)


def sh(*a, **k):
    return subprocess.run(a, check=True, capture_output=True, text=True, **k).stdout


def find_patchelf(cache):
    p = shutil.which("patchelf")
    if p:
        return p
    venv = os.path.join(cache, "patchelf-venv")
    exe = os.path.join(venv, "bin", "patchelf")
    if not os.path.exists(exe):
        print("patchelf not found; installing it into", venv, "(pip, user space)", file=sys.stderr)
        subprocess.run([sys.executable, "-m", "venv", venv], check=True)
        subprocess.run([os.path.join(venv, "bin", "pip"), "-q", "install", "patchelf==0.19.3.0"], check=True)
    return exe


def read_lock(path):
    rows = []
    for line in open(path, encoding="utf-8"):
        if line.startswith("#") or not line.strip():
            continue
        n, v, size, sha, url = line.rstrip("\n").split("\t")
        rows.append(dict(name=n, version=v, size=int(size), sha=sha, url=url))
    return rows


def snapshot_of(path):
    for line in open(path, encoding="utf-8"):
        m = re.match(r"# snapshot (\S+)", line)
        if m:
            return m.group(1)
    return ""


def download(row, debdir):
    fn = row["url"].rsplit("/", 1)[1]
    dest = os.path.join(debdir, fn)

    def ok():
        return os.path.exists(dest) and hashlib.sha256(open(dest, "rb").read()).hexdigest() == row["sha"]
    if ok():
        return dest
    print("  downloading", fn, file=sys.stderr)
    urls = [row["url"]]
    # Current-mirror fallback only helps while this exact version is still the newest one.
    m = re.search(r"/pool/(.*)$", row["url"])
    if m:
        urls.append("https://deb.debian.org/debian/pool/" + m.group(1))
    last = None
    for u in urls:
        for _ in range(3):
            try:
                with urllib.request.urlopen(u, timeout=120) as r, open(dest + ".part", "wb") as f:
                    shutil.copyfileobj(r, f)
                os.replace(dest + ".part", dest)
                if ok():
                    return dest
                last = "SHA-256 mismatch"
            except Exception as e:  # noqa: BLE001
                last = e
    sys.exit("could not fetch %s: %s" % (fn, last))


def deb_data(path):
    """Return a TarFile of the data member of a .deb (an ar archive)."""
    blob = open(path, "rb").read()
    if blob[:8] != b"!<arch>\n":
        sys.exit(path + " is not a .deb")
    pos = 8
    while pos < len(blob):
        hdr = blob[pos:pos + 60]
        name, size = hdr[:16].decode().strip().rstrip("/"), int(hdr[48:58])
        body = blob[pos + 60:pos + 60 + size]
        pos += 60 + size + (size & 1)
        if name.startswith("data.tar"):
            if name.endswith(".xz"):
                body = lzma.decompress(body)
            elif name.endswith(".gz"):
                import gzip
                body = gzip.decompress(body)
            elif name.endswith(".tar"):
                pass
            else:
                sys.exit("%s: unsupported data member %s" % (path, name))
            return tarfile.open(fileobj=io.BytesIO(body))
    sys.exit(path + ": no data member")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("appdir")
    ap.add_argument("--lock", default=os.path.join(HERE, "webkit-bundle.lock"))
    ap.add_argument("--cache", default=os.path.join(os.environ.get("XDG_CACHE_HOME", os.path.expanduser("~/.cache")), "exvs2-client-build"))
    ap.add_argument("--keep-work", action="store_true")
    a = ap.parse_args()

    appdir = os.path.abspath(a.appdir)
    debdir = os.path.join(a.cache, "webkit-debs")
    os.makedirs(debdir, exist_ok=True)
    patchelf = find_patchelf(a.cache)
    rows = read_lock(a.lock)
    work = os.path.join(a.cache, "webkit-work")
    shutil.rmtree(work, ignore_errors=True)
    root = os.path.join(work, "root")
    os.makedirs(root)

    print("WebKitGTK bundle: %d Debian packages (snapshot %s)" % (len(rows), snapshot_of(a.lock)), file=sys.stderr)
    docs = {}
    for row in rows:
        deb = download(row, debdir)
        tf = deb_data(deb)
        pkgroot = os.path.join(root, row["name"])
        for m in tf.getmembers():
            n = m.name[2:] if m.name.startswith("./") else m.name
            keep = (re.match(r"usr/lib/%s/[^/]+$" % MULTIARCH, n) or re.match(r"lib/%s/[^/]+$" % MULTIARCH, n)
                    or re.match(r"usr/lib/%s/webkit2gtk-4\.1/(WebKit[A-Za-z]+Process|injected-bundle/[^/]+)$" % MULTIARCH, n)
                    or re.match(r"usr/lib/%s/gio/modules/[^/]+\.so$" % MULTIARCH, n)
                    or re.match(r"usr/share/doc/[^/]+/copyright$", n))
            if not keep or not (m.isfile() or m.issym()):
                continue
            m.name = n
            if m.isfile():
                m.mode = m.mode & 0o755 | 0o600
            tf.extract(m, pkgroot, filter="tar") if sys.version_info >= (3, 12) else tf.extract(m, pkgroot)
        docs[row["name"]] = os.path.join(pkgroot, "usr/share/doc", row["name"], "copyright")

    out = os.path.join(appdir, "usr/lib/exvs2-webkit")
    shutil.rmtree(out, ignore_errors=True)
    lib, libexec = os.path.join(out, "lib"), os.path.join(out, "libexec/webkit2gtk-4.1")
    for d in (lib, libexec + "/injected-bundle", lib + "/gio/modules"):
        os.makedirs(d)

    def copy(src, dst):
        if os.path.lexists(dst):
            os.unlink(dst)
        if os.path.islink(src):
            os.symlink(os.readlink(src), dst)
        else:
            shutil.copy2(src, dst)

    for row in rows:
        p = os.path.join(root, row["name"])
        for sub in ("usr/lib/" + MULTIARCH, "lib/" + MULTIARCH):
            for f in glob.glob(os.path.join(p, sub, "*")):
                if os.path.isfile(f) or os.path.islink(f):
                    if re.search(r"\.so(\.|$)", os.path.basename(f)):
                        copy(f, os.path.join(lib, os.path.basename(f)))
        w = os.path.join(p, "usr/lib/%s/webkit2gtk-4.1" % MULTIARCH)
        for f in glob.glob(w + "/WebKit*Process"):
            copy(f, os.path.join(libexec, os.path.basename(f)))
        for f in glob.glob(w + "/injected-bundle/*"):
            copy(f, os.path.join(libexec, "injected-bundle", os.path.basename(f)))
        for f in glob.glob(os.path.join(p, "usr/lib/%s/gio/modules/*.so" % MULTIARCH)):
            copy(f, os.path.join(lib, "gio/modules", os.path.basename(f)))
    for must in ("libwebkit2gtk-4.1.so.0", "libjavascriptcoregtk-4.1.so.0", "libgtk-3.so.0"):
        if not os.path.exists(os.path.join(lib, must)):
            sys.exit("bundle is missing " + must)
    for must in ("WebKitWebProcess", "WebKitNetworkProcess"):
        if not os.path.exists(os.path.join(libexec, must)):
            sys.exit("bundle is missing helper " + must)

    # RPATH: every bundled file looks in the bundle's lib folder first and in nothing set by the environment.
    elfs = []
    for dirpath, _, files in os.walk(out):
        for f in files:
            full = os.path.join(dirpath, f)
            if os.path.islink(full):
                continue
            with open(full, "rb") as fh:
                if fh.read(4) == b"\x7fELF":
                    elfs.append(full)
    sonames = set()
    for e in elfs:
        rel = os.path.relpath(lib, os.path.dirname(e))
        rpath = "$ORIGIN" + ("" if rel == "." else "/" + rel)
        sh(patchelf, "--remove-rpath", e)
        sh(patchelf, "--force-rpath", "--set-rpath", rpath, e)
        s = sh(patchelf, "--print-soname", e).strip() if e.endswith(".so") or ".so." in e else ""
        if s:
            sonames.add(s)
    for f in os.listdir(lib):
        sonames.add(f)
    bad = {}
    for e in elfs:
        for need in sh(patchelf, "--print-needed", e).split():
            if need not in sonames and not HOST_OK.match(need):
                bad.setdefault(need, []).append(os.path.relpath(e, out))
    if bad:
        for n, who in sorted(bad.items()):
            print("  unresolved: %s (needed by %s)" % (n, ", ".join(who[:3])), file=sys.stderr)
        sys.exit("The WebKitGTK bundle needs libraries that are neither bundled nor on the PC-provided list.")

    # No GSettings schemas are bundled: GTK works without them and reads the PC's own when it has them.

    # Licenses and the pointer to the corresponding source (LGPL: WebKitGTK, GTK, GLib and others are dynamically linked).
    lic = os.path.join(appdir, "usr/share/licenses/exvs2-client/webkit")
    shutil.rmtree(lic, ignore_errors=True)
    os.makedirs(lic)
    for n, c in docs.items():
        if os.path.exists(c):
            shutil.copy(c, os.path.join(lic, n + ".copyright"))
    with open(os.path.join(lic, "README.txt"), "w") as f:
        f.write("This AppImage carries WebKitGTK and the libraries it needs, unmodified Debian 12 (bookworm) packages, in\n"
                "usr/lib/exvs2-webkit. They are licensed under the LGPL, BSD, MIT and other licenses, see the *.copyright files here.\n"
                "The Client uses the WebKitGTK of the PC when it has one, and these copies only when it has none.\n\n"
                "Corresponding source: every package below is a Debian package, source at\n"
                "  https://snapshot.debian.org/package/<source package>/<version>/   (or: apt source <package>=<version>)\n"
                "and the exact build list is packaging/appimage/webkit/webkit-bundle.lock in the Client repository.\n\n")
        for row in rows:
            f.write("%s %s\n" % (row["name"], row["version"]))

    # WebKitGTK finds its helper programs and injected bundle at paths compiled into libwebkit2gtk (PKGLIBEXECDIR,
    # /usr/lib/x86_64-linux-gnu/webkit2gtk-4.1) and ignores WEBKIT_EXEC_PATH in a release build. The Client rewrites those two
    # strings in memory, after loading the library, to a short per-run symlink to libexec/webkit2gtk-4.1 (the library file
    # itself is never modified). The offsets are found here, once; at run time the bytes are checked before anything is written.
    wk_real = os.path.realpath(os.path.join(lib, "libwebkit2gtk-4.1.so.0"))
    blob = open(wk_real, "rb").read()
    strings = []
    for suffix in ("", "/injected-bundle/"):
        val = ("/usr/lib/%s/webkit2gtk-4.1" % MULTIARCH + suffix).encode()
        hits = [m.start() for m in re.finditer(re.escape(val + b"\0"), blob)]
        if len(hits) != 1:
            sys.exit("expected exactly one compiled-in path %r in libwebkit2gtk, found %d" % (val, len(hits)))
        strings.append({"offset": hits[0], "value": val.decode(), "suffix": suffix})
    del blob
    patch = {"library": os.path.basename(wk_real), "strings": strings}

    wk = next(r["version"] for r in rows if r["name"] == "libwebkit2gtk-4.1-0")
    total = sum(os.path.getsize(os.path.join(d, f)) for d, _, fs in os.walk(out) for f in fs if not os.path.islink(os.path.join(d, f)))
    json.dump({"webkitgtk": wk, "source": "Debian 12 bookworm", "snapshot": snapshot_of(a.lock), "packages": len(rows),
               "minGlibc": "2.36", "bytes": total, "patch": patch},
              open(os.path.join(out, "bundle.json"), "w"), indent=1)
    print("WebKitGTK %s bundled: %d files, %.1f MB uncompressed in %s" % (wk, len(elfs), total / 1e6, out), file=sys.stderr)
    if not a.keep_work:
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    main()
